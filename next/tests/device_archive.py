"""Linked-device archived text consent in a disposable encrypted workspace and offline browser."""
from contextlib import contextmanager
from shutil import which
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots
from device import CONTACT, OTHER, SELF, grant, poll, rejected
from device_direct import temporary_device, until
from device_history import HistoryDevice, seed_private, request, finish
from direct_groups import FAKE, bind
from seat_online import wait


def check(call, runtime):
    target = seed_private(call)
    bind(call, "B", "assistant")
    bind(call, "S", "support")
    rejected(lambda: call("device.probe", **grant(call, "S"), role="support", transport="device",
                          manage=True, consent=True, scope="rooms", me=SELF, includeArchived=True), "授权|归档")
    blocked = "+12025550127"
    call("maintenance.exclude", phone=blocked[1:], reason="合成排除号码")
    call("registry.save", row=dict(phone=OTHER, device="合成登记", slot="123"))
    registry = call("registry.list")
    single = dict(scope="single", peer=CONTACT)
    all_chats = dict(scope="all", includeArchived=True)
    device = HistoryDevice(runtime)

    def verify(scope):
        device.profile(SELF)
        ticket = call("device.probe", **grant(call), me=SELF, consent=True, **scope)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        assert not device.commands("add") and not device.commands("sync-settings")
        return ticket

    def start(ticket, scope):
        return call("device.start", ticket=ticket, **scope, background=True, confirm=True)

    def rows():
        return call("assistant.pending", account="A", all=True)["rows"]

    def progress():
        state = call("device.list")
        assert not state["errors"], state
        return state["rows"][0]

    def unread():
        return call("workspace.snapshot")["contacts"][0]["unreadMessages"]

    ticket = verify(single)
    start(ticket, single)
    command = until(lambda: device.commands("add"))[0]
    assert command["connectionId"] and command["includeArchived"] is False
    assert not progress()["includeArchived"]
    device.emit("archive-ready")
    device.private("未勾选", archived=True)
    device.private("普通文字", notify=False)
    wait(rows, lambda data: any(r["body"] == "普通文字" for r in data))
    assert len(rows()) == 1 and not rows()[0]["archived"]
    call("device.stop", ticket=ticket)

    # Checking identity does not authorize widening the scope at the second prompt.
    ticket = verify(single)
    rejected(lambda: start(ticket, dict(single, includeArchived=True)), "授权|归档")
    assert not device.commands("add")

    # Live texts and approved files share one conversation. History stays quiet.
    call("assistant.authorize", account="A", archive=True, media=True)
    selected = dict(single, includeArchived=True, media=True)
    ticket = verify(selected)
    start(ticket, selected)
    command = until(lambda: device.commands("add"))[0]
    assert command["connectionId"] and command["includeArchived"] and command["phone"] == CONTACT
    device.private("归档状态未确认", archived=True)
    device.emit("archive-ready")
    assert progress()["media"]
    device.emit("private-media", archived=True, phone=CONTACT, at=int(time()), outgoing=False,
                key="FILE", caption="", mime="text/plain", name="fixture.txt", data="aGk=")
    device.private("范围之外", archived=True, phone=OTHER)
    device.private("指定联系人归档", archived=True)
    wait(progress, lambda item: item["archivedReceived"] == 2)
    assert {r["body"] for r in rows()} == {"指定联系人归档", "普通文字", "[附件]"}
    assert unread() == 1
    call("device.stop", ticket=ticket)

    ticket = verify(all_chats)
    start(ticket, all_chats)
    command = until(lambda: device.commands("sync-settings"))[0]
    assert command["connectionId"] and command["includeArchived"] and progress()["includeArchived"]
    assert not call("send.available", account="A", peer=CONTACT)["available"]
    assert not progress()["media"]
    device.emit("archive-wait")
    wait(progress, lambda item: item["archiveWaiting"])
    device.private("尚未核实", archived=True)
    device.emit("archive-ready")
    wait(progress, lambda item: not item["archiveWaiting"])
    archived = dict(phone=CONTACT, key="OLD", at=int(time()) - 60, body="归档历史", archived=True, outgoing=False)
    device.emit("private-batch", texts=[
        archived, archived, dict(archived, phone=SELF), dict(archived, phone=blocked),
        dict(archived, phone="123456789@g.us"), dict(archived, phone=OTHER, body="台账同号"),
        dict(archived, key="PLAIN", body="普通历史", archived=False, at=archived["at"]+1),
        dict(archived, key="SENT", body="归档回复", outgoing=True)])
    device.private("归档新来信", archived=True)
    state = wait(progress, lambda item: item["added"] >= 5)
    assert (state["archivedReceived"], state["duplicate"], state["pending"]) == (4, 1, 1), state
    assert state["lastHistory"] and state["lastLive"]
    saved = rows()
    assert {r["body"] for r in saved if r["archived"]} == {
        "[附件]", "指定联系人归档", "归档历史", "台账同号", "归档回复", "归档新来信"}
    assert len(saved) == 8 and unread() == 2, saved
    assert {r["phone"] for r in saved if not r["threadId"]} == {OTHER}
    assert not call("assistant.pending", account="B", all=True)["total"]

    # A reconnect must reissue consent for a fresh connection. Late old packets are ignored.
    device.emit("reconnecting")
    device.emit("online")
    renewed = wait(lambda: device.commands("sync-settings"), lambda log: len(log) == 2)[-1]
    assert renewed["includeArchived"] and renewed["connectionId"] != command["connectionId"]
    device.emit("archive-ready", connectionId=command["connectionId"])
    device.private("重连未核实", archived=True)
    device.emit("archive-ready")
    device.private("过期包", archived=True, connectionId=command["connectionId"])
    device.emit("private-batch", texts=[archived])
    device.private("重连后", archived=True)
    device.private("普通新来信")
    wait(unread, lambda count: count == 4)
    state = progress()
    assert (state["archivedReceived"], state["duplicate"], state["added"]) == (5, 2, 7), state
    assert {r["body"] for r in rows()} - {r["body"] for r in saved} == {"重连后", "普通新来信"}
    operation, command = request(call, device, dict(target, ticket=ticket))
    assert command["anchor"]["key"] == "SENT" and command["anchor"]["outgoing"], command["anchor"]
    device.reply(command, ["更早的归档私聊"], archived=True)
    assert finish(call, operation)["added"] == 1
    assert any(row["body"] == "更早的归档私聊" and row["archived"] for row in rows())
    assert unread() == 4
    call("assistant.authorize", account="A", archive=False)
    device.private("撤权后", archived=True)
    wait(lambda: call("device.list"), lambda result: not result["rows"])
    rejected(lambda: verify(all_chats), "归档|授权")
    assert len(rows()) == 11 and call("workspace.snapshot")["customerCount"] == 1
    assert call("registry.list") == registry


