"""Lock an encrypted desktop workspace while an authorized loopback receipt is in flight."""
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, html, shots
from device import CHATS, CONTACT, SELF, account, jid, server
from device_ui import wait_blocked


def check(context, home, mock):
    with workspace(home, create=True) as call:
        account(call)
        call("customers.save", name="合成客户", phone=CONTACT)
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    dialog = page.locator("dialog[open]")
    entry = page.locator(".shell.entry")
    password = entry.locator("input[name=password]")
    connection = page.locator(".device-list")

    def click(name, scope=page):
        scope.get_by_role("button", name=name, exact=True).click()

    def layout(area, name):
        for width in (390, 1280):
            page.set_viewport_size(dict(width=width, height=800))
            assert area.evaluate("a => a.scrollWidth <= a.clientWidth")
            if name == "options":
                expect(area.locator(".desk-lock")).to_be_in_viewport(ratio=1)
            if shots:
                page.screenshot(path=shots / f"lock-{name}-{width}.png")

    def unlock(secret=PASSWORD):
        password.fill(secret)
        click("解锁并进入")
        if secret == PASSWORD:
            expect(page.locator(".workspace-name")).to_be_visible()

    def private():
        expect(page.locator("dialog,.profile,.screen,.device-list,.workspace-name")).to_have_count(0)
        content = page.locator("#app").inner_html()
        for value in (CONTACT, SELF, "测试-A", "合成客户", "合成来信", "WAHA", PASSWORD, "私有名称"):
            assert value not in content, value

    def locked():
        expect(entry.get_by_role("status")).to_contain_text("后台接收")
        expect(password).to_have_value("")
        expect(entry.locator("input")).to_have_count(1)
        for name in ("打开示例工作区", "从备份创建", "创建并进入"):
            expect(entry.get_by_role("button", name=name)).to_have_count(0)
        private()

    def prepare():
        click("接收私聊", page.locator("[data-screen=accounts] tbody tr").filter(has_text="测试-A"))
        dialog.get_by_label("本机端口").fill(str(mock.port))
        dialog.get_by_label("访问密钥").fill("test")
        dialog.get_by_label("我允许检查此会话的登录身份").check()
        click("核对身份")
        dialog.get_by_label("测试联系人号码").fill(CONTACT)
        dialog.get_by_label("保持在线连接").check()
        expect(dialog).to_contain_text("锁定后继续接收")
        dialog.get_by_label("允许逐条发送").check()
        expect(dialog).to_contain_text("锁定会取消发送授权")
        dialog.get_by_label("我确认这是助理 A 的账号").check()

    try:
        unlock()
        click("工作区设置")
        dialog.get_by_label("工作区名称").fill("私有名称")
        dialog.get_by_label("无操作后自动锁定").select_option("5")
        click("保存设置")
        click("更多模块")
        page.locator("[data-launch=accounts]").click()
        prepare()
        mock.pause_on = CHATS + "/" + jid(CONTACT) + "/messages"
        click("开始接收")
        wait_blocked(page, mock)
        expect(connection).to_contain_text("逐条确认发送")
        click("工作区设置")
        layout(dialog, "options")
        # Delay the first lock until we have checked the entire workbench is gone.
        page.evaluate("""() => {
            const relay = window.chrome.webview.postMessage
            window.trace = []
            window.chrome.webview.postMessage = request => {
                trace.push([request.action, request.action==='session.lock' ? request.args : null])
                if(request.action==='session.lock' && !window.resume) window.resume=()=>relay(request)
                else relay(request)
            }
        }""")
        click("锁定工作区")
        expect(entry).to_contain_text("正在锁定")
        private()
        page.evaluate("window.resume()")
        locked()
        mock.release.set()
        layout(entry, "background")
        # A fresh client obtains the anonymous state from session.status alone.
        page.set_content(html)
        locked()
        unlock("wrong-password")
        expect(entry.get_by_role("alert")).to_contain_text("无法解锁")
        locked()
        unlock()
        expect(page.locator(".workspace-name")).to_have_text("私有名称")
        click("查看在线连接")
        expect(connection).to_contain_text("新增 2 条")
        expect(connection).to_contain_text("仅接收")
        # Keyboard and idle locks must work even with sensitive dialogs open.
        click("工作区设置")
        expect(dialog).to_be_visible()
        page.keyboard.press("Control+l")
        locked()
        unlock()
        click("工作区设置")
        page.evaluate("""() => {
            const now = Date.now.bind(Date)
            Date.now = () => now()+301000
            window.dispatchEvent(new Event('focus'))
        }""")
        locked()
        unlock()
        click("查看在线连接")
        expect(connection).to_contain_text(CONTACT)
        click("工作区设置")
        click("断开并锁定")
        expect(entry.get_by_role("button", name="打开示例工作区")).to_be_visible()
        private()
        unlock()
        click("更多模块")
        page.locator("[data-launch=accounts]").click()
        expect(page.locator("[data-screen=accounts] tbody")).to_contain_text("测试-A")
        expect(connection).to_have_count(0)
        expect(page.get_by_role("button", name="查看在线连接")).to_have_count(0)
        # A second window can revoke the last connection while the first stays locked.
        prepare()
        click("开始接收")
        expect(connection).to_contain_text("逐条确认发送")
        page.keyboard.press("Control+l")
        locked()
        with workspace(home) as second:
            second("assistant.authorize",account="A",archive=False)
        expect(entry.get_by_role("status")).to_contain_text("后台接收已停止",timeout=35000)
        expect(entry.get_by_role("button", name="打开示例工作区")).to_be_visible()
        private()
        unlock()
        # Opening maintenance always disconnects, even if normal locking preserves reception.
        page.keyboard.press("Control+b")
        click("清空客户业务资料（保留独立手机号登记）")
        click("进入维护")
        expect(page.locator(".mt-reset")).to_contain_text("后台任务已暂停")
        click("取消并返回入口")
        expect(password).to_have_value("")
        trace = page.evaluate("window.trace")
        locks = [args for action, args in trace if action == "session.lock"]
        assert locks == [{}, {}, {}, {"disconnect": True}, {}, {"disconnect": True}], locks
        assert not any(action in ("device.stop", "groupSync.stop") for action, _ in trace)
        assert not errors, errors
    except Exception:
        if shots:
            page.screenshot(path=shots / "lock-failed.png")
        print(errors, page.locator("body").inner_text()[-720:])
        raise
    finally:
        mock.release.set()
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as home, server() as mock, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"))
        context = browser.new_context(offline=True, viewport=dict(width=1280, height=800))
        check(context, home, mock)
        context.close()
        browser.close()
        print("Desktop lock, hidden data, refused password, background receipt, idle lock and disconnect passed.")
