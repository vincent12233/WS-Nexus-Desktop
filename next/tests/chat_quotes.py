"""An online reply target follows its own draft only while the workspace is unlocked."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, group_chat, workspace
from desktop import connect, shots
from device import CONTACT, account, jid, message, server, sync


def check(context, home, mock):
    with workspace(home, create=True) as call:
        grant = account(call)
        person = group_chat(call, "陈晓晴", CONTACT)
        thread = person["threadId"]
        other = call("workspace.start", customerId=person["id"], account="B")["threadId"]
        call("workspace.record", threadId=other, outgoing=False, text="我通过助理 B 报名了。")
        mock.messages = {jid(CONTACT): [message(CONTACT, "recent", "麻烦再发一下地址", stamp=1730000300),
                                        message(CONTACT, "first", "周五下午几点开始？")]}
        mock.chats = [dict(id=jid(CONTACT))]
        assert sync(call, mock, grant)["linked"] == 2
        first = call("workspace.thread", threadId=thread)["messages"][0]["id"]

    page, process, errors = connect(context, home)
    chat = page.locator(".chat-private")
    draft = chat.get_by_label("回复草稿", exact=True)
    quote = chat.locator(".chat-quote")
    reply = "周五 14:30 开始。"

    def click(label):
        page.get_by_role("button", name=label, exact=True).click()

    def switch(code):
        chat.locator(f'.person[title="陈晓晴 · 助理 {code}"]').click()
        expect(chat.locator(".messages")).to_contain_text("助理 B 报名" if code == "B" else "麻烦再发一下地址")

    def snap(name):
        if shots:
            page.mouse.move(2, 2)
            page.screenshot(path=shots / (name + ".png"), animations="disabled")

    def choose():
        chat.locator(".message").filter(has_text="周五下午").get_by_label("消息操作").click()
        click("在线引用回复")
        expect(quote).to_contain_text("周五下午")

    def unlock():
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入")
        page.locator("[data-tab=chat]").click()
        switch("A")

    try:
        unlock()
        choose()
        draft.fill(reply)
        snap("01-quote")
        switch("B")
        expect(quote).to_have_count(0)
        snap("02-other")
        switch("A")
        expect(draft).to_have_value(reply)
        expect(quote).to_contain_text("周五下午")
        snap("03-return")
        click("定位引用原文")
        expect(chat.locator(".chat-source")).to_be_focused()
        snap("04-locate")
        click("取消在线引用")
        expect(draft).to_be_focused()
        switch("B")
        switch("A")
        expect(quote).to_have_count(0)
        choose()
        click("工作区设置")
        click("锁定工作区")
        unlock()
        expect(draft).to_have_value(reply)
        expect(quote).to_have_count(0)
        choose()
        switch("B")
        with workspace(home) as peer:
            peer("workspace.draft", threadId=thread, text="另一窗口修改", expectedDraft=reply)
        switch("A")
        expect(draft).to_have_value("另一窗口修改")
        expect(quote).to_have_count(0)
        choose()
        switch("B")
        with workspace(home) as peer:
            peer("assistant.message", threadId=thread, ids=[first], op="delete")
        switch("A")
        expect(quote).to_have_count(0)
        expect(draft).to_have_value("另一窗口修改")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, server() as mock, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, locale="zh-CN", viewport={"width": 1280, "height": 800}), home, mock)
        browser.close()
    print("Quoted draft isolation, source focus, cancellation, lock and stale context passed")
