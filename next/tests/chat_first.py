"""A second arrival must not steal the first conversation of an initially empty inbox."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, group_customer, workspace
from chat_live import receive
from desktop import connect, shots


def check(context, home):
    with workspace(home, create=True) as call:
        call("assistant.authorize", account="A", archive=True)
        group_customer(call, "客户甲", "0960001000")
        group_customer(call, "客户乙", "0960002000")
        assert not call("workspace.snapshot")["contacts"]

    page, process, errors = connect(context, home)
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入").click()
        page.locator("nav [data-page=chat]").click()
        expect(page.locator(".empty-chat")).to_be_visible()
        chat = page.locator(".chat-private")
        expect(chat.get_by_label("搜索会话")).to_be_visible()
        rows = chat.locator(".person")
        messages = chat.locator(".messages")
        draft = chat.get_by_label("回复草稿", exact=True)
        with workspace(home) as peer:
            receive(peer, "0960001000", "30", "上午可以吗？")
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(messages).to_contain_text("上午可以吗？", timeout=12000)
            draft.fill("上午十点可以。")
            expect(rows.first.locator(".draft-label")).to_be_visible()
            if shots:
                page.screenshot(path=shots / "first-draft.png")

            receive(peer, "0960002000", "31", "下午方便吗？")
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(rows).to_contain_text(["客户乙", "客户甲"], timeout=12000)
            expect(messages.locator(".message")).to_be_visible()
            if shots:
                page.screenshot(path=shots / "second-arrival.png")
            expect(rows.last).to_have_attribute("aria-current", "true")
            expect(messages).to_contain_text("上午可以吗？")
            expect(draft).to_be_focused()
            expect(draft).to_have_value("上午十点可以。")
            expect(rows.first.get_by_label("未读 1")).to_be_visible()
            assert peer("workspace.snapshot")["contacts"][0]["unread"]

            rows.first.click()
            expect(messages).to_contain_text("下午方便吗？")
            expect(draft).to_have_value("")
            expect(rows.first.get_by_label("未读 1")).to_have_count(0)
            assert not peer("workspace.snapshot")["contacts"][0]["unread"]
            rows.last.click()
            expect(draft).to_have_value("上午十点可以。")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1250, "height": 800}), home)
        browser.close()
    print("First chat selection, draft focus, unread and explicit switching passed.")
