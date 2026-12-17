"""Exercise local ordered capture without a network connection, device or real workspace."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from playwright.sync_api import expect, sync_playwright
from desktop import bridge, connect, shots

PASSWORD = "disposable-local-capture"


@contextmanager
def workspace(home, create=False):
    env = {**os.environ, "HOME": home, "XDG_DATA_HOME": home}
    proc = subprocess.Popen(["dotnet", str(bridge)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            encoding="utf8", cwd=home, env=env)
    session = None

    def call(action, expect_error="", **args):
        print(json.dumps(dict(id=1, action=action, session=session, args=args)), file=proc.stdin, flush=True)
        result = json.loads(proc.stdout.readline())
        if expect_error:
            assert expect_error in result.get("error", ""), result
            return
        assert "error" not in result, result
        return result["result"]

    try:
        op = "session.create" if create else "session.unlock"
        session = call(op, password=PASSWORD)["session"]
        yield call
    finally:
        proc.stdin.close()
        proc.wait(timeout=10)


def group_customer(call, name, phone, generation=None):
    """Seed a disposable customer through group monitoring, just like a roster import."""
    group = call("groups.save", name="测试群", externalId="test-" + phone,
                 **({} if generation is None else {"generation": generation}))
    result = call("groups.roster", groupId=group["id"], batch="本机名单",
                  stamp="2025-01-02 12:00:00", rows=[dict(name=name, phone=phone)])
    assert result["created"] == 1, result
    return next(row for row in call("customers.list", q=phone)["rows"] if row["phone"] == phone)


def group_chat(call, name, phone, account="A"):
    customer = group_customer(call, name, phone)
    thread = call("workspace.start", customerId=customer["id"], account=account)
    return dict(id=customer["id"], version=customer["version"], threadId=thread["threadId"])


def message(seq):
    return dict(seq=seq, at=f"2026-01-20T09:{seq:02}:00+08:00", id=f"msg-{seq}",
                phone="0910000001", direction="收件", body=f"第 {seq} 条")


def seed(home):
    with workspace(home, create=True) as call:
        for code, role in [("", "monitor"), ("A", "assistant"), ("B", "assistant"), ("S", "support")]:
            call("maintenance.account", operation="bind", code=code, role=role, binding=f"测试-{code}", scope="all")
        sync = call("automation.sync", account="A")
        assert [a["account"] for a in sync["accounts"]] == ["", "A", "B"]
        base = dict(format=sync["format"], workspace=sync["workspace"], role="assistant",
                    generation=1, revision=1, feedVersion=0, stream="ws-phone")
        late = dict(base, account="A", first=3, last=3, through=5, events=[message(3)])
        # Two independent SQLCipher connections must observe a single committed receipt.
        with workspace(home) as second, ThreadPoolExecutor(max_workers=2) as pool:
            jobs = [pool.submit(client, "automation.capture", account="A", generation=1, packet=late)
                    for client in (call, second)]
            results = [job.result(timeout=15) for job in jobs]
        assert sum(item["duplicate"] for item in results) == 1, results
        assert results[0]["batchId"] == results[1]["batchId"]
        ack = results[0]
        assert ack["coverage"]["checkpoint"] == 0 and ack["coverage"]["missing"] == 4, ack
        call("automation.capture", account="B", generation=1, packet=late, expect_error="账号")
        folder = Path(home) / "only-b"
        folder.mkdir()
        call("automation.feed", account="B", generation=1, folder=str(folder), authorize=True)
        other = dict(late, account="B", feedVersion=1)
        (folder / "late.json").write_text(json.dumps(other))
        call("automation.tick")
        call("automation.config", background=False)
        assert call("automation.sync", account="B", detail=True)["rows"][0]["accepted"] == 1
        return base


def check(ctx, home):
    base = seed(home)
    page, proc, errors = connect(ctx, home)
    page.set_default_timeout(14000)
    expect.set_options(timeout=14000)

    def click(name):
        page.get_by_role("button", name=name, exact=True).click()

    panel = page.locator(".capture-status")
    upload = page.get_by_label("选择事件包", exact=True)

    def send(packet, filename="selected.json"):
        upload.set_input_files(dict(name=filename, mimeType="application/json",
                                    buffer=json.dumps(packet, ensure_ascii=False).encode()))

    def download(label):
        with page.expect_download() as capture:
            click(label)
        return json.loads(capture.value.path().read_text(encoding="utf-8"))

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入")
        home_status = page.locator(".local-receipts")
        expect(home_status).to_contain_text("未连接在线平台")
        account = home_status.locator(".receipt-row").filter(has_text="助理 A")
        expect(account).to_contain_text("缺 4 条")
        expect(account).to_contain_text("手动接收")
        if shots:
            page.screenshot(path=shots / "local-receipts.png")
        account.click()
        choose = page.get_by_label("诊断账号")
        expect(choose).to_have_value("A")
        expect(panel).to_contain_text("这里显示本机记录，设备连接状态请到账号管理查看")
        expect(panel).to_contain_text("缺 4 条")
        send([message(1)])
        expect(page.locator(".automation [role=alert]")).to_contain_text("只接收带序号的事件包")
        click("查看缺口 4 条")
        dialog = page.get_by_role("dialog")
        expect(dialog).to_contain_text("共 2 段")
        expect(dialog.locator("tbody tr")).to_have_count(2)
        expect(dialog.locator("tbody td:not(.auto-actions)")).to_have_text(["1", "2", "2", "4", "5", "2"])
        with page.expect_download() as gap_download:
            dialog.get_by_role("button", name="下载模板",exact=True).nth(1).click()
        missing=json.loads(gap_download.value.path().read_text(encoding="utf-8-sig"))
        assert missing["first"]==4 and missing["through"]==5 and missing["stream"]=="ws-phone"
        click("返回诊断")
        if shots:
            page.screenshot(path=shots / "capture-gap.png")
        template = download("补收模板 1–2")
        assert all(template[k] == v for k, v in base.items())
        assert template["account"] == "A" and template["first"] == 1 and template["through"] == 5
        assert not template["events"][0]["body"]
        patch = dict(template, last=2, events=[message(1), message(2)])
        send(patch)
        expect(panel.get_by_role("status")).to_contain_text("连续收到 3，缺 2 条")
        send(dict(reversed(list(patch.items()))), "replay.json")
        expect(panel.get_by_role("status")).to_contain_text("未重复写入")
        send(dict(template, first=3, last=4, events=[message(3), message(4)]))
        expect(page.locator(".automation [role=alert]")).to_contain_text("重叠")
        expect(panel).to_contain_text("查看 1 批")
        click("查看 1 批")
        expect(page.locator(".automation tbody")).to_contain_text("重叠")
        click("重新选择文件")
        dialog.locator('input[type=file]').set_input_files(dict(
            name="already-saved.json", mimeType="application/json",
            buffer=json.dumps(patch, ensure_ascii=False).encode()))
        click("确认重试")
        expect(dialog).to_contain_text("请使用同一来源")
        click("取消")
        expect(page.locator(".automation tbody")).to_contain_text("重叠")
        page.locator(".automation .module-tabs button").filter(has_text="接收诊断").click()
        choose.select_option("A")
        resume = download("补收模板 4–5")
        send(dict(resume, last=5, events=[message(4), message(5)]))
        expect(panel.get_by_role("status")).to_contain_text("连续收到 5，缺 0 条")
        expect(panel).to_contain_text("已收齐声明范围")
        assert download("续收模板 6")["events"][0]["seq"] == 6
        panel.get_by_label("新来源标识").fill("independent")
        assert download("下载接收模板")["stream"] == "independent"
        if shots:
            page.screenshot(path=shots / "capture-resume.png")
        choose.select_option("B")
        expect(panel).to_contain_text("目录检查已暂停")
        expect(panel).to_contain_text("缺 4 条")
        send([message(2)])
        expect(page.locator(".automation [role=alert]")).to_contain_text("只接收带序号的事件包")
        # Another window revokes B after the user saw its original authorization.
        with workspace(home) as second:
            second("maintenance.account", operation="revoke", code="B", role="assistant", revision=1, confirm=True)
            stale = dict(template, account="B", feedVersion=1, events=[message(1)])
            second("automation.capture", account="B", generation=1, packet=stale, expect_error="账号绑定已变化")
        if upload.is_enabled():
            send(stale)
            # The host may refresh an active page as soon as it sees the other window's change.
            expect(page.locator(".automation")).to_contain_text(
                re.compile("账号绑定已变化|未授权接收"))
        click("刷新自动化中心")
        expect(panel).to_contain_text("未授权接收")
        expect(upload).to_be_disabled()
        assert not errors, errors
    except Exception:
        print(page.locator("body").inner_text()[-900:], errors)
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)

    with workspace(home) as call:
        sync = call("automation.sync", account="A", detail=True)
        progress = sync["rows"][0]
        assert (progress["checkpoint"], progress["missing"], progress["packets"]) == (5, 0, 3), progress
        assert call("automation.gaps", account="A", generation=1, stream="ws-phone")["total"] == 0
        assert call("automation.batches", account="A", state="已处理")["total"] == 3
        assert call("automation.batches", account="A", state="失败")["total"] == 1
        assert call("automation.batches", account="B", state="已处理")["total"] == 1
        assert call("automation.sync", account="B", detail=True)["rows"] == []
        assert call("maintenance.health")["integrity"]
    data = (Path(home) / "WSNexus-Next/workspace.db").read_bytes()
    assert not data.startswith(b"SQLite format 3") and b"ws-phone" not in data


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1360, "height": 880}), tmp)
        browser.close()
        print("Offline capture, local folder, gaps, replay, second-window revocation and SQLCipher restart passed")
