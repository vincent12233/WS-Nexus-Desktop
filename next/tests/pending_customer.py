"""Private drafts and automatic group-based linking in an offline browser and a disposable encrypted workspace."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_customer
from desktop import connect, shots
from device import account, grant
from fill import profile


SHARED, SECOND, TRASH, ALIAS = ("+12025550101", "+12025550102", "+12025550103", "+12025550104")
DENIED = "建档"


def messages(call, code, phone):
    rows = [
        dict(external="q", direction="回复", stamp="2026-03-08 09:00", body=f"助理 {code} 的问题"),
        dict(external="a", direction="来信", stamp="2026-03-08 09:01", body=f"仅答复助理 {code}"),
    ]
    return call("assistant.import", account=code, phone=phone, archived=True, privateConfirmed=True, rows=rows)


def request(code, phone):
    return dict(name="合成客户", phone=phone, assistant=code, pending=dict(account=code, phone=phone, generation=1))


def setup(call):
    for code in ("A", "B"):
        account(call, code)
        assert messages(call, code, SHARED)["pending"] == 2
    assert messages(call, "A", SECOND)["pending"] == 2
    call("registry.save", row=dict(phone=SHARED, slot="007", device="独立登记", role="助理", channel="", note=""))
    before = call("registry.list")
    old = call("customers.save", name="历史档案", phone=TRASH)
    assert messages(call, "B", TRASH)["linked"] == 2
    call("customers.archive", id=old["id"], version=1, reason="合成回收站场景")
    active = call("customers.save", name="另有同号", phone=ALIAS[1:])
    for phone in (TRASH, ALIAS):
        assert messages(call, "A", phone)["pending"] == 2
        call("customers.save", **request("A", phone), expect_error=DENIED)

    pending = request("B", SHARED)
    for changes in (dict(phone=SECOND), dict(assistant="A"), dict(pending=dict(pending["pending"], generation=0))):
        call("customers.save", **dict(pending, **changes), expect_error=DENIED)
    call("customers.save", **pending, id=active["id"], version=1, expect_error=DENIED)
    call("maintenance.exclude", phone=SHARED[1:])
    call("customers.save", **pending, expect_error=DENIED)
    assert not any(r["canRegister"] for r in call("assistant.pending", phone=SHARED)["rows"])
    call("maintenance.exclude", phone=SHARED[1:], remove=True)
    for op in ("pause", "resume"):
        call("maintenance.account", operation=op, role="assistant", code="B", revision=grant(call, "B")["revision"])
        if op == "pause":
            call("customers.save", **pending, expect_error=DENIED)
    call("assistant.authorize", account="B", archive=True)
    for action in ("assistant.pending", "assistant.coverage"):
        rows = call(action)["rows"]
        assert not any(r["canRegister"] for r in rows)
        assert {r["phone"] for r in rows} == {SHARED, SECOND, TRASH, ALIAS}
    call("workspace.save", name="禁止直接建档", phone=SHARED, account="A", expect_error=DENIED)
    assert call("workspace.snapshot")["waitingCount"] == 10
    inbox = call("assistant.coverage", kind="inbox", query=SHARED)
    assert inbox["total"] == 2 and {r["account"] for r in inbox["rows"]} == {"A", "B"}
    for r in inbox["rows"]:
        assert r["preview"] == "仅答复助理 " + r["account"] and not r["outgoingLast"]
    assert call("workspace.snapshot")["customerCount"] == 1
    return before


def check(context, home, peer):
    page, process, errors = connect(context, home)
    page.set_default_timeout(16000)
    expect.set_options(timeout=16000)
    chat = page.locator("[data-screen=chat]")
    categories = chat.get_by_role("group", name="私聊分类")
    rows = chat.locator(".people button.person")
    thread = chat.locator(".chat-center .messages")

    def click(name, scope=categories):
        scope.get_by_role("button", name=name, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("[data-tab=chat]").click()
        categories.get_by_text("待关联", exact=True).click()
        chat.get_by_label("搜索会话").fill(SHARED)
        expect(rows).to_have_count(2)
        rows.filter(has_text="仅答复助理 B").click()
        expect(thread).to_contain_text("仅答复助理 B")
        expect(thread).not_to_contain_text("仅答复助理 A")
        editor = chat.locator(".compose").get_by_label("回复草稿", exact=True)
        expect(editor).to_be_editable()
        expect(chat.get_by_role("button", name="填写客户资料")).to_have_count(0)
        # Assistants sharing a peer must keep separate drafts, including after linkage.
        editor.fill("草稿 B")
        expect(chat.get_by_role("button", name="在线发送", exact=True)).to_be_disabled()
        rows.filter(has_text="助理 A").click()
        expect(thread).to_contain_text("仅答复助理 A")
        expect(editor).to_have_value("")
        editor.fill("草稿 A")
        rows.filter(has_text="助理 B").click()
        expect(editor).to_have_value("草稿 B")
        if shots:
            page.screenshot(path=shots/"pending-customer.png")

        # An external group update must resolve both accounts without crossing histories.
        assert peer("assistant.pending", phone=SHARED)["total"] == 4
        group_customer(peer, "双方客户", SHARED)
        expect(rows).to_have_count(0)
        click("进群")
        expect(rows).to_have_count(2)
        rows.filter(has_text="助理 B").click()
        expect(chat.locator(".chat-center .chat-bar h2")).to_have_text("双方客户")
        expect(editor).to_have_value("草稿 B")
        expect(thread).to_contain_text("仅答复助理 B")
        expect(thread).not_to_contain_text("仅答复助理 A")
        click("未进群")
        expect(rows).to_have_count(0)
        peer("customers.save", **request("B", SHARED), expect_error=DENIED)

        # Re-authorizing only the original assistant links rows missed during the pause.
        peer("assistant.authorize", account="A", archive=False)
        peer("customers.save", name="第二位客户", phone=SECOND)
        assert peer("assistant.pending", phone=SECOND)["total"] == 2
        peer("assistant.authorize", account="A", archive=True)
        assert peer("assistant.pending", phone=SECOND)["total"] == 0

        # An archived owner keeps the number on hold until the operator merges both files.
        assert peer("workspace.snapshot")["customerCount"] == 3
        assert {r["phone"] for r in peer("assistant.pending")["rows"]} == {TRASH, ALIAS}
        target = peer("customers.save", name="同号保留档", phone=TRASH)["id"]
        assert peer("assistant.pending", phone=TRASH)["total"] == 2
        page.locator("nav [data-page=customers]").click()
        click("资料治理", page)
        click("封存", page)
        page.locator(".crm-name").filter(has_text="历史档案").click()
        click("合并同号档案", page)
        warning = page.get_by_text("同号有 2 条待关联私聊")
        expect(warning).to_contain_text("关联后无法撤销")
        click(f"合并到 #{target}", page)
        expect(warning).to_have_count(0)
        assert peer("assistant.pending", phone=TRASH)["total"] == 0
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


def verify(call, registry):
    records = {r["account"]: r for r in call("assistant.coverage", query=SHARED)["rows"]}
    a, b = records["A"], records["B"]
    assert a["customerId"] == b["customerId"] and a["threadId"] != b["threadId"]
    row = profile(call, dict(id=b["customerId"]))
    assert (row["name"], row["phone"]) == ("双方客户", SHARED)
    assert row["assistant"] not in ("A", "B")
    for code, record in records.items():
        assert not record["canRegister"] and record["waiting"] == 0
        assert messages(call, code, SHARED)["duplicate"] == 2
        thread = call("workspace.thread", threadId=record["threadId"])
        assert thread["draft"] == "草稿 " + code
        assert [(m["text"], m["outgoing"]) for m in thread["messages"]] == [
            (f"助理 {code} 的问题", True), (f"仅答复助理 {code}", False)]
    merged = call("assistant.coverage", query=TRASH)["rows"]
    assert {r["account"] for r in merged} == {"A", "B"} and len({r["customerId"] for r in merged}) == 1
    assert call("workspace.snapshot")["customerCount"] == 4
    assert {r["phone"] for r in call("assistant.pending")["rows"]} == {ALIAS}
    assert call("registry.list") == registry and call("business.entries")["total"] == 0


if __name__ == "__main__":
    with TemporaryDirectory() as home:
        with workspace(home, create=True) as peer:
            registry = setup(peer)
            with sync_playwright() as pw:
                browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
                check(browser.new_context(offline=True, viewport=dict(width=1360, height=850)), home, peer)
                browser.close()
        with workspace(home) as call:
            verify(call, registry)
        print("Group and CRM filing, private draft isolation, authorization and identity isolation passed.")
