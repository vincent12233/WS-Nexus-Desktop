"""Desktop private chat through a disconnect, renewed permissions and live message updates."""
from time import time
from playwright.sync_api import expect
from device import CONTACT
from device_direct import until
from device_seen import SEEN_DEVICE
from private_changes import change
from reaction_ui import run


def check(page, device, button, snap, read):
    question = "那就定在周五下午三点，好吗？"
    stamp = int(time()) - 60
    device.private(question, key="ASK", at=stamp-2)
    device.private("好的，到时见。", key="PLAN", outgoing=True, ack=1, at=stamp)
    page.evaluate("window.dispatchEvent(new Event('nexus-devices'))")
    page.locator("nav [data-page=chat]").click()
    chat = page.locator(".chat-private")
    messages = chat.locator(".message")
    connection = chat.locator(".chat-connection")
    draft = chat.get_by_label("回复草稿", exact=True)
    dialog = page.locator("dialog[open]").last
    send = button("在线发送", chat)
    quote = chat.locator(".chat-quote")
    hint = chat.locator(".chat-reply-actions [role=status]")

    def receipt(label):
        expect(messages.last.locator(".chat-receipt")).to_have_text(label, timeout=10000)
        expect(page.locator(".chat-person .chat-receipt")).to_have_attribute("aria-label", label)

    def resume():
        index = len(device.commands("sync-settings"))
        device.emit("online")
        until(lambda: device.commands("sync-settings")[index:] or page.wait_for_timeout(80))
        device.emit("archive-wait")
        expect(connection).to_contain_text("核对接收范围", timeout=10000)

    def expire(confirm, shot):
        # Even a rapid reconnect must invalidate the confirmation on the old connection.
        expect(confirm).to_be_enabled()
        device.emit("reconnecting")
        resume()
        expect(confirm).to_be_disabled()
        device.emit("archive-ready")
        expect(connection).to_contain_text("可核对发送", timeout=10000)
        expect(confirm).to_be_disabled()
        expect(dialog).to_contain_text("连接已变化")
        snap(shot)
        button("取消", dialog).click()

    expect(messages).to_have_count(2, timeout=10000)
    receipt("服务器已接收")
    originals = [m["id"] for m in read()]
    draft.fill("记得带上资料。")
    seen = button("回传已读", dialog)
    submit_seen = button("确认回传已读", dialog)
    reads = lambda: device.commands("desktop-read")
    messages.first.click(button="right")
    expect(seen).to_be_enabled()
    assert not reads()
    snap("seen-menu")
    seen.click()
    for text in (question, CONTACT, "蓝钩"):
        expect(dialog).to_contain_text(text)
    expect(submit_seen).to_be_in_viewport()
    snap("seen")
    button("取消", dialog).click()
    expect(dialog).not_to_be_visible()
    expect(draft).to_have_value("记得带上资料。")
    assert not reads()
    messages.first.click(button="right")
    button("在线引用回复", dialog).click()
    expect(quote).to_contain_text(question)
    snap("online")
    send.click()
    dialog.get_by_role("checkbox").check()
    expect(button("确认发送这一条", dialog)).to_be_enabled()
    device.emit("reconnecting")
    expect(connection).to_contain_text("正在重连", timeout=10000)
    expect(dialog).not_to_be_visible()
    expect(send).to_be_disabled()
    expect(hint).to_contain_text("正在重连")
    draft.press("Control+Enter")
    draft.press("Enter")
    expect(dialog).not_to_be_visible()
    snap("offline")
    button("切换至深色").click()
    page.set_viewport_size(dict(width=780, height=650))
    resume()
    expect(send).to_be_disabled()
    expect(hint).to_contain_text("核对接收范围")
    expect(quote).to_contain_text(question)
    snap("recover")
    device.emit("archive-ready")
    expect(send).to_be_enabled(timeout=10000)
    send.click()
    expect(dialog.get_by_role("checkbox")).not_to_be_checked()
    expect(dialog.locator(".chat-quote")).to_contain_text(question)
    button("保留草稿", dialog).click()

    messages.first.click(button="right")
    seen.click()
    expire(submit_seen, "seen-stale")
    messages.first.click(button="right")
    seen.click()
    assert not reads()
    submit_seen.click()
    cmd, = until(lambda: reads() or page.wait_for_timeout(50))
    assert cmd["phone"] == CONTACT and cmd["originalId"] == "ASK"
    assert cmd["connectionId"] == device.commands("sync-settings")[-1]["connectionId"]
    expect(button("正在核对…", dialog)).to_be_disabled()
    device.emit("private-read", id=cmd["id"], phone=CONTACT, originalId="ASK")
    expect(dialog).not_to_be_visible(timeout=10000)
    expect(page.get_by_text("已提交已读回执", exact=False)).to_be_visible()
    expect(quote).to_contain_text(question)
    expect(draft).to_have_value("记得带上资料。")
    receipt("服务器已接收")
    snap("seen-done")
    draft.focus()
    device.emit("desktop-ack", id="PLAN", phone=CONTACT, outgoing=True, ack=2)
    device.emit("desktop-reaction", id="PLAN", phone=CONTACT, outgoing=True, mine=False, emoji="👍", at=int(time()*1000))
    receipt("已送达")
    expect(messages.last.get_by_label("对方回应 👍")).to_be_visible(timeout=10000)
    expect(quote).to_contain_text(question)
    snap("received")
    change(device, "ASK", "时间改到周五下午四点。")
    device.emit("desktop-ack", id="PLAN", phone=CONTACT, outgoing=True, ack=3)
    expect(messages.first).to_contain_text("已编辑", timeout=10000)
    receipt("已读")
    expect(quote).not_to_be_visible()
    snap("edit")
    change(device, "ASK")
    expect(messages.first).to_contain_text("消息已撤回", timeout=10000)
    expect(draft).to_be_focused()
    expect(draft).to_have_value("记得带上资料。")
    snap("revoked")

    button("切换至浅色").click()
    page.set_viewport_size(dict(width=1366, height=768))
    messages.last.click(button="right")
    button("在线编辑", dialog).click()
    edit = dialog.get_by_label("修改后的消息")
    review = button("核对修改", dialog)
    edit.fill("好的，我会提前到。")
    expect(review).to_be_enabled()
    device.emit("reconnecting")
    expect(review).to_be_disabled(timeout=10000)
    expect(dialog).to_contain_text("可继续编辑")
    snap("edit-paused")
    edit.fill("好的，我会提前十分钟到。")
    resume()
    device.emit("archive-ready")
    expect(review).to_be_enabled(timeout=10000)
    expect(edit).to_have_value("好的，我会提前十分钟到。")
    page.keyboard.press("Escape")

    button("切换至深色").click()
    page.set_viewport_size(dict(width=780, height=650))
    messages.last.click(button="right")
    like = button("赞", dialog.get_by_role("group", name="在线回应", exact=True))
    expect(like).to_be_visible()
    expect(seen).to_have_count(0)
    like.click()
    expire(button("确认在线回应", dialog), "expired")
    assert [m["id"] for m in read()] == originals
    assert len(reads()) == 1
    assert not any(device.commands(action) for action in ("send", "desktop-change", "desktop-react"))


if __name__ == "__main__":
    run(check, "recovery", SEEN_DEVICE)
    print("PASS reconnect, stale confirmations, original quote and draft, explicit read, receipts, reaction, edit and revoke")
