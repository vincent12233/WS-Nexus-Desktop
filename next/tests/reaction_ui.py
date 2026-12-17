"""Use the real desktop UI and encrypted Bridge to verify private reactions on a local device double."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace
from desktop import connect, shots
from device import CONTACT
from device_direct import temporary_device, until
from private_changes import start
from private_reactions import REACTION_DEVICE


def exercise(page, runtime, test, prefix):
    def call(action, **args):
        reply = page.evaluate("([action,args])=>dispatch({id:41234,action,args,session:window.sessionId})", [action, args])
        assert "error" not in reply, reply
        return reply["result"]

    def button(label, root=page):
        return root.get_by_role("button", name=label, exact=True)

    def snap(name):
        if shots:
            page.mouse.move(1, 1)
            page.wait_for_timeout(240)
            page.screenshot(path=shots / f"{prefix}-{name}.png")

    page.evaluate("""() => {
        const send = window.dispatch
        window.dispatch = async req => {
            const reply = await send(req)
            if (reply.result?.session) window.sessionId = reply.result.session
            return reply
        }
    }""")
    page.locator("input[name=password]").fill(PASSWORD)
    button("解锁并进入").click()
    expect(page.locator(".overview")).to_be_visible()
    target, device, ticket = start(call, runtime)
    test(page, device, button, snap, lambda: call("workspace.thread", **target)["messages"])
    call("device.stop", ticket=ticket)


def check(page, device, button, snap, read):
    question, answer = "那就定在周五下午三点，好吗？", "好的，到时见。"
    device.private(question, key="ASK", at=int(time())-62)
    device.private(answer, key="PLAN", outgoing=True, ack=3, at=int(time())-60)
    page.evaluate("window.dispatchEvent(new Event('nexus-devices'))")
    page.locator("nav [data-page=chat]").click()
    chat = page.locator(".chat-private")
    messages = chat.locator(".message")
    expect(messages).to_have_count(2, timeout=10000)
    expect(messages.last).to_contain_text("已读")
    draft = chat.get_by_label("回复草稿", exact=True)
    draft.fill("记得带上资料。")
    dialog = page.locator("dialog[open]").last
    local = dialog.get_by_role("group", name="仅本机可见的回应", exact=True)
    online = dialog.get_by_role("group", name="在线回应", exact=True)
    commands = lambda: device.commands("desktop-react")
    ids = [m["id"] for m in read()]

    def respond(key, emoji, mine=False):
        device.emit("desktop-reaction", phone=CONTACT, id=key, outgoing=key=="PLAN",
                    mine=mine, emoji=emoji, at=int(time()*1000))

    def confirm(key, emoji, previous, count, shot):
        outgoing = key == "PLAN"
        label = "确认在线回应" if emoji else "确认移除回应"
        expect(dialog).to_contain_text(answer if outgoing else question)
        expect(dialog).to_contain_text(CONTACT)
        expect(dialog.locator(".chat-reaction-review span")).to_have_text(previous + emoji)
        expect(button("取消", dialog)).to_be_in_viewport()
        expect(button(label, dialog)).to_be_in_viewport()
        snap(shot)
        assert len(commands()) == count
        button(label, dialog).click()
        cmd = until(lambda: commands()[count:] or page.wait_for_timeout(50))[0]
        assert (cmd["phone"], cmd["originalId"], cmd["outgoing"], cmd["emoji"]) == (CONTACT, key, outgoing, emoji)
        assert read()[int(outgoing)]["myReaction"] == previous
        device.emit("private-reacted", phone=CONTACT, id=cmd["id"], originalId=key,
                    outgoing=outgoing, emoji=emoji, at=int(time()*1000))
        expect(dialog).not_to_be_visible(timeout=10000)
        expect(draft).to_have_value("记得带上资料。")

    messages.first.click(button="right")
    expect(online).to_be_visible()
    for name in ("赞", "爱心", "大笑", "惊讶", "难过", "感谢"):
        expect(button(name, online)).to_be_enabled()
    expect(button("移除回应", online)).to_be_disabled()
    snap("menu")
    button("鼓掌", local).click()
    expect(messages.first).to_contain_text("👏")
    messages.first.click(button="right")
    button("爱心", online).click()
    button("取消", dialog).click()
    expect(dialog).not_to_be_visible()
    assert not commands() and not read()[0]["myReaction"]
    messages.first.click(button="right")
    button("赞", online).click()
    confirm("ASK", "👍", "", 0, "confirm")
    expect(messages.first.get_by_label("我回应 👍")).to_be_visible()
    messages.first.click(button="right")
    button("在线引用回复", dialog).click()
    quote = chat.locator(".chat-quote")
    expect(quote).to_contain_text(question)
    draft.focus()
    originals = messages.element_handles()
    respond("ASK", "❤️")
    respond("PLAN", "👏")
    expect(messages.first.get_by_label("对方回应 ❤️")).to_be_visible(timeout=10000)
    expect(messages.last.get_by_label("对方回应 👏")).to_be_visible(timeout=10000)
    assert all(row.evaluate("el => el.isConnected") for row in originals)
    expect(draft).to_be_focused()
    expect(quote).to_contain_text(question)
    button("取消在线引用", chat).click()
    expect(messages.first).to_contain_text("👏")
    snap("both")

    button("切换至深色").click()
    page.set_viewport_size(dict(width=780, height=650))
    respond("PLAN", "🙏", mine=True)
    expect(messages.last.get_by_label("我回应 🙏")).to_be_visible(timeout=10000)
    button("消息操作", messages.last).click()
    expect(button("感谢", online)).to_have_attribute("aria-pressed", "true")
    expect(button("感谢", online)).to_be_disabled()
    snap("menu-dark")
    button("大笑", online).click()
    confirm("PLAN", "😂", "🙏", 1, "replace")
    expect(messages.last.get_by_label("我回应 😂")).to_be_visible()
    expect(messages.last.get_by_label("我回应 🙏")).to_have_count(0)
    snap("dark")
    messages.last.click(button="right")
    button("移除回应", online).click()
    confirm("PLAN", "", "😂", 2, "remove")
    expect(messages.last.get_by_label("我回应 😂")).to_have_count(0)
    expect(messages.last.get_by_label("对方回应 👏")).to_be_visible()
    respond("ASK", "")
    expect(messages.first.get_by_label("对方回应 ❤️")).to_have_count(0, timeout=10000)
    expect(messages.first.get_by_label("我回应 👍")).to_be_visible()
    expect(messages.last).to_contain_text("已读")
    expect(draft).to_have_value("记得带上资料。")
    snap("removed")
    rows = read()
    assert [m["id"] for m in rows] == ids and [m["text"] for m in rows] == [question, answer]
    assert rows[0]["reaction"] == "👏"
    assert len(commands()) == 3 and not device.commands("send")


def run(test, prefix, source=REACTION_DEVICE):
    with TemporaryDirectory() as home, temporary_device(source) as runtime, sync_playwright() as pw:
        with workspace(home, create=True):
            pass
        browser = pw.chromium.launch(executable_path=which("chromium"))
        page, proc, errors = connect(browser.new_context(offline=True, viewport=dict(width=1366, height=768)), home)
        try:
            exercise(page, runtime, test, prefix)
            assert not errors, errors
        finally:
            page.close()
            proc.stdin.close()
            proc.wait(timeout=15)
            browser.close()


if __name__ == "__main__":
    run(check, "reaction")
    print("PASS desktop private reactions, both authors, replace/remove, cancellation and intact draft")
