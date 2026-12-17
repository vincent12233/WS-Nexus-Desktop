"""Desktop group seats through the encrypted Bridge and a synthetic loopback server."""
from base64 import b64decode
from hashlib import sha256
import re
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from chat_composer import transfer
from desktop import connect, shots
from device import solid_png
from seat_media import Files, add
from seat_online import FIRST, SECOND, SELF, TITLE, VIP, Server


def check(context, home, server):
    support = dict(role="support", account="S")
    vip = dict(role="vip", account="V")
    with workspace(home, create=True) as call:
        for seat in (support, vip):
            call("maintenance.account", role=seat["role"], code=seat["account"], operation="bind",
                 binding="测试-" + seat["account"], transport="waha", scope="all")
        local_id = call("assistant.room", **support, op="create", name="本地旧群")["id"]
        call("assistant.room", **support, op="draft", id=local_id, text="接入前的草稿")

    page, process, errors = connect(context, home)
    page.set_default_timeout(45000)
    expect.set_options(timeout=45000)
    dialog = page.locator("dialog[open]").last
    chat = page.locator(".chat-seats")
    draft = chat.get_by_placeholder("输入回复草稿")
    messages = chat.locator(".messages")

    def button(name):
        return page.get_by_role("button", name=name, exact=True)

    def login(seat, phone, send):
        page.keyboard.press("Alt+2" if seat == support else "Alt+3")
        button("连接账号").click()
        dialog.get_by_label("本机端口").fill(str(server.port))
        dialog.get_by_label("会话名称").fill(seat["role"])
        dialog.get_by_label("访问密钥").fill("test")
        dialog.get_by_label("我允许检查").check()
        button("核对身份").click()
        expect(dialog).to_contain_text(phone)
        files = dialog.get_by_label("本次允许向已选群")
        expect(files).to_have_count(0)
        if send:
            permission = dialog.get_by_label("允许逐条发送")
            permission.check()
            expect(files).not_to_be_checked()
            files.check()
            permission.uncheck()
            expect(files).to_have_count(0)
            permission.check()
            expect(files).not_to_be_checked()
            files.check()
        dialog.get_by_label("我确认这是").check()
        button("读取群目录").click()
        button("在线群目录").click()
        expect(dialog.locator(".seat-choices button")).to_have_count(2)

    def watch(media=False):
        expect(button("仅文字")).to_have_attribute("aria-pressed", "true")
        if media:
            dialog.get_by_role("checkbox").check()
            button("文字和附件").click()
        expect(button("确认接收")).to_be_disabled()
        dialog.get_by_role("checkbox").check()
        button("确认接收").click()
        expect(button("停止接收")).to_be_visible()
        expect(chat.locator(".seat-status")).to_contain_text(FIRST)

    def send(label, text):
        before = len(server.posts)
        button(label).click()
        expect(dialog).to_contain_text(SELF)
        expect(dialog).to_contain_text(FIRST)
        expect(dialog.get_by_label("群消息内容")).to_have_value(text)
        confirm = button("确认发送这一条")
        expect(confirm).to_be_disabled()
        dialog.get_by_role("checkbox").check()
        assert len(server.posts) == before
        confirm.click()

    def files():
        source = "周五测试班 · 文件样本".encode()
        name = "课件 01.txt"
        confirm = button("确认发送附件")

        def stage(filename, label="群附件"):
            with page.expect_file_chooser() as chooser:
                button(label).click()
            chooser.value.set_files(dict(name=filename, mimeType="text/plain", buffer=source))
            expect(button("核对附件")).to_be_enabled()
            expect(button("在线发送")).to_have_count(0)
            button("核对附件").click()
            expect(dialog).to_contain_text(filename)
            expect(dialog).to_contain_text(FIRST)
            expect(dialog).to_contain_text(SELF)
            expect(dialog).not_to_contain_text("请人工确认")
            expect(dialog.locator(".chat-file-preview")).to_have_text(source.decode())
            expect(dialog.locator("code")).to_have_text(sha256(source).hexdigest().upper())

        for event, filename in (("paste", "粘贴.png"), ("drop", "拖入.txt")):
            assert not transfer(draft, event, [filename])
            expect(chat.locator(".seat-file")).to_contain_text(filename)
            expect(draft).to_have_value("请人工确认")
            button("移除群附件").click()
        stage(name)
        expect(confirm).to_be_disabled()
        if shots:
            for width in (390, 1280):
                page.set_viewport_size(dict(width=width, height=800))
                assert dialog.evaluate("d=>d.clientWidth>=d.scrollWidth")
                page.screenshot(path=shots / f"seat-file-{width}.png")
        button("保留附件").click()
        expect(draft).to_have_value("请人工确认")
        button("移除群附件").click()
        expect(button("在线发送")).to_be_enabled()
        assert len(server.posts) == 3
        stage(name)
        server.mode = "reject"
        dialog.get_by_role("checkbox").check()
        confirm.click()
        expect(dialog.get_by_role("alert")).to_contain_text("未发出")
        button("返回会话").click()
        server.mode = "ok"
        button("核对附件").click()
        expect(confirm).to_be_disabled()
        dialog.get_by_role("checkbox").check()
        confirm.click()
        expect(messages).to_contain_text("[附件] " + name)
        expect(draft).to_have_value("请人工确认")
        expect(chat.locator(".compose .seat-file")).to_have_count(0)
        assert len(server.posts) == 5
        assert all(post["caption"] == "" and post["file"]["filename"] == name and
                   b64decode(post["file"]["data"]) == source for post in server.posts[3:])

        server.mode = "unknown"
        stage(name)
        dialog.get_by_role("checkbox").check()
        confirm.click()
        expect(dialog.get_by_role("alert")).to_contain_text("发送结果未知")
        submitted = server.posts.copy()
        assert len(submitted) == 6 and submitted[-1] == submitted[4], (len(submitted), server.errors)
        button("返回会话").click()
        button("移除群附件").click()
        stage("同一文件改名.txt", "核对上次附件")
        expect(confirm).to_have_count(0)
        dialog.get_by_label("手机显示已发出").check()
        dialog.get_by_role("checkbox").check()
        button("登记结果").click()
        expect(button("在线发送")).to_be_enabled()
        expect(draft).to_have_value("请人工确认")
        assert server.posts == submitted, "登记附件结果时产生额外请求"

        server.mode = "ok"
        with page.expect_file_chooser() as chooser:
            button("群附件").click()
        chooser.value.set_files(dict(name=name, mimeType="text/plain", buffer=source))
        include = chat.get_by_label("将回复草稿作为附件说明")
        expect(include).not_to_be_checked()
        include.check()
        draft.fill("字" * 1025)
        expect(button("核对附件")).to_be_disabled()
        include.uncheck()
        expect(button("核对附件")).to_be_enabled()
        include.check()
        draft.fill("")
        expect(button("核对附件")).to_be_disabled()
        caption = "请阅读课件\n下周五前完成"
        draft.fill(caption)
        page.set_viewport_size(dict(width=390, height=800))
        assert chat.locator(".compose .seat-file").evaluate("el=>el.clientWidth>=el.scrollWidth")
        if shots:
            page.screenshot(path=shots / "seat-caption-390.png")
        button("核对附件").click()
        expect(dialog.get_by_label("群附件说明")).to_have_value(caption)
        assert dialog.evaluate("el=>el.clientWidth>=el.scrollWidth")
        if shots:
            page.screenshot(path=shots / "seat-caption-review-390.png")
        expect(confirm).to_be_disabled()
        dialog.get_by_role("checkbox").check()
        assert server.posts == submitted
        confirm.click()
        expect(draft).to_have_value("")
        expect(messages.locator(".message.outgoing").last).to_contain_text("[附件] " + name + "\n" + caption)
        assert len(server.posts) == len(submitted) + 1 and server.posts[-1]["caption"] == caption
        page.set_viewport_size(dict(width=1280, height=800))
        draft.fill("请人工确认")
        draft.blur()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        button("解锁并进入").click()
        page.locator("[data-tab=chat]").click()
        server.incoming("support", FIRST, "\n".join(f"课表第 {i} 行" for i in range(32)), stamp=1730000001)
        server.RequestHandlerClass = Files
        server.files, server.fetches = {}, []
        image = b64decode(solid_png())
        add(server, "课表.png", image, "image/png")["timestamp"] = 1730000010
        login(support, SELF, True)
        button("刷新群目录").click()
        dialog.get_by_placeholder("搜索在线群名或群编号").fill(FIRST)
        expect(dialog.locator(".seat-choices button")).to_have_count(1)
        expect(dialog).not_to_contain_text(SECOND)
        dialog.locator(".seat-choices button").click()
        button("关联已有会话").click()
        dialog.locator(".seat-choices button").filter(has_text="本地旧群").click()
        watch(media=True)
        expect(draft).to_have_value("接入前的草稿")
        expect(messages).to_contain_text("客服群来信")
        expect(messages).to_contain_text("课表第 31 行")
        expect(chat.locator(".person")).to_have_count(1)
        page.set_viewport_size(dict(width=390, height=780))
        button("会话列表").click()
        expect(chat.get_by_role("searchbox", name="搜索群聊")).to_be_focused()
        page.keyboard.press("Escape")
        expect(button("会话列表")).to_be_focused()
        attachment = messages.locator(".chat-attachment")
        attachment.click()
        expect(messages.locator("img.chat-image")).to_be_in_viewport(ratio=1)
        button("放大查看 · 课表.png").click()
        expect(dialog.locator("img")).to_be_visible()
        page.keyboard.press("Escape")
        export = button("导出本机附件")
        expect(export).to_be_in_viewport(ratio=1)
        with page.expect_download() as download:
            export.click()
        assert download.value.path().read_bytes() == image and len(server.fetches) == 1
        attachment.click()
        page.set_viewport_size(dict(width=1280, height=800))
        expect(draft).to_have_value("接入前的草稿")
        draft.fill("正在编辑的回复")
        messages.evaluate("e => e.scrollTop = 0")
        expect(button("回到底部")).to_be_visible()
        latest = server.incoming("support", FIRST, "刚收到的群消息")
        draft.blur()
        expect(button("查看最新记录")).to_be_visible()
        unread = chat.locator('.person i[aria-label="未读 1"]')
        expect(unread).to_have_text("1")
        expect(messages).not_to_contain_text("刚收到的群消息")
        messages.evaluate("e => e.scrollTop = e.scrollHeight")
        expect(messages).to_contain_text("刚收到的群消息")
        expect(unread).to_have_count(0)
        expect(button("查看最新记录")).to_be_hidden()
        expect(draft).to_have_value("正在编辑的回复")
        assert not server.posts
        if shots:
            page.screenshot(path=shots / "seat-receive.png")
        expect(messages.locator(".message").filter(has_text="课表.png").locator(".bubble-tools")).to_have_count(0)
        messages.locator(".message").filter(has_text="刚收到的群消息").get_by_role("button", name="在线引用回复").click()
        expect(draft).to_be_focused()
        expect(button("群附件")).to_have_count(0)
        expect(button("记录回复")).to_have_count(0)
        draft.press("Control+Enter")
        expect(dialog.locator(".chat-quote")).to_contain_text("刚收到的群消息")
        button("保留草稿").click()
        assert not server.posts
        server.mode = "reject"
        send("在线发送", "正在编辑的回复")
        expect(dialog.get_by_role("alert")).to_contain_text("未发出")
        button("返回会话").click()
        expect(draft).to_have_value("正在编辑的回复")
        expect(chat.locator(".chat-quote")).to_contain_text("刚收到的群消息")
        server.mode = "ok"
        send("重新发送", "正在编辑的回复")
        expect(draft).to_have_value("")
        expect(chat.locator(".chat-quote")).to_have_count(0)
        assert [p["reply_to"] for p in server.posts] == [latest["id"]] * 2
        expect(messages.locator(".seat-delivery")).to_have_text(re.compile("服务器已接收|已读"))
        expect(messages.locator(".seat-delivery")).to_have_text("已读")
        expect(messages.locator(".chat-receipt[data-state=read] svg")).to_have_count(1)
        expect(chat.locator(".person .chat-receipt")).to_have_attribute("aria-label", "已读")
        expect(chat.locator(".person")).to_contain_text("我：")
        expect(messages.locator(".message.outgoing")).to_have_count(1)
        assert len(server.posts) == 2
        server.mode = "unknown"
        draft.fill("请人工确认")
        send("在线发送", "请人工确认")
        expect(dialog.get_by_role("alert")).to_contain_text("发送结果未知")
        submitted = server.posts.copy()
        assert [p.get("text") for p in submitted] == ["正在编辑的回复", "正在编辑的回复", "请人工确认"], (submitted, server.errors)
        button("返回会话").click()
        expect(button("核对上次发送")).to_be_enabled()
        draft.fill("")
        button("找回草稿副本 · 1").click()
        button("恢复到空白草稿").click()
        expect(draft).to_have_value("请人工确认")
        button("核对上次发送").click()
        expect(button("登记结果")).to_be_disabled()
        expect(button("确认发送这一条")).to_have_count(0)
        dialog.get_by_label("手机确认未发出").check()
        dialog.get_by_role("checkbox").check()
        button("登记结果").click()
        expect(button("在线发送")).to_be_enabled()
        expect(draft).to_have_value("请人工确认")
        assert server.posts == submitted, "登记群消息结果时产生额外请求"
        files()
        button("停止接收").click()
        button("确认停止接收").click()
        expect(button("在线发送")).to_have_count(0)
        button("继续接收").click()
        dialog.locator(".seat-choices button").filter(has_text=FIRST).click()
        watch()
        expect(chat.locator(".person")).to_have_count(1)
        expect(draft).to_have_value("请人工确认")

        login(vip, VIP, False)
        dialog.locator(".seat-choices button").filter(has_text=FIRST).click()
        expect(button("新建本机会话")).to_have_attribute("aria-pressed", "true")
        watch()
        expect(messages).to_contain_text("VIP 群来信")
        expect(button("在线引用回复")).to_have_count(0)
        expect(button("群附件")).to_have_count(0)
        expect(chat.get_by_label("选择群附件")).to_have_count(0)
        expect(messages).not_to_contain_text("客服群来信")
        expect(button("在线发送")).to_have_count(0)
        expect(draft).to_have_value("")
        draft.fill("本机记录")
        button("记录回复").click()
        expect(messages).to_contain_text("本机记录")
        assert [post["text"] for post in server.posts if "text" in post] == ["正在编辑的回复", "正在编辑的回复", "请人工确认"]
        assert all(post["session"] == "support" and post["chatId"] == FIRST for post in server.posts)
        assert not [e for e in errors if not e.startswith("blob:")], errors
    except Exception:
        if shots:
            page.screenshot(path=shots / "seat-failed.png")
        print(errors, page.locator("body").inner_text()[-800:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=20)
    with workspace(home) as call:
        local, = call("assistant.rooms", **support)["rooms"]
        other, = call("assistant.rooms", **vip)["rooms"]
        assert local["id"] == local_id and local["jid"] == other["jid"] == FIRST
        assert local["name"] == "本地旧群" and other["name"] == TITLE
        assert call("assistant.room", **support, id=local_id)["draft"] == "请人工确认"
        assert call("workspace.snapshot")["customerCount"] == 0


if __name__ == "__main__":
    with sync_playwright() as pw, TemporaryDirectory() as home, Server() as server:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1280, "height": 800}), home, server)
        browser.close()
    print("Group seat UI: local linking, account isolation, drafts, explicit text and file replies, receipts and manual review passed")
