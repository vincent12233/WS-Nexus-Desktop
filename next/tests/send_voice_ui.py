"""Encrypted desktop UI, Chromium's synthetic microphone and a loopback-only WAHA double."""
from base64 import b64decode
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace, group_chat
from desktop import connect
from device import CONTACT, SELF, account, jid, message, server
from send_live import Replies, online


def check(context, home, mock):
    with workspace(home, create=True) as call:
        account(call)
        call("assistant.authorize", account="A", archive=True, media=True, block=True)
        group_chat(call, account="A", name="测试联系人", phone=CONTACT)

    page, proc, errors = connect(context, home, secure=True)
    page.set_default_timeout(60000)
    expect.set_options(timeout=60000)
    chat = page.locator("[data-screen=chat]")
    dialog = page.locator("dialog[open]").last

    def api(action, **args):
        data = page.evaluate("([action,args])=>dispatch({id:41945,action,args,session:window.sessionId})", [action, args])
        assert "error" not in data, data
        return data["result"]

    def click(label):
        page.get_by_role("button", name=label, exact=True).click()

    def record():
        click("插入常用语或附件")
        click("录制语音")
        expect(dialog).to_contain_text("要发语音")
        click("开始录音")
        expect(dialog.get_by_role("button", name="停止录音")).to_be_visible()
        page.wait_for_timeout(850)  # Record a short clip from Chromium's fake audio device.
        click("停止录音")
        expect(dialog.locator("audio")).to_be_visible()

    try:
        page.evaluate("""() => {
            const original = window.dispatch
            window.dispatch = async req => {
              const response = await original(req)
              if (response.result?.session) window.sessionId = response.result.session
              return response
            }
        }""")
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入")
        page.locator("[data-tab=chat]").click()
        ticket = online(api, mock)
        record()
        click("确认保存录音")
        expect(chat.locator(".message").last).to_contain_text("voice-")
        assert not mock.posts
        record()
        click("加入当前回复草稿")
        expect(chat.locator(".chat-pending-file")).to_contain_text(".wav")
        draft = chat.get_by_label("回复草稿", exact=True)
        draft.fill("sample")
        expect(chat.locator(".chat-draft-attachment")).to_contain_text("按文档发送")
        draft.press("Control+Enter")
        expect(dialog.get_by_label("待发送内容")).to_have_value("sample")
        expect(dialog.get_by_role("button", name="确认发送这一条")).to_be_disabled()
        click("保留草稿")
        assert not mock.posts
        draft.fill("")
        click("在线发送")
        expect(dialog).to_contain_text("voice-")
        expect(dialog).to_contain_text(CONTACT)
        expect(dialog).to_contain_text(SELF)
        expect(dialog.get_by_role("button", name="确认发送这一条")).to_be_disabled()
        assert not mock.posts
        dialog.get_by_role("checkbox").check()
        click("确认发送这一条")
        expect(chat.locator(".message").last).to_contain_text("服务器已接收")
        expect(chat.locator(".message").last.locator(".chat-receipt svg")).to_have_count(1)
        expect(chat.locator(".person .chat-receipt")).to_have_attribute("aria-label", "服务器已接收")
        expect(chat.locator(".person")).to_contain_text("我：")
        assert len(mock.posts) == 1
        path, body = mock.posts[0]
        assert path == "/api/sendVoice" and body["convert"] is True and body["file"]["mimetype"] == "audio/wav"
        data = b64decode(body["file"]["data"])
        assert data.startswith(b"RIFF") and data[8:12] == b"WAVE" and 44 < len(data) <= 8388608
        expect(chat.locator(".chat-pending-file")).to_have_count(0)
        original = chat.locator(".message").filter(has_text="Earlier text")
        original.get_by_label("消息操作").click()
        click("在线引用回复")
        expect(chat.locator(".chat-quote")).to_contain_text("Earlier text")
        draft.fill("My reply")
        draft.press("Enter")
        expect(dialog.get_by_label("引用原消息")).to_contain_text("Earlier text")
        expect(dialog.get_by_label("待发送内容")).to_have_value("My reply")
        assert len(mock.posts) == 1
        dialog.get_by_role("checkbox").check()
        click("确认发送这一条")
        expect(chat.locator(".message").last).to_contain_text("My reply")
        expect(chat.locator(".chat-quote")).to_have_count(0)
        assert len(mock.posts) == 2
        path, body = mock.posts[-1]
        assert path == "/api/sendText" and body["text"] == "My reply"
        assert body["reply_to"] == mock.messages[jid(CONTACT)][0]["id"]
        api("device.stop", ticket=ticket)
        assert not errors, errors
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


if __name__ == "__main__":
    with sync_playwright() as pw, TemporaryDirectory() as home, server() as mock:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"),
                                     args=["--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream"])
        mock.RequestHandlerClass = Replies
        mock.posts, mock.code, mock.delay = [], 200, False
        mock.messages[jid(CONTACT)] = [message(CONTACT, "quoted", "Earlier text")]
        check(browser.new_context(offline=True, permissions=["microphone"], viewport={"width": 1366, "height": 824}),
              home, mock)
        browser.close()
    print("PASS synthetic microphone, WAV preview, offline record and one confirmed voice reply over loopback")
