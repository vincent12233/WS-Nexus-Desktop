"""Visible WAHA portraits on a loopback-only peer and an offline desktop."""
import json
from shutil import which
from tempfile import TemporaryDirectory
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_chat
from chat_cards import flat_png
from desktop import connect
from device import Handler, account, server, solid_png


class Portraits(Handler):
    def do_GET(self):
        url = urlsplit(self.path)
        if url.path not in ("/api/contacts", "/api/contacts/profile-picture"):
            return super().do_GET()
        mock = self.server
        query = parse_qs(url.query)
        peer, = query["contactId"]
        assert query == {"session": ["default"], "contactId": [peer]}
        assert self.headers["X-Api-Key"] == "test"
        content_type = "application/json"
        if url.path == "/api/contacts":
            mock.lookups.append(peer)
            if mock.busy:
                self.send_response(429)
                self.end_headers()
                return
            data = json.dumps({"id": peer, **getattr(mock, "profile", {})}).encode()
        else:
            avatar = mock.avatars[peer] if hasattr(mock, "avatars") else mock.avatar
            if isinstance(avatar, bytes):
                data, content_type = avatar, "image/png"
            else:
                data = json.dumps({"profilePictureURL": avatar}).encode()
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def check(context, home, mock):
    mock.RequestHandlerClass = Portraits
    mock.chats, mock.lookups, mock.busy = [], [], False
    mock.avatar = "data:image/png;base64," + solid_png()
    with workspace(home, create=True) as call:
        account(call)
        call("assistant.authorize", account="A", archive=True, media=True)
        for i in range(30):
            card = group_chat(call, account="A", name=f"客户{i}", phone=f"+120255501{40+i}")
        local = group_chat(call, account="A", name="已有头像", phone="+12025550170")
        call("customers.save", id=local["id"], version=1, photo=flat_png())

    page, process, errors = connect(context, home)
    page.set_default_timeout(30000)
    dialog = page.locator("dialog[open]").last
    chat = page.locator("[data-screen=chat]")
    toggle = chat.get_by_label("加载设备头像")
    preview = chat.get_by_role("button", name="查看设备头像 · 客户29", exact=True)

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        click("接收私聊", page.locator("[data-screen=accounts]"))
        dialog.get_by_label("本机端口").fill(str(mock.port))
        dialog.get_by_label("访问密钥").fill("test")
        dialog.get_by_label("我允许检查").check()
        click("核对身份")
        dialog.get_by_label("接收范围").select_option("all")
        dialog.get_by_label("本次允许媒体附件").check()
        capture = dialog.get_by_label("自动采集会话头像")
        expect(capture).to_be_hidden()
        dialog.get_by_label("保持在线连接").check()
        expect(capture).to_be_checked()
        capture.uncheck()
        dialog.get_by_label("我确认这是助理").check()
        click("开始接收")
        expect(dialog).to_have_count(0)
        page.locator("nav [data-page=chat]").click()
        click("筛选会话", chat)
        select = chat.get_by_label("助理账号", exact=True)
        select.select_option("A")
        expect(toggle).to_be_visible()
        expect(toggle).not_to_be_checked()
        assert not mock.lookups
        mock.busy = True
        toggle.check()
        expect(toggle).not_to_be_checked()
        expect(page.get_by_text("已暂停加载 WAHA 头像", exact=False)).to_be_visible()
        assert mock.lookups == ["12025550169@c.us"]
        mock.busy = False
        toggle.check()
        expect(preview).to_be_visible()
        assert preview.locator("img").evaluate("img=>img.naturalWidth") == 80
        assert not set(mock.lookups) & {"12025550140@c.us", "12025550170@c.us"}
        preview.click()
        expect(dialog.locator(".crm-photo img")).to_have_attribute("src", mock.avatar)
        click("关闭")
        chat.locator(".people").evaluate("e=>e.scrollTop=e.scrollHeight")
        expect(chat.get_by_role("button", name="查看设备头像 · 客户0", exact=True)).to_be_visible()
        chat.locator(".people").evaluate("e=>e.scrollTop=0")
        expect(preview).to_be_visible()
        assert mock.lookups.count("12025550169@c.us") == 3
        mock.status = "STARTING"
        click("查看在线连接", page)
        connections = page.locator(".device-list:visible")
        click("立即同步", connections)
        expect(connections).to_contain_text("秒后重连")
        click("查看会话", connections)
        expect(select).to_have_value("A")
        expect(toggle).to_have_count(0)
        expect(preview).to_have_count(0)
        mock.status = "WORKING"
        expect(toggle).to_be_visible()
        expect(toggle).not_to_be_checked()
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)
    with workspace(home) as call:
        assert not call("workspace.portrait", account="A", customerId=card["id"],
                        threadId=card["threadId"], version=1)["photo"]


if __name__ == "__main__":
    expect.set_options(timeout=30000)
    with TemporaryDirectory() as home, server() as mock, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"))
        check(browser.new_context(offline=True), home, mock)
        browser.close()
    print("WAHA visible portrait authorization, 429 pause, preview, cache and reconnect passed.")
