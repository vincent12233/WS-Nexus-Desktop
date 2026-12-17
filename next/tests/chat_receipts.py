"""Late receipts for the open private transcript after a large historical backfill."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, group_chat, workspace
from desktop import connect, shots
from device import CONTACT, OTHER, account, grant, jid, message, server, sync


def check(context, home, mock):
    first = dict(message(CONTACT, "FIRST", "早期回复", True), ack=1)
    last = dict(message(CONTACT, "LAST", "最近回复", True, 1730000200), ack=1)
    other = dict(message(OTHER, "OTHER", "其他会话", True), ack=1)
    mock.page_size = 100
    mock.chats = [dict(id=jid(phone)) for phone in (CONTACT, OTHER)]
    with workspace(home, create=True) as call:
        auth = account(call)
        thread = group_chat(call, "回执测试", CONTACT)["threadId"]
        group_chat(call, "同账号客户", OTHER)
        mock.messages = {jid(CONTACT): [last, first], jid(OTHER): [other]}
        assert sync(call, mock, auth)["linked"] == 3
        # Neither of the two original receipts belongs to the last 100 inserts anymore.
        mock.messages[jid(CONTACT)] = [
            dict(message(CONTACT, f"M{i}", f"补收 {i}", True, 1730000000+i), ack=1)
            for i in range(100, 0, -1)]
        assert sync(call, mock, auth)["linked"] == 100

    page, process, errors = connect(context, home)
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入").click()
        page.locator("nav [data-page=chat]").click()
        chat = page.locator(".chat-private")
        latest = chat.locator(".message").filter(has_text="最近回复").locator(".chat-receipt")
        expect(latest).to_have_text("服务器已接收")
        with workspace(home) as peer:
            mock.messages = {jid(CONTACT): [dict(last, ack=3)], jid(OTHER): [other]}
            assert sync(peer, mock, grant(peer))["duplicate"] == 2
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(chat.locator(".person").first.get_by_label("已读")).to_be_visible(timeout=12000)
            expect(latest).to_have_text("已读")
            if shots:
                page.screenshot(path=shots / "latest.png")

            page.keyboard.press("Control+f")
            page.get_by_placeholder("查找原文或译文").fill("早期回复")
            page.locator(".chat-results button").filter(has_text="早期回复").click()
            anchor = chat.locator(".chat-anchor .chat-receipt")
            expect(anchor).to_have_text("服务器已接收")
            mock.messages = {jid(CONTACT): [dict(first, ack=2)], jid(OTHER): [dict(other, ack=3)]}
            assert sync(peer, mock, grant(peer))["duplicate"] == 2
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(anchor).to_have_text("已送达", timeout=12000)
            expect(anchor).to_be_in_viewport()
            if shots:
                page.screenshot(path=shots / "history.png")

            latest_row, other_row = peer("workspace.snapshot")["contacts"]
            latest_id, foreign_id = latest_row["lastId"], other_row["lastId"]
            def receipts(**args):
                return peer("workspace.receipts", threadId=thread, **args)["receipts"]
            assert len(receipts()) == 100
            assert receipts(ids=[]) == {}
            assert receipts(ids=[foreign_id, latest_id, latest_id]) == {str(latest_id): "已读"}
            ids = [m["id"] for m in peer("workspace.thread", threadId=thread)["messages"]]
            ids.extend(m["id"] for m in peer("workspace.thread", threadId=thread, before=ids[0])["messages"])
            assert len(receipts(ids=ids)) == 102
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, server() as mock, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1250, "height": 800}), home, mock)
        browser.close()
    print("Late receipts, history anchor, multiple pages and thread isolation passed.")
