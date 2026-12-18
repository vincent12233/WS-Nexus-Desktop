"""Drive the desktop WAHA dialog against a GET-only loopback fixture and a temporary encrypted store."""
import shutil
import tempfile
from time import monotonic

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace
from desktop import connect, shots
from device import CHATS, CONTACT, OTHER, QR, SELF, SESSION, account, grant, jid, message, probe, rejected, server


def wait_blocked(page, mock):
    # Keep servicing the Playwright bridge while the server holds one response.
    deadline = monotonic() + 8
    while not mock.blocked.is_set() and monotonic() < deadline:
        page.wait_for_timeout(25)
    assert mock.blocked.is_set(), mock.requests


def check(context, home, mock):
    with workspace(home, create=True) as call:
        account(call)
        account(call, "B")
        call("assistant.authorize", account="B", archive=False)
        call("customers.save", name="合成客户", phone=CONTACT)
        call("registry.save", row=dict(phone=OTHER, device="仅登记", slot="1", role="助理", channel="", note=""))

    page, process, errors = connect(context, home)
    page.set_default_timeout(15000)
    dialog = page.get_by_role("dialog", name="接收私聊 · A", exact=True)
    consent = dialog.get_by_label("我允许检查此会话的登录身份")
    permission = dialog.get_by_label("我确认这是助理 A 的账号，同意读取全部可用的一对一文字")
    secret = dialog.get_by_label("访问密钥")
    coverage = page.locator(".as-coverage")
    accounts = page.locator("[data-screen=accounts] tbody tr")

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    def snap(name):
        if shots:
            page.mouse.move(0, 0)
            page.screenshot(path=shots / ("device-" + name + ".png"))

    def inspect(first=False):
        if first:
            click("接收私聊", accounts.filter(has_text="测试-A"))
            dialog.get_by_label("本机端口").fill(str(mock.port))
            dialog.get_by_label("会话名称").fill("default")
        else:
            click("重新核对")
            expect(dialog.get_by_label("本机端口")).to_have_value(str(mock.port))
            expect(dialog.get_by_label("会话名称")).to_have_value("default")
        expect(secret).to_have_value("")
        expect(secret).to_have_attribute("type", "password")
        expect(consent).not_to_be_checked()
        secret.fill("test")
        expect(dialog.get_by_role("button", name="核对身份", exact=True)).to_be_disabled()
        consent.check()
        click("核对身份")
        if mock.status == "WORKING":
            expect(dialog).to_contain_text(SELF)
            expect(dialog.get_by_label("接收范围")).to_have_value("single")
            dialog.get_by_label("接收范围").select_option("all")
            expect(permission).not_to_be_checked()
            expect(dialog.get_by_role("button", name="开始接收", exact=True)).to_be_disabled()
            permission.check()

    def pause(path):
        mock.blocked.clear()
        mock.release.clear()
        mock.pause_on = path
        click("开始接收")
        wait_blocked(page, mock)

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        click("接收私聊", accounts.filter(has_text="测试-B"))
        click("检查助理授权", page.get_by_role("dialog", name="接收私聊 · B"))
        settings = page.get_by_role("dialog", name="助理授权与偏好")
        expect(settings.get_by_label("授权账号")).to_have_value("B")
        expect(settings.get_by_label("允许导入一对一聊天记录")).not_to_be_checked()
        page.keyboard.press("Escape")
        assert not mock.requests
        page.locator("[data-tab=accounts]").click()
        mock.status = "SCAN_QR_CODE"
        inspect(first=True)
        expect(dialog.get_by_role("alert")).to_contain_text("需要扫码")
        mock.status = "WORKING"
        inspect()
        assert mock.requests and all(path == SESSION for path in mock.requests)
        snap("identity")
        pause(CHATS)
        click("停止接收")
        mock.release.set()
        expect(dialog).to_contain_text("已停止")
        assert not any("/messages" in path for path in mock.requests)

        for index in range(2):
            inspect()
            before = len(mock.requests)
            click("开始接收")
            expect(dialog).to_contain_text("本轮接收完成")
            totals = ["0", "0", "3"] if index else ["2", "1", "0"]
            expect(dialog.locator(".mt-compare strong")).to_have_text(totals + ["2", "0"])
            assert any("/messages" in path for path in mock.requests[before:])
            snap("repeat" if index else "completed")
        click("查看归档")
        expect(coverage.get_by_label("归档助理")).to_have_value("A")
        expect(coverage.locator(".as-counts strong")).to_have_text(["2", "3", "1", "0"])
        rows = coverage.locator("tbody tr")
        expect(rows.filter(has_text=OTHER)).to_contain_text("未关联")
        snap("coverage")
        click("原文", rows.filter(has_text=CONTACT))
        originals = page.locator(".as-originals .as-evidence")
        expect(originals).to_contain_text(["合成回复", "合成来信"])
        expect(originals.first).to_contain_text("助理回复")
        expect(originals.last).to_contain_text("客户来信")
        page.keyboard.press("Escape")

        # Revoke the binding from a second connection after this scan requested an unseen message.
        page.locator("[data-tab=accounts]").click()
        inspect(first=True)
        mock.messages[jid(CONTACT)].insert(0, message(CONTACT, "M4", "撤权期间不应写入", stamp=1730000010))
        with workspace(home) as other:
            pause(CHATS + "/" + jid(CONTACT) + "/messages")
            other("maintenance.account", operation="revoke", code="A", role="assistant", confirm=True,
                  revision=grant(other)["revision"])
            mock.release.set()
            expect(dialog.get_by_role("alert")).to_contain_text("账号或接收授权已变化")
            expect(dialog).not_to_contain_text("本轮接收完成")
        assert not errors, errors
    finally:
        mock.release.set()
        page.close()
        process.stdin.close()
        process.wait(timeout=10)

    with workspace(home) as call:
        assert call("assistant.pending", account="A", all=True)["total"] == 3
        snap_data = call("workspace.snapshot")
        assert (snap_data["customerCount"], snap_data["total"], snap_data["unreadCount"]) == (1, 1, 0)
        assert call("registry.list")["total"] == 1


