"""Session-scoped private message checks on disposable SQLCipher workspaces."""
import shutil
from tempfile import TemporaryDirectory
from time import monotonic, sleep

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_chat
from desktop import connect, shots

ACTION = "assistant.sweep"
CONTACT, EXCLUDED, UNMATCHED = "+12025550122", "+12025550123", "+12025550124"


def ingest(call, start, bodies, account="A", phone=CONTACT):
    rows = [dict(external=str(i), stamp=f"2026-01-10 09:{i//60:02}:{i%60:02}",
                 direction="回复" if body.endswith("?") else "来信", body=body)
            for i, body in enumerate(bodies, start)]
    return call("assistant.import", account=account, phone=phone, rows=rows, privateConfirmed=True)


def check(call):
    def tasks(op="status", **args):
        return {r["account"]: r for r in call(ACTION, op=op, **args)["rows"]}

    def wait_for(predicate):
        deadline = monotonic() + 30
        while True:
            rows = tasks()
            assert all(r["phase"] != "failed" for r in rows.values()), rows
            if predicate(rows):
                return rows
            assert monotonic() < deadline, rows
            sleep(0.12)

    def answers(account):
        rows = call("assistant.facts", account=account)
        assert rows["total"] == len(rows["rows"])
        assert all(r["version"] == 1 and not (r["city"] or r["job"] or r["years"] or r["age"])
                   for r in rows["rows"]), rows
        return sorted(r["answer"] for r in rows["rows"])

    group_chat(call, name="合成客户", account="A", phone=CONTACT)
    group_chat(call, name="排除客户", account="A", phone=EXCLUDED)
    call("maintenance.account", operation="bind", code="B", role="assistant", binding="合成 B", scope="all")
    call("registry.save", row=dict(phone=UNMATCHED, device="独立登记", slot="308"))
    register = call("registry.list")
    a = dict(account="A", generation=0, confirm=True)
    b = dict(account="B", generation=1, confirm=True)
    call(ACTION, op="start", **a, expect_error="归档")
    for account in ("A", "B"):
        call("assistant.authorize", account=account, archive=True)
    call(ACTION, op="start", **dict(a, confirm=False), expect_error="确认")
    call(ACTION, op="start", **dict(b, generation=0), expect_error="授权")
    ingest(call, 1, ["Which city?", "Pune"])
    ingest(call, 1, ["Which city?", "Delhi"], account="B")
    ingest(call, 1, ["Which city?", "Chennai"], phone=EXCLUDED)
    call("maintenance.exclude", phone=EXCLUDED[1:], reason="全局排除")
    assert not tasks() and not answers("")

    # Default starts at the current end. Two accounts have the same contact.
    first = tasks("start", **a)["A"]["id"]
    call(ACTION, op="start", **a, expect_error="已")
    ingest(call, 3, ["How old are you?", "32"])
    ingest(call, 3, ["How old are you?", "33"], account="B")
    wait_for(lambda jobs: jobs["A"]["added"] == 1)
    assert answers("A") == ["32"] and not answers("B")
    assert tasks("pause", account="A", id=first)["A"]["phase"] == "paused"

    # The new input spans multiple scan pages. The registry cannot substitute for a customer.
    bodies = ["谢谢"] * 525
    bodies[0:2] = ["Your job?", "teacher"]
    bodies[249:251] = ["How long have you been investing?", "3 years"]
    bodies[-4:] = ["Which city?", "my friend lives in Paris", "Are you an investor?", "yes"]
    assert ingest(call, 5, bodies)["linked"] == len(bodies)
    assert ingest(call, 1, ["Which city?", "Mumbai"], phone=UNMATCHED)["pending"] == 2
    tasks("start", **b, history=True)
    rows = wait_for(lambda jobs: jobs["B"]["phase"] == "watching" and jobs["B"]["added"] == 2)
    call(ACTION, op="stop", account="B", id=first, expect_error="停止")
    assert rows["A"]["phase"] == "paused" and answers("A") == ["32"]
    assert answers("B") == ["33", "Delhi"]
    revision = next(r["revision"] for r in call("maintenance.accounts")["rows"] if r["code"] == "B")
    call("maintenance.account", operation="scope", role="assistant", code="B", revision=revision, scope="none")
    wait_for(lambda jobs: "B" not in jobs)

    tasks("resume", account="A", id=first)
    rows = wait_for(lambda jobs: jobs["A"]["phase"] == "watching" and jobs["A"]["added"] == 4)
    assert rows["A"]["scanned"] >= 520
    assert answers("A") == ["3 years", "32", "teacher", "yes"]
    assert call("workspace.snapshot")["customerCount"] == 2
    group_chat(call, name="新建客户", phone=UNMATCHED, account="A")
    wait_for(lambda jobs: jobs["A"]["added"] == 5)
    assert "Mumbai" in answers("A")
    assert not tasks("stop", account="A", id=first)

    # Re-reading history only adds the one previously skipped answer.
    second = tasks("start", **a, history=True)["A"]["id"]
    assert first != second
    call(ACTION, op="stop", account="A", id=first, expect_error="停止")
    rows = wait_for(lambda jobs: jobs["A"]["phase"] == "watching")
    assert rows["A"]["added"] == 1
    assert answers("A") == ["3 years", "32", "Mumbai", "Pune", "teacher", "yes"]
    assert call("assistant.analyze", account="A")["added"] == 0
    tasks("pause", account="A", id=second)
    call("assistant.authorize", account="A", archive=False)
    call("assistant.authorize", account="A", archive=True)
    assert not tasks()
    assert call("assistant.requests", queue=True)["total"] == 0
    assert call("assistant.facts", done=True)["total"] == 0
    assert call("registry.list") == register


