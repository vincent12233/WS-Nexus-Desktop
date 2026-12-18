"""Offline inbox and WebView IPC. Only the native WhatsApp surface and phone are simulated."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, group_customer, workspace
from desktop import connect, shots
from device import CONTACT, SELF
from device_archive import click
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from seat_online import wait


# The page's normal calls, including web.peer, go to the real encrypted Bridge.
# Neither the fake Windows control nor the Node fixture connects to WhatsApp.
HOST = """phone => {
  const local = window.dispatch
  let pane, placed = false
  window.webCalls = []
  window.webActivity = 0
  addEventListener('nexus-web-activity', () => window.webActivity++)
  window.webStatus = (view,state) =>
    dispatchEvent(new CustomEvent('nexus-wa-status',{detail:{view,state}}))
  window.dispatch = async request => {
    if (typeof request === 'string') {
      webCalls.push({action:request})
      if (request === 'nexus-web-hide') placed = false
      return {}
    }
    const {id,action,args} = request
    if (!action.startsWith('web.')) return local(request)
    webCalls.push({action,args})
    if (action === 'web.peer') return local(request)
    if (!['web.open','web.place','web.close','web.number','web.forget'].includes(action))
      throw Error('Unexpected web command ' + action)
    if (!request.session || 'url' in args || 'script' in args)
      throw Error('Invalid web control request')
    if (action === 'web.close') {
      if (args.view === pane?.view) pane = null
      return {id,result:{ok:true}}
    }
    if (action === 'web.open') {
      // On the first resize WinUI can still be measuring the host panel.
      if (!window.retryView) {
        window.retryView = args.view
        webCalls.at(-1).action = 'deferred-open'
        return {id,result:{reopen:true,placed:false}}
      }
      pane = args
      setTimeout(() => webStatus(args.view,'ready'),0)
    }
    if (action === 'web.forget') {
      if (!args.confirm) throw Error('Missing logout confirmation')
      pane = null
      return {id,result:{ok:true}}
    }
    if (!pane || args.view !== pane.view || args.account !== pane.account || args.generation !== pane.generation)
      return {id,error:'Stale account or view'}
    if (action === 'web.number') return {id,result:{phone:placed ? phone : ''}}
    placed = !!args.rect
    return {id,result:{ok:true,placed}}
  }
}"""


def unlock(page):
    page.locator("input[name=password]").fill(PASSWORD)
    click("解锁并进入", page)
    page.locator("[data-tab=chat]").click()
    expect(page.locator(".chat-private")).to_be_visible()


def check(context, home, runtime):
    with workspace(home, create=True) as call:
        for code in ("A", "B"):
            bind(call, code, "assistant")
        bind(call, "SUP", "support")
    expect.set_options(timeout=15000)
    # A Bridge alone is not a web host. Never offer an iframe fallback.
    page, process, errors = connect(context, home)
    try:
        unlock(page)
        expect(page.get_by_role("button", name="WhatsApp 网页版", exact=True)).to_have_count(0)
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)

    context.add_init_script("Object.defineProperty(window,'nexusWhatsAppWeb',{value:true})")
    device = HistoryDevice(runtime).profile(SELF)
    page, process, errors = connect(context, home, secure=True)
    page.set_default_timeout(15000)
    account = page.get_by_label("网页版助理账号", exact=True)
    accounts = page.locator(".wa-accounts")
    phone = page.get_by_label("客户国际号码", exact=True)
    pane = page.locator(".wa-viewport")
    customer = page.locator(".wa-customer")

    def selected(code):
        expect(accounts).to_be_visible()
        expect(account).to_be_hidden()
        for name in ("A", "B"):
            button = accounts.get_by_role("button", name="切换到助理 " + name, exact=True)
            expect(button).to_have_attribute("aria-pressed", "true" if name == code else "false")

    def opened(count, code):
        page.wait_for_function("n => webCalls.filter(c => c.action==='web.open').length >= n", arg=count)
        expect(pane).to_have_attribute("data-state", "ready")
        views = page.evaluate("webCalls.filter(c => c.action==='web.open').map(c => c.args)")
        assert len(views) == count and views[-1]["account"] == code and views[-1]["generation"] == 1
        assert views[-1]["view"] and len({row["view"] for row in views}) == count
        return views[-1]["view"]

    def closed(view):
        page.wait_for_function("v => webCalls.some(c => c.action==='web.close' && c.args.view===v)", arg=view)

    def layout(view, since=0):
        page.wait_for_function("""([v,n]) => webCalls.slice(n).some(c => c.args?.view===v &&
            c.args.rect?.viewportWidth===innerWidth && c.args.rect?.viewportHeight===innerHeight)""", arg=[view, since])
        rect = page.evaluate("v => webCalls.filter(c => c.args?.view===v && c.args.rect).at(-1).args.rect", view)
        assert 0 <= rect["x"] and rect["x"] + rect["width"] <= rect["viewportWidth"] + 1
        assert 35 <= rect["y"] and rect["y"] + rect["height"] <= rect["viewportHeight"] + 1
        assert rect["width"] >= 120 and rect["height"] >= 100
        tools = page.locator(".wa-tools").bounding_box()
        assert tools and 48 <= tools["width"] <= 96
        assert rect["x"] + rect["width"] <= tools["x"] + 1

    try:
        page.evaluate(HOST, CONTACT)
        unlock(page)
        chat = page.locator(".chat-private")
        if shots:
            page.screenshot(path=shots / "web-inbox.png")
        click("WhatsApp 网页版", page)
        selected("A")
        if shots:
            page.screenshot(path=shots / "web-start.png")
        click("切换到助理 B", accounts)
        selected("B")
        page.locator("[data-tab=home]").click()
        expect(pane).to_have_count(0)
        page.locator("[data-tab=chat]").click()
        selected("B")
        page.set_viewport_size({"width": 1024, "height": 640})
        expect(accounts).to_be_hidden()
        expect(account).to_be_visible()
        expect(account).to_have_value("B")
        assert account.locator("option").evaluate_all("rows => rows.map(o => o.value)") == ["A", "B"]
        account.select_option("A")
        expect(account).to_have_value("A")
        assert not page.evaluate("window.retryView || webCalls.some(c => c.action==='web.open')")
        if shots:
            page.screenshot(path=shots / "web-small.png")
        click("打开网页版", page)
        first = opened(1, "A")
        assert page.evaluate("window.retryView") == first
        layout(first)
        before = page.evaluate("webCalls.length")
        click("AI 自动化", page.locator(".wa-tools"))
        panel = page.get_by_role("dialog", name="AI 自动化 · 助理 A", exact=True)
        expect(panel.get_by_role("button", name="助理授权")).to_be_visible()
        expect(panel.get_by_label("来信助理")).to_have_count(0)
        expect(panel.get_by_role("button", name="设置来信助手")).to_be_disabled()
        page.wait_for_function("n => webCalls.slice(n).some(c => c.action==='nexus-web-hide')", arg=before)
        before = page.evaluate("webCalls.length")
        click("关闭", panel)
        expect(panel).to_be_hidden()
        layout(first, before)
        before = page.evaluate("webCalls.length")
        click("核对客户", page)
        page.wait_for_function("n => webCalls.slice(n).some(c => c.action==='nexus-web-hide')", arg=before)
        expect(customer.get_by_text("窄窗口下请手动输入号码", exact=False)).to_be_visible()
        expect(customer.get_by_role("button", name="读取网页号码", exact=True)).to_be_hidden()
        phone.fill(CONTACT)
        expect(customer.get_by_role("button", name="查询客户", exact=True)).to_be_enabled()
        if shots:
            page.screenshot(path=shots / "web-small-customer.png")
        before = page.evaluate("webCalls.length")
        click("关闭客户核对", customer)
        expect(customer).to_be_hidden()
        layout(first, before)
        expect(pane).to_have_attribute("data-state", "ready")
        page.set_viewport_size({"width": 1200, "height": 760})
        layout(first)
        before = page.evaluate("webCalls.length")
        # Opening the website cannot imply permission to read private messages.
        assert not device.commands("sync-settings")
        click("开启采集", page)
        dialog = page.get_by_role("dialog", name="接收私聊 · A", exact=True)
        expect(dialog).to_be_visible()
        page.wait_for_function("n => webCalls.slice(n).some(c => c.action==='nexus-web-hide')", arg=before)
        click("检查助理授权", dialog)
        grant = page.get_by_role("dialog", name="助理授权与偏好", exact=True)
        expect(grant.get_by_label("授权账号")).to_have_value("A")
        expect(grant.get_by_label("授权账号").locator("option")).to_have_count(1)
        grant.get_by_label("允许导入一对一聊天记录").check()
        click("保存设置", grant)
        assert not device.commands("sync-settings")
        dialog.get_by_label("本人登录号码").fill(SELF)
        dialog.get_by_label("我允许检查此会话的登录身份").check()
        click("核对身份", dialog)
        expect(dialog.get_by_label("匹配后自动补空")).to_be_checked()
        dialog.get_by_label("我确认这是助理 A 的账号").check()
        click("开始接收", dialog)
        expect(page.locator("dialog[open]")).to_have_count(0)
        initial, = until(lambda: device.commands("sync-settings") or page.wait_for_timeout(50))
        assert initial["discover"]
        device.emit("archive-ready")
        expect(page.get_by_role("button", name="采集状态", exact=True)).to_be_visible()
        before = page.evaluate("webCalls.length")
        page.set_viewport_size({"width": 1600, "height": 900})
        selected("A")
        layout(first, before)
        before = page.evaluate("webCalls.length")
        click("核对客户", page)
        layout(first, before)
        assert not page.evaluate("webCalls.some(c => c.action==='web.number')")
        click("读取网页号码", page)
        expect(phone).to_have_value(CONTACT)
        assert not page.evaluate("webCalls.some(c => c.action==='web.peer')")
        click("查询客户", page)
        expect(customer.get_by_text("待关联", exact=True)).to_be_visible()
        if shots:
            page.screenshot(path=shots / "web-waiting.png")

        # Another linked device sends a question. Only A has granted capture.
        now = int(time())
        device.private("Which city?", at=now-30, key="FROM_WEB", outgoing=True)
        click("切换到助理 B", accounts)
        second = opened(2, "B")
        closed(first)
        page.evaluate("view => webStatus(view,'failed')", first)
        page.evaluate("view => webStatus(view,'activity')", first)
        assert page.evaluate("webActivity") == 0
        page.evaluate("view => webStatus(view,'activity')", second)
        assert page.evaluate("webActivity") == 1
        selected("B")
        expect(pane).to_have_attribute("data-state", "ready")
        assert not phone.count() or not phone.input_value()
        layout(second)
        page.evaluate("view => webStatus(view,'failed')", second)
        expect(pane).to_have_attribute("data-state", "failed")
        closed(second)
        device.private("Delhi", at=now-20, key="INCOMING")
        with workspace(home) as peer:
            grants = {r["account"]: r["archive"] for r in peer("assistant.settings")}
            assert grants["A"] and not grants["B"]
            wait(lambda: peer("assistant.pending", account="A", phone=CONTACT), lambda p: p["total"] == 2)
            assert peer("assistant.pending", account="B")["total"] == 0
            assert peer("workspace.snapshot")["customerCount"] == 0
            page.set_viewport_size({"width": 1024, "height": 640})
            expect(account).to_have_value("B")
            account.select_option("A")
            active = opened(3, "A")
            page.set_viewport_size({"width": 1600, "height": 900})
            selected("A")
            layout(active)
            click("核对客户", page)
            phone.fill(CONTACT)
            click("查询客户", page)
            expect(customer.get_by_text("待关联", exact=True)).to_be_visible()
            # This later customer-center intake is independent of the inbox.
            owner = group_customer(peer, "同号主档", CONTACT)
            fact, = peer("assistant.facts", done=True)["rows"]
            assert fact["customerId"] == owner["id"] and fact["account"] == "A"
            assert fact["result"] == "accept" and fact["city"] == "Delhi"
            assert not peer("workspace.snapshot")["waitingCount"]
            assert peer("workspace.snapshot")["customerCount"] == 1
            history = peer("workspace.thread", threadId=fact["threadId"])
            assert [m["text"] for m in history["messages"]] == ["Which city?", "Delhi"]

        # A matching customer is picked up without querying again or reloading the site.
        expect(customer.get_by_text("同号主档", exact=True)).to_be_visible()
        expect(customer.get_by_text("Delhi", exact=True)).to_be_visible()
        if shots:
            page.screenshot(path=shots / "web-matched.png")
        click("网页版设置", page)
        click("清除网页登录", page)
        click("取消", page)
        assert not page.evaluate("webCalls.some(c => c.action==='web.forget')")
        click("网页版设置", page)
        click("清除网页登录", page)
        click("确认清除", page)
        closed(active)
        expect(pane).to_have_attribute("data-state", "idle")
        assert page.evaluate("webCalls.filter(c => c.action==='web.forget').map(c => c.args.account)") == ["A"]
        click("打开网页版", page)
        reopened = opened(4, "A")
        click("返回会话", page)
        closed(reopened)
        chat.locator(".person").filter(has_text="同号主档").click()
        device.private("仍在接收")
        expect(chat.locator(".messages")).to_contain_text("仍在接收")
        assert device.commands("sync-settings") == [initial] and not device.commands("send")
        click("WhatsApp 网页版", page)
        click("打开网页版", page)
        locked = opened(5, "A")
        page.keyboard.press("Control+l")
        closed(locked)
        expect(page.locator("input[name=password]")).to_be_visible()
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home, runtime)
        browser.close()
    print("Web host capability, account switching, concurrent capture, CRM association and automatic fill passed.")
