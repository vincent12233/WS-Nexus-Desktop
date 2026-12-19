"""Retry linked-device history only within a confirmed, still-current archive scope."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time
from uuid import UUID

from playwright.sync_api import expect, sync_playwright

from capture import workspace
from desktop import shots
from device import CONTACT, SELF, grant, poll, rejected
from device_archive import click, opened_device
from device_direct import temporary_device, until
from device_history import HistoryDevice, seed_private
from direct_groups import FAKE
from seat_online import wait


RETRY = "desktop-retry-sync"


def check(call, runtime):
    seed_private(call)
    device = HistoryDevice(runtime)

    def progress():
        state = call("device.list")
        assert not state["errors"], state
        row, = state["rows"]
        return row

    def start(**scope):
        device.profile(SELF)
        ticket = call("device.probe", **grant(call), me=SELF, consent=True, **scope)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("device.start", ticket=ticket, confirm=True, background=True, **scope)
        until(lambda: device.commands("sync-settings" if scope["scope"] == "all" else "add"))
        device.emit("archive-ready")
        return ticket

    def status(result):
        device.emit("private-sync", result=result)
        return wait(progress, lambda row: row["historySync"] == result)

    def retry(approval, confirm=True):
        call("device.retryArchive", ticket=ticket, approval=approval, confirm=confirm)

    def refuse(approval, confirm=True):
        rejected(lambda: retry(approval, confirm), "历史|重试|范围|归档|授权|连接|确认|核对|接收")

    ticket = start(scope="single", peer=CONTACT)
    device.emit("private-sync", result="error")
    device.private("单人会话仍有接收权限")
    refuse(wait(progress, lambda row: row["added"] == 1)["approval"])
    assert not device.commands(RETRY)
    call("device.stop", ticket=ticket)

    ticket = start(scope="all", includeArchived=True)
    connection = device.commands("sync-settings")[0]["connectionId"]
    refuse(progress()["approval"])
    refuse(status("unsupported")["approval"])
    failures = ("partial", "directory-error", "scheduled", "recent", "phone-offline", "declined", "timeout", "error", "expired", "empty", "busy")
    for count, failure in enumerate(failures, 1):
        failed = status(failure)
        assert failed["canRetryArchive"]
        approval = failed["approval"]
        refuse(approval, confirm=False)
        retry(approval)
        refuse(approval)
        commands = wait(lambda: device.commands(RETRY), lambda rows: len(rows) >= count)
        assert commands[-1] == {"action": RETRY, "connectionId": connection}, commands
        for result in ("requested", "accepted", "receiving", "received"):
            refuse(status(result)["approval"])
        assert len(device.commands(RETRY)) == count

    # Reconnecting invalidates both the on-screen approval and stale status reports.
    prior = status("error")
    device.emit("reconnecting")
    device.emit("online")
    renewed = wait(lambda: device.commands("sync-settings"), lambda rows: len(rows) == 2)[-1]
    assert renewed["connectionId"] != connection and renewed["includeArchived"]
    device.emit("archive-ready")
    ready = status("timeout")
    assert ready["approval"] != prior["approval"]
    refuse(prior["approval"])
    device.emit("private-sync", result="received", connectionId=connection)
    device.private("新连接确认")
    current = wait(progress, lambda row: row["added"] == 1)
    assert current["historySync"] == "timeout"
    retry(current["approval"])
    latest = wait(lambda: device.commands(RETRY), lambda rows: len(rows) == len(failures) + 1)[-1]
    assert latest["connectionId"] == renewed["connectionId"]

    status("error")
    device.emit("archive-wait")
    refuse(wait(progress, lambda row: row["archiveWaiting"])["approval"])
    device.emit("archive-ready")
    approval = status("error")["approval"]
    call("assistant.authorize", account="A", archive=False)
    refuse(approval)
    wait(lambda: call("device.list"), lambda result: not result["rows"])
    assert len(device.commands(RETRY)) == len(failures) + 1
    assert call("assistant.pending", all=True, account="A")["total"] == 2


def check_ui(context, home, runtime):
    with opened_device(context, home, runtime) as (page, device, _):
        row = page.locator(".device-row").filter(has_text="助理 A")
        device.emit("private-sync", result="receiving", progress=40)
        expect(row).to_contain_text("正在接收手机历史 40%")
        device.emit("private-sync", result="receiving", gap=True, progress=100)
        expect(row).to_contain_text("正在等待缺少的批次")
        device.emit("private-sync", result="scheduled", gap=True, attempt=2, delaySeconds=1755)
        expect(row).to_contain_text("约 30 分钟后自动补收（第 2 次）")
        assert not device.commands(RETRY)
        device.emit("private-sync", result="phone-offline")
        expect(row).to_contain_text("手机离线")
        click("重试历史", row)
        click("取消", row)
        assert not device.commands(RETRY)
        click("重试历史", row)
        expect(row.locator(".sync-confirm")).to_contain_text("重新请求私聊历史")
        if shots:
            page.screenshot(path=shots / "device-sync-retry.png")
        click("确认重试", row)
        command, = until(lambda: device.commands(RETRY))
        assert UUID(command["connectionId"]).version == 4
        device.emit("private-sync", result="requested")
        device.emit("private-sync", result="accepted")
        device.emit("private-batch", texts=[dict(phone=CONTACT, key="backfill", body="历史回传",
                                                 outgoing=False, at=int(time()) - 60, notify=True)])
        device.emit("private-sync", result="received")
        expect(row).to_contain_text("新增 1 条")
        expect(row).to_contain_text("最近历史")
        expect(row).not_to_contain_text("最近新消息")
        expect(row.get_by_role("button", name="重试历史")).to_have_count(0)
        click("归档核对", row)
        coverage = page.locator(".as-coverage")
        expect(coverage.get_by_label("归档助理")).to_have_value("A")
        expect(coverage).to_contain_text("设备直连 · 私聊")
        expect(coverage.locator("tbody tr").filter(has_text=CONTACT)).to_have_count(1)
        assert len(device.commands(RETRY)) == 1


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime:
        with TemporaryDirectory() as home, workspace(home, create=True) as call:
            check(call, runtime)
        with TemporaryDirectory() as home, sync_playwright() as playwright:
            browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
            check_ui(browser.new_context(offline=True), home, runtime)
            browser.close()
    print("History retry, confirmation, stale connection, revocation and archive navigation passed.")