def click(label, scope):
    scope.get_by_role("button", name=label, exact=True).click()


@contextmanager
def opened_device(context, home, runtime):
    """Start an explicitly approved all-private connection for offline UI checks."""
    with workspace(home, create=True) as call:
        seed_private(call)
    device = HistoryDevice(runtime).profile(SELF)
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    expect.set_options(timeout=20000)
    dialog = page.get_by_role("dialog", name="接收私聊 · A")
    account = page.locator("[data-screen=accounts] tr").filter(has_text="测试设备-A")

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        click("设备登录", account)
        expect(dialog).to_contain_text("所选私聊统一接收")
        dialog.get_by_label("本人登录号码").fill(SELF)
        dialog.get_by_label("接收范围").select_option("all")
        if shots:
            page.screenshot(path=shots / "archive-permission.png")
        dialog.get_by_label("我允许检查此会话的登录身份").check()
        click("核对身份", dialog)
        expect(dialog).to_contain_text("含已归档私聊")
        expect(dialog.get_by_label("允许逐条发送")).not_to_be_checked()
        expect(dialog.get_by_role("button", name="开始接收")).to_be_disabled()
        dialog.get_by_label("我确认这是助理 A 的账号").check()
        click("开始接收", dialog)
        connection = page.locator(".device-list")
        expect(connection).to_contain_text("仅接收")
        expect(connection).to_contain_text("全部可用私聊")
        assert until(lambda: device.commands("sync-settings"))[0]["includeArchived"]
        device.emit("archive-ready")
        yield page, device, errors
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


def check_ui(context, home, runtime):
    with opened_device(context, home, runtime) as (page, device, _):
        connection = page.locator(".device-list")
        device.private("仅归档文字", archived=True)
        expect(connection).to_contain_text("新增 1 条")
        expect(connection).not_to_contain_text("其中已归档文字")
        if shots:
            page.screenshot(path=shots / "device-archive.png")
        click("停止连接", connection)
        expect(connection).to_have_count(0)
        click("设备登录", page.locator("[data-screen=accounts] tr").filter(has_text="测试设备-A"))
        expect(page.get_by_label("同时接收已归档私聊文字")).to_have_count(0)
        page.keyboard.press("Escape")
        click("更多模块", page)
        page.locator("[data-launch=enrich]").click()
        click("归档核对", page.locator("[data-screen=enrich]"))
        click("原文", page.locator(".as-coverage tr").filter(has_text=CONTACT))
        evidence = page.locator(".as-originals .as-evidence")
        expect(evidence).to_contain_text("仅归档文字")
        expect(evidence).not_to_contain_text("已归档来源")


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime:
        with TemporaryDirectory() as home, workspace(home, create=True) as call:
            check(call, runtime)
        with TemporaryDirectory() as home, sync_playwright() as playwright:
            browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
            check_ui(browser.new_context(offline=True), home, runtime)
            browser.close()
    print("Unified private texts, approved media, replay, live unread, reconnect and revocation passed.")