def check_pairing(context, home, mock):
    """Only render the fixture's solid-color image. Never capture the pairing screen."""
    with workspace(home, create=True) as call:
        account(call)
    mock.status = "SCAN_QR_CODE"
    page, process, errors = connect(context, home)
    page.set_default_timeout(15000)
    dialog = page.get_by_role("dialog", name="接收私聊 · A", exact=True)
    image = page.get_by_alt_text("本机会话配对码", exact=True)
    confirm = dialog.get_by_label("我确认这是自己的本机测试会话")
    qr_path = QR + "?format=base64"

    def button(name, scope=dialog):
        return scope.get_by_role("button", name=name, exact=True)

    def request_image(hold=False):
        before = mock.requests.count(qr_path)
        if not dialog.is_visible():
            button("接收私聊", page.locator("[data-screen=accounts]")).click()
        dialog.get_by_label("本机端口").fill(str(mock.port))
        dialog.get_by_label("会话名称").fill("default")
        expect(dialog.get_by_label("访问密钥")).to_have_value("")
        dialog.get_by_label("访问密钥").fill("test")
        dialog.get_by_label("我允许检查此会话的登录身份").check()
        button("核对身份").click()
        expect(dialog.get_by_role("alert")).to_contain_text("需要扫码")
        expect(confirm).not_to_be_checked()
        expect(button("显示配对码")).to_be_disabled()
        confirm.check()
        expect(button("显示配对码")).to_be_enabled()
        expect(image).to_have_count(0)
        assert mock.requests.count(qr_path) == before
        if hold:
            mock.pause_on = QR
        button("显示配对码").click()
        if hold:
            wait_blocked(page, mock)
        else:
            expect(image).to_be_visible()
            assert image.evaluate("""async img => {
                await img.decode()
                return img.naturalWidth === 160 && img.naturalHeight === 160
            }""")
        assert mock.requests.count(qr_path) == before + 1

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        button("解锁并进入", page).click()
        button("更多模块", page).click()
        page.locator("[data-launch=accounts]").click()
        request_image(hold=True)
        page.keyboard.press("Escape")
        expect(dialog).to_have_count(0)
        mock.release.set()
        request_image()
        button("取消配对显示").click()
        expect(image).to_have_count(0)
        expect(dialog.get_by_label("我允许检查此会话的登录身份")).not_to_be_checked()
        request_image()
        button("取消配对显示").click(trial=True)
        page.evaluate("window.dispatchEvent(new Event('blur'))")
        expect(dialog.get_by_role("alert")).to_contain_text("配对码已隐藏")
        expect(image).to_have_count(0)
        expect(button("我已扫码，核对身份")).to_have_count(0)
        page.evaluate("window.dispatchEvent(new Event('focus'))")
        expect(image).to_have_count(0)
        button("重新核对").click()
        request_image()
        mock.status = "WORKING"
        before = len(mock.requests)
        button("我已扫码，核对身份").click()
        expect(image).to_have_count(0)
        expect(dialog).to_contain_text(SELF)
        assert SESSION in mock.requests[before:]
        permission = dialog.get_by_label("我确认这是助理 A 的账号，同意读取指定号码的私聊文字")
        expect(permission).not_to_be_checked()
        expect(button("开始接收")).to_be_disabled()
        permission.check()
        expect(button("开始接收")).to_be_disabled()
        dialog.get_by_label("测试联系人号码").fill(CONTACT)
        expect(permission).not_to_be_checked()
        permission.check()
        expect(button("开始接收")).to_be_enabled()
        frequency = dialog.get_by_label("接收频率")
        expect(frequency).to_have_value("0")
        frequency.select_option("5")
        expect(permission).not_to_be_checked()
        expect(button("开始接收")).to_be_disabled()
        expect(dialog).to_contain_text("关闭窗口后停止定时接收")
        assert all(path in (SESSION, qr_path) for path in mock.requests)
        permission.check()
        button("开始接收").click()
        expect(dialog.get_by_role("status")).to_contain_text("分钟后再次检查")
        expect(dialog).to_contain_text("已完成 1 轮，共新增 2 条")
        expect(dialog.locator(".mt-compare strong")).to_have_text(["0", "2", "0", "0", "0"])
        expect(button("查看归档")).to_have_count(0)
        messages = CHATS + "/" + jid(CONTACT) + "/messages"
        assert mock.pages == [(messages, 0), (messages, 2)]
        with workspace(home) as second:
            auth = grant(second)
            before = list(mock.requests)
            rejected(lambda: probe(second, mock, auth), "独占")
            assert mock.requests == before
            button("停止接收").click()
            expect(dialog).to_contain_text("已停止")
            expect(button("查看归档")).to_be_enabled()
            ticket, state = probe(second, mock, auth)
            assert state["phase"] == "ready"
            second("device.stop", ticket=ticket)
            rows = second("assistant.pending", account="A", all=True)["rows"]
            assert len(rows) == 2 and all(r["phone"] == CONTACT for r in rows)
        # Background reception outlives the dialog. Choosing it never enables sending.
        button("重新核对").click()
        secret = dialog.get_by_label("访问密钥")
        expect(secret).to_have_value("")
        consent = dialog.get_by_label("我允许检查此会话的登录身份")
        expect(consent).not_to_be_checked()
        secret.fill("test")
        consent.check()
        button("核对身份").click()
        button("退出登录").click()
        expect(button("确认退出登录")).to_be_visible()
        button("取消操作").click()
        dialog.get_by_label("测试联系人号码").fill(CONTACT)
        dialog.get_by_label("保持在线连接").check()
        expect(dialog.get_by_label("允许逐条发送")).not_to_be_checked()
        permission.check()
        button("开始接收").click()
        expect(dialog).to_have_count(0)
        connection = page.locator(".device-list")
        expect(connection).to_contain_text("仅接收")
        expect(connection).to_contain_text("等待下轮")
        expect(connection).to_contain_text("新增 0 条")
        button("查看会话", connection).click()
        expect(page.locator("[data-screen=chat]")).to_be_visible()
        button("查看在线连接", page).click()
        mock.messages[jid(CONTACT)].insert(0, message(CONTACT, "M6", "窗口关闭后", stamp=1730000011))
        button("立即同步", connection).click()
        expect(connection).to_contain_text("新增 1 条")
        expect(connection).to_contain_text("等待下轮")
        button("停止连接", connection).click()
        expect(connection).to_have_count(0)
        expect(button("查看在线连接", page)).to_have_count(0)
        with workspace(home) as second:
            assert second("assistant.pending", account="A", all=True)["total"] == 3
        assert not errors, errors
    finally:
        mock.release.set()
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


