"""Confirm one private online change at a time in the real desktop UI against a disposable device."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace
from desktop import connect, shots
from device import CONTACT
from device_direct import temporary_device, until
from outbound_changes import CHANGE_DEVICE
from private_changes import start


def check(page, runtime):
    def call(action, **args):
        result = page.evaluate("([action,args])=>dispatch({id:41234,action,args,session:window.sessionId})", [action, args])
        assert "error" not in result, result
        return result["result"]

    def click(name):
        page.get_by_role("button", name=name, exact=True).click()

    def snap(name):
        if shots:
            page.mouse.move(1, 1)
            page.wait_for_timeout(240)
            page.screenshot(path=shots / f"outbound-{name}.png")

    page.evaluate("""() => {
        const send = window.dispatch
        window.dispatch = async req => {
            const reply = await send(req)
            if (reply.result?.session) window.sessionId = reply.result.session
            return reply
        }
    }""")
    page.locator("input[name=password]").fill(PASSWORD)
    click("解锁并进入")
    expect(page.locator(".overview")).to_be_visible()
    target, device, ticket = start(call, runtime)
    original, edited = "周五下午两点见。", "周五下午三点见。"
    device.private("方便再确认一下时间吗？", key="ASK", at=int(time())-62)
    device.private(original, key="PLAN", outgoing=True, ack=3, at=int(time())-60)
    page.evaluate("window.dispatchEvent(new Event('nexus-devices'))")
    page.locator("nav [data-page=chat]").click()
    chat = page.locator(".chat-private")
    messages = chat.locator(".message")
    expect(messages).to_have_count(2, timeout=10000)
    expect(messages.last).to_contain_text("已读")
    draft = chat.get_by_label("回复草稿", exact=True)
    draft.fill("记得带上资料。")
    dialog = page.locator("dialog[open]").last
    commands = lambda: device.commands("desktop-change")

    def confirm(label, kind, text, n):
        expect(dialog).to_contain_text(CONTACT)
        expect(dialog.get_by_role("button", name="取消", exact=True)).to_be_in_viewport()
        expect(dialog.get_by_role("button", name=label, exact=True)).to_be_in_viewport()
        assert len(commands()) == n
        click(label)
        cmd = until(lambda: commands()[n:] or page.wait_for_timeout(50))[0]
        assert call("workspace.thread", **target)["messages"][-1]["text"] == (original if not n else edited)
        assert cmd["phone"] == CONTACT and cmd["originalId"] == "PLAN" and cmd["text"] == text
        device.emit("private-changed", id=cmd["id"], originalId="PLAN", change=kind,
                    phone=CONTACT, outgoing=True, at=int(time()))
        expect(dialog).not_to_be_visible(timeout=10000)
        expect(draft).to_have_value("记得带上资料。")

    messages.first.click(button="right")
    expect(dialog).to_contain_text("方便再确认一下时间吗？")
    for label in ("在线编辑", "在线撤回"):
        expect(dialog.get_by_role("button", name=label, exact=True)).to_have_count(0)
    page.keyboard.press("Escape")
    messages.last.click(button="right")
    expect(dialog).to_contain_text(original)
    snap("menu")
    click("在线编辑")
    editor = dialog.get_by_label("修改后的消息", exact=True)
    expect(editor).to_have_value(original)
    expect(dialog.get_by_role("button", name="核对修改", exact=True)).to_be_disabled()
    editor.fill("周五下午四点见。")
    click("核对修改")
    click("返回修改")
    expect(editor).to_have_value("周五下午四点见。")
    editor.fill(edited)
    snap("editor")
    click("核对修改")
    expect(dialog).to_contain_text(original)
    expect(dialog).to_contain_text(edited)
    snap("edit")
    confirm("确认在线编辑", "edit", edited, 0)
    expect(messages.last).to_contain_text(edited)
    expect(messages.last).to_contain_text("已编辑")
    snap("edited")
    click("切换至深色")
    page.set_viewport_size(dict(width=780, height=650))
    messages.last.get_by_label("消息操作").click()
    expect(dialog.get_by_role("button", name="在线撤回", exact=True)).to_be_visible()
    snap("menu-dark")
    click("在线撤回")
    expect(dialog).to_contain_text(edited)
    page.keyboard.press("Escape")
    expect(dialog).not_to_be_visible()
    assert len(commands()) == 1
    messages.last.click(button="right")
    click("在线撤回")
    expect(dialog).to_contain_text(edited)
    snap("revoke")
    confirm("确认在线撤回", "revoke", "", 1)
    expect(messages.last).to_contain_text("消息已撤回")
    expect(messages).to_have_count(2)
    assert len(commands()) == 2 and not device.commands("send")
    snap("revoked")
    call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with TemporaryDirectory() as home, temporary_device(CHANGE_DEVICE) as runtime, sync_playwright() as pw:
        with workspace(home, create=True):
            pass
        browser = pw.chromium.launch(executable_path=which("chromium"))
        page, proc, errors = connect(browser.new_context(offline=True, viewport=dict(width=1366, height=768)), home)
        try:
            check(page, runtime)
            assert not errors, errors
        finally:
            page.close()
            proc.stdin.close()
            proc.wait(timeout=15)
            browser.close()
    print("PASS desktop private edit, revoke, preserved draft and explicit confirmation")
