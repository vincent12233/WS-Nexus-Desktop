"""Automatic conversation portraits with a synthetic phone or a loopback WAHA session."""
from base64 import b64decode
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from auto_portraits import HELPER, PHOTO, check_customer, check_pending, lookup, respond
from capture import PASSWORD, group_customer, workspace
from desktop import connect, shots
from device import CONTACT, OTHER, SELF, jid, message, server, solid_png
from device_archive import click
from device_direct import temporary_device, until
from device_history import HistoryDevice
from waha_portraits import Portraits


EXTERNAL = "+12025550168"


def configure(mock):
    mock.RequestHandlerClass = Portraits
    mock.busy, mock.lookups = False, []
    mock.avatars = {
        jid(CONTACT): PHOTO,
        jid(OTHER): b64decode(solid_png()),
        # This URL would be observable by our loopback service if followed.
        jid(EXTERNAL): f"http://127.0.0.1:{mock.port}/must-not-fetch",
    }
    mock.chats = [dict(id=peer, archived=False) for peer in mock.avatars]
    mock.messages = {jid(phone): [message(phone, "M" + phone[-2:], text)]
                     for phone, text in [(CONTACT, "原档来信"), (OTHER, "待关联来信"), (EXTERNAL, "只有外部链接")]}


def check(context, home, device=None, mock=None):
    mode = "device" if device else "waha"
    with workspace(home, create=True) as peer:
        peer("maintenance.account", operation="bind", role="assistant", code="A", binding="测试设备",
             scope="all", transport=mode)
        peer("assistant.authorize", account="A", archive=True, media=True)
        group_customer(peer, "已有客户", CONTACT)

    page, process, errors = connect(context, home, secure=True)
    page.set_default_timeout(30000)
    dialog = page.locator("dialog[open]")
    accounts = page.locator("[data-screen=accounts]")
    chat = page.locator(".chat-private")
    capture = dialog.get_by_label("自动采集会话头像", exact=True)

    def row(name):
        return chat.locator(".person").filter(has_text=name)

    def preview(label):
        expect(chat.get_by_role("button", name=label, exact=True).locator("img")).to_be_visible()
        click(label, chat)
        expect(dialog.locator(".crm-photo img")).to_have_attribute("src", PHOTO)
        click("关闭", dialog)

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        if device:
            click("设备登录", accounts)
            dialog.get_by_label("本人登录号码").fill(SELF)
            dialog.get_by_label("接收范围").select_option("all")
            dialog.get_by_label("本次允许媒体附件").check()
        else:
            click("接收私聊", accounts)
            dialog.get_by_label("本机端口").fill(str(mock.port))
            dialog.get_by_label("访问密钥").fill("test")
        expect(capture).to_have_count(0)
        dialog.get_by_label("我允许检查").check()
        click("核对身份", dialog)
        if mock:
            dialog.get_by_label("接收范围").select_option("all")
            dialog.get_by_label("保持在线连接").check()
            expect(capture).to_have_count(0)
            dialog.get_by_label("本次允许媒体附件").check()
        expect(capture).to_be_checked()
        if shots:
            page.screenshot(path=shots / f"portrait-{mode}-consent.png")
        dialog.get_by_label("我确认这是助理 A 的账号").check()
        click("开始接收", dialog)
        expect(dialog).to_have_count(0)
        page.locator("[data-tab=chat]").click()
        if device:
            until(lambda: device.commands("sync-settings"))
            device.emit("archive-ready")
            device.private("原档来信", phone=CONTACT)
            first = lookup(device, 0)
            assert first["phone"] == CONTACT
            # A slow portrait request must not block a new conversation.
            device.private("待关联来信", phone=OTHER)
            expect(row(OTHER)).to_contain_text("待关联来信")
            respond(device, first)
            second = lookup(device, 1)
            assert second["phone"] == OTHER
            respond(device, second)

        for name in ("已有客户", OTHER):
            image = row(name).locator("img.avatar")
            expect(image).to_be_visible()
            assert image.evaluate("async img => { await img.decode(); return img.naturalWidth }") == 80
        if mock:
            expect(row(EXTERNAL).locator(".initials")).to_be_visible()
        row("已有客户").click()
        expect(chat.locator(".messages")).to_contain_text("原档来信")
        preview("查看会话头像")
        preview("查看客户头像")
        row(OTHER).click()
        expect(chat.locator(".messages")).to_contain_text("待关联来信")
        preview("查看待关联会话头像")
        if shots:
            page.screenshot(path=shots / f"portrait-{mode}-waiting.png")

        with workspace(home) as peer:
            assert peer("workspace.snapshot")["customerCount"] == 1
            check_customer(peer, CONTACT, "已有客户", PHOTO)
            proof = check_pending(peer, OTHER)
            owner = group_customer(peer, "后续同号客户", OTHER)
            assert peer("workspace.snapshot")["customerCount"] == 2
            assert check_customer(peer, OTHER, "后续同号客户", PHOTO)["id"] == owner["id"]
            assert not peer("workspace.waitingPortrait", **proof)["photo"]
        click("打开已关联会话", chat)
        expect(row("后续同号客户").locator("img.avatar")).to_be_visible()
        expect(chat.locator(".chat-center h2")).to_have_text("后续同号客户")
        expect(chat.locator(".messages")).to_contain_text("待关联来信")
        preview("查看客户头像")
        if shots:
            page.screenshot(path=shots / f"portrait-{mode}-matched.png")
        if mock:
            assert sorted(mock.lookups) == sorted(mock.avatars)
            assert "/must-not-fetch" not in mock.requests
        else:
            assert len([q for q in device.commands("desktop-contact") if not q.get("cancel")]) == 2
        assert not errors, errors
    except Exception:
        print(mode, errors, page.locator("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=30000)
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        context = browser.new_context(offline=True, viewport={"width": 1480, "height": 900})
        with temporary_device(HELPER) as runtime, TemporaryDirectory() as home:
            check(context, home, device=HistoryDevice(runtime).profile(SELF))
        with server() as mock, TemporaryDirectory() as home:
            configure(mock)
            check(context, home, mock=mock)
        browser.close()
    print("Automatic direct and WAHA portraits, pending chat display and later CRM association passed.")