def cross_window(home, call):
    # Both changes happen while the first window is paused, before its next access check.
    job = call(ACTION, op="start", account="A", generation=0, confirm=True)["rows"][0]
    call(ACTION, op="pause", account="A", id=job["id"])
    with workspace(home) as second:
        second("assistant.authorize", account="A", archive=False)
        second("assistant.authorize", account="A", archive=True)
    assert not call(ACTION, op="status")["rows"]
    call(ACTION, op="resume", account="A", id=job["id"], expect_error="停止")


def check_ui(context, home, peer):
    group_chat(peer, name="合成客户", account="A", phone=CONTACT)
    peer("assistant.authorize", account="A", archive=True)
    ingest(peer, 1, ["Which city?", "Delhi"])
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    expect.set_options(timeout=20000)
    dialog = page.locator("dialog[open]")
    enrich = page.locator("[data-screen=enrich]")

    def click(title, scope=dialog):
        scope.get_by_role("button", name=title, exact=True).click()

    def fits():
        widths = dialog.evaluate("""d=>[d,d.querySelector('.as-form')].map(e=>[e.clientWidth,e.scrollWidth])""")
        assert all(visible == total for visible, total in widths), widths

    def enter():
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=enrich]").click()
        click("持续检查", enrich)
        dialog.get_by_label("检查助理").select_option("A")
        expect(dialog.get_by_label("同时检查已有私聊")).not_to_be_checked()
        fits()

    try:
        enter()
        dialog.get_by_label("同时检查已有私聊").check()
        click("开始检查")
        expect(dialog.locator("[aria-live=polite]")).to_contain_text("新增 1 项待核对")
        click("暂停")
        click("继续检查")
        fits()
        if shots:
            page.screenshot(path=shots / "sweep.png")
        page.set_viewport_size({"width": 390, "height": 800})
        fits()
        page.set_viewport_size({"width": 1280, "height": 800})
        click("查看待核对")
        expect(enrich.get_by_label("筛选助理")).to_have_value("A")
        expect(enrich.locator("tbody")).to_contain_text("Delhi")
        ingest(peer, 3, ["Your job?", "teacher"])
        expect(enrich.locator("tbody")).to_contain_text("teacher")
        assert not peer(ACTION, op="status")["rows"]
        page.keyboard.press("Control+l")
        enter()
        click("开始检查")
        click("停止检查")
        expect(dialog.get_by_role("button", name="开始检查", exact=True)).to_be_enabled()
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-900:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as peer:
        check(peer)
        cross_window(home, peer)
    with TemporaryDirectory() as home, workspace(home, create=True) as peer, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check_ui(browser.new_context(offline=True, viewport={"width": 1280, "height": 800}), home, peer)
        browser.close()
    print("Local private sweeps, account isolation, review-only evidence and lock/reset passed.")