def check_chat_login(context, home, mock):
    # A new workspace with no customer records must still receive online conversations.
    with workspace(home, create=True) as call:
        account(call)
        assert not call("workspace.snapshot")["contacts"]
    page, process, errors = connect(context, home)
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入").click()
        page.locator("[data-tab=chat]").click()
        chat = page.locator(".chat-private")
        expect(chat.get_by_label("搜索会话")).to_be_visible()
        chat.get_by_label("搜索会话").fill("先前筛选")
        chat.get_by_role("button", name="登录 WhatsApp 并同步私聊").click()
        dialog = page.get_by_role("dialog", name="接收私聊 · A")
        dialog.get_by_label("本机端口").fill(str(mock.port))
        dialog.get_by_label("会话名称").fill("default")
        dialog.get_by_label("访问密钥").fill("test")
        dialog.get_by_label("我允许检查此会话的登录身份").check()
        dialog.get_by_role("button", name="核对身份").click()
        expect(dialog.get_by_label("接收范围")).to_have_value("all")
        expect(dialog.get_by_label("保持在线连接")).to_be_checked()
        start = dialog.get_by_role("button", name="开始接收")
        expect(start).to_be_disabled()
        assert not mock.pages
        dialog.get_by_label("我确认这是助理 A 的账号").check()
        start.click()
        expect(dialog).to_have_count(0)
        expect(chat.get_by_label("搜索会话")).to_have_value("")
        expect(chat.locator(".person")).to_have_count(2)
        chat.locator(".person").filter(has_text="合成回复").click()
        expect(chat.locator(".messages")).to_contain_text("合成来信")
        expect(chat.locator(".messages")).to_contain_text("合成回复")
        mock.messages[jid(CONTACT)].insert(0, message(CONTACT, "M4", "上线后新消息", stamp=1730000010))
        expect(chat.locator(".messages")).to_contain_text("上线后新消息", timeout=25000)
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    expect.set_options(timeout=15000)
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        for scenario in (check_chat_login, check, check_pairing):
            with tempfile.TemporaryDirectory() as home, server() as mock:
                context = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
                scenario(context, home, mock)
                context.close()
        browser.close()
        print("WAHA desktop identity, pairing consent, cancellation, duplicate scan, archive navigation, revocation, restart, single contact, scheduled waiting and stop passed")
