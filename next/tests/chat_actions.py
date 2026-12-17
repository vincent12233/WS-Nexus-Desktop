"""Online messages and evidence should never offer unavailable local edits."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, group_chat, workspace
from desktop import connect, shots
from device import account, CONTACT, jid, message, server, sync


def seed(home):
    with server() as mock, workspace(home, create=True) as call:
        auth = account(call)
        contact = group_chat(call, "林晓亭", CONTACT)
        thread = contact["threadId"]
        mock.chats = [dict(id=jid(CONTACT))]
        mock.messages = {jid(CONTACT): [dict(message(CONTACT, "REPLY", "明天下午两点，已帮您预约。", True), ack=3)]}
        assert sync(call, mock, auth)["linked"] == 1
        for text, outgoing in [("您的职业是什么？", True), ("教师", False), ("已登记您的资料。", True)]:
            call("workspace.record", threadId=thread, outgoing=outgoing, text=text)
        assert call("assistant.analyze")["added"] == 1
        online, question, answer, local = [m["id"] for m in call("workspace.thread", threadId=thread)["messages"]]
        target = dict(threadId=thread, customerId=contact["id"], account="A")
        for op in ("edit", "recall"):
            call("assistant.message", "只能编辑或撤回本机记录", **target, op=op, ids=[online], value="替换")
        for key in (question, answer):
            call("assistant.message", "已用作证据", **target, op="delete", ids=[local, key])
        assert call("assistant.history", threadId=thread, selection=[question, local])["access"] == "evidence"


def check(page):
    chat = page.locator(".chat-private")
    dialog = chat.locator("dialog[open]")

    def button(name):
        return dialog.get_by_role("button", name=name, exact=True)

    def menu(text):
        chat.locator(".message").filter(has_text=text).click(button="right")
        expect(dialog).to_be_visible()

    page.locator("input[name=password]").fill(PASSWORD)
    page.get_by_role("button", name="解锁并进入").click()
    page.locator("[data-tab=chat]").click()
    menu("明天下午")
    expect(button("本机删除")).to_be_visible()
    expect(button("编辑回复")).to_have_count(0)
    expect(button("本机撤回")).to_have_count(0)
    expect(button("在线引用回复")).to_be_visible()
    expect(dialog.get_by_role("group", name="仅本机可见的回应")).to_be_visible()
    expect(button("移除回应")).to_be_disabled()
    button("赞").click()
    expect(chat.locator(".chat-markers")).to_contain_text("👍")
    chat.get_by_role("button", name="会话工具").click()
    button("查找历史").click()
    dialog.locator(".chat-results button").filter(has_text="明天下午").click()
    expect(button("赞")).to_have_attribute("aria-pressed", "true")
    expect(button("在线引用回复")).to_be_visible()
    expect(button("本机删除")).to_be_visible()
    if shots:
        page.screenshot(path=shots / "actions-history.png", animations="disabled")
    button("移除回应").click()
    expect(chat.locator(".chat-markers")).to_have_count(0)
    menu("您的职业")
    expect(dialog).to_contain_text("原文受保护")
    for label in ("编辑回复", "本机撤回", "本机删除"):
        expect(button(label)).to_have_count(0)
    page.keyboard.press("Escape")
    menu("已登记")
    expect(button("本机撤回")).to_be_visible()
    button("编辑回复").click()
    dialog.get_by_label("修改内容").fill("资料已更新")
    button("保存修改").click()
    expect(chat.locator(".messages")).to_contain_text("资料已更新")
    menu("资料已更新")
    button("本机撤回").click()
    button("确认撤回").click()
    menu("已在本机撤回")
    expect(dialog).to_contain_text("已清理")
    expect(button("星标")).to_have_count(0)
    expect(button("本机删除")).to_have_count(0)


if __name__ == "__main__":
    with TemporaryDirectory() as home, sync_playwright() as pw:
        seed(home)
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        page, proc, errors = connect(browser.new_context(offline=True, locale="zh-CN"), home)
        try:
            check(page)
            assert not errors, errors
        finally:
            page.close()
            proc.stdin.close()
            proc.wait(timeout=10)
            browser.close()
    print("Message actions, protected selections and local reactions passed")
