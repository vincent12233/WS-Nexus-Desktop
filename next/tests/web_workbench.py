"""Offline inbox and WebView IPC. Only the native WhatsApp surface and phone are simulated."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, group_customer, workspace
from desktop import connect, shots
from device import CONTACT, OTHER, SELF
from device_archive import click
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import bind
from auto_portraits import HELPER, PHOTO, lookup, respond
from seat_online import wait


# The page's normal calls, including web.peer, go to the real encrypted Bridge.
# Neither the fake Windows control nor the Node fixture connects to WhatsApp.
HOST = """phone => {
  const local = window.dispatch
  const pages = window.webPages = new Map()
  window.placed = null
  window.webCalls = []
  window.heading = phone
  window.webOwner = (view,phone) => dispatchEvent(new CustomEvent('nexus-wa-status',{detail:{view,state:'owner',phone}}))
  window.webActivity = 0
  addEventListener('nexus-web-activity', () => window.webActivity++)
  window.webStatus = (view,state) => {
    if (state==='closed'||state==='failed') {
      pages.delete(view)
      if(placed===view)placed=null
    }
    dispatchEvent(new CustomEvent('nexus-wa-status',{detail:{view,state}}))
  }
  window.dispatch = async request => {
    if (typeof request === 'string') {
      webCalls.push({action:request})
      if (request === 'nexus-web-hide') placed = null
      return {}
    }
    const {id,action,args} = request
    if (!action.startsWith('web.')) return local(request)
    webCalls.push({action,args})
    if (action === 'web.peer'||action==='web.phrases'||action==='web.checkOwner') return local(request)
    if (action === 'web.saved') return {id,result:{saved:(window.savedProfiles||['A','B']).includes(args.account)}}
    if (!['web.open','web.place','web.close','web.number','web.forget'].includes(action))
      throw Error('Unexpected web command ' + action)
    if (!request.session || 'url' in args || 'script' in args)
      throw Error('Invalid web control request')
    if (action === 'web.close') {
      pages.delete(args.view)
      if (placed === args.view) placed = null
      return {id,result:{ok:true}}
    }
    if (action === 'web.open') {
      if (args.rect || [...pages.values()].some(p=>p.account===args.account)) throw Error('Duplicate or visible background open')
      pages.set(args.view,args)
      setTimeout(() => {webStatus(args.view,'ready');webStatus(args.view,'signed')},0)
      return {id,result:{ok:true}}
    }
    if (action === 'web.forget') {
      if (!args.confirm) throw Error('Missing logout confirmation')
      if([...pages.values()].some(p=>p.account===args.account))throw Error('Page is still in use')
      return {id,result:{ok:true}}
    }
    const pane = pages.get(args.view)
    if (!pane || args.account !== pane.account || args.generation !== pane.generation)
      return {id,error:'Stale account or view'}
    if (action === 'web.number') return {id,result:{phone:placed===args.view ? window.heading : ''}}
    // On the first resize WinUI can still be measuring the host panel.
    if (!window.retryView) {
      window.retryView = args.view
      return {id,result:{placed:false}}
    }
    placed = args.view
    return {id,result:{ok:true,placed:true}}
  }
}"""


def unlock(page):
    page.locator("input[name=password]").fill(PASSWORD)
    click("解锁并进入", page)
    if page.evaluate("!!window.nexusWhatsAppWeb"):
        expect(page.locator(".wa-accounts")).to_be_visible()
    else:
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

    def authorize(code, device, number):
        before = page.evaluate("webCalls.length")
        # Opening the website cannot imply permission to read private messages.
        assert not device.commands("sync-settings")
        click("开启采集", page)
        dialog = page.get_by_role("dialog", name=f"接收私聊 · {code}", exact=True)
        expect(dialog).to_be_visible()
        page.wait_for_function("n => webCalls.slice(n).some(c => c.action==='nexus-web-hide')", arg=before)
        if code == "A":
            click("允许保存私聊并继续", dialog)
        else:
            advanced(dialog, code, device)
        complete(dialog, code, number, device)
        initial, = until(lambda: device.commands("sync-settings") or page.wait_for_timeout(50))
        assert initial["discover"]
        device.emit("archive-ready")
        expect(page.get_by_role("button", name="采集状态", exact=True)).to_be_visible()
        return initial

    def advanced(dialog, code, device):
        click("检查助理授权", dialog)
        grant = page.get_by_role("dialog", name="助理授权与偏好", exact=True)
        expect(grant.get_by_label("授权账号")).to_have_value(code)
        expect(grant.get_by_label("授权账号").locator("option")).to_have_count(1)
        grant.get_by_label("允许导入一对一聊天记录").check()
        grant.get_by_label("允许接收私聊附件").check()
        click("保存设置", grant)
        assert not device.commands("sync-settings")

    def complete(dialog, code, number, device):
        own = dialog.get_by_label("本人登录号码")
        if code == "A":
            expect(own).to_have_value(number)
            expect(own).to_have_attribute("readonly", "")
        else:
            own.fill(number)
        if code == "B":
            dialog.locator("summary").filter(has_text="采集范围").click()
            dialog.get_by_label("本次允许媒体附件").check()
        dialog.get_by_label("我允许检查此会话的登录身份").check()
        click("核对身份", dialog)
        if code == "B":
            image = dialog.get_by_alt_text("本机会话配对码")
            expect(image).to_be_visible()
            assert not device.commands("sync-settings")
            device.emit("online")
            expect(image).to_have_count(0)
        assert not device.commands("sync-settings")
        expect(dialog.get_by_label("下次解锁自动恢复接收")).to_be_checked()
        expect(dialog.get_by_label("匹配后自动补空")).to_be_checked()
        dialog.get_by_label(f"我确认这是助理 {code} 的账号").check()
        click("开始接收", dialog)
        expect(page.locator("dialog[open]")).to_have_count(0)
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

    def live(*views):
        assert set(page.evaluate("[...webPages.keys()]")) == set(views)
        assert not page.evaluate("vs=>webCalls.some(c=>c.action==='web.close' && vs.includes(c.args.view))", list(views))

    def layout(view, since=0):
        page.wait_for_function("v => placed===v", arg=view)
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
        second = opened(2, "B")
        first = page.evaluate("[...webPages.values()].find(p=>p.account==='A').view")
        layout(first)
        live(first, second)
        selected("A")
        if shots:
            page.screenshot(path=shots / "web-start.png")
        click("切换到助理 B", accounts)
        selected("B")
        page.locator("[data-tab=home]").click()
        expect(pane).to_have_count(0)
        page.locator("[data-tab=chat]").click()
        selected("B")
        page.evaluate("view => webStatus(view,'signed-23')", first)
        expect(accounts.locator(".wa-unread")).to_have_text("23")
        page.evaluate("view => webStatus(view,'signed')", first)
        expect(accounts.locator(".wa-unread")).to_have_count(0)
        page.set_viewport_size({"width": 1024, "height": 640})
        selected("B")
        click("切换到助理 A", accounts)
        selected("A")
        if shots:
            page.screenshot(path=shots / "web-small.png")
        layout(first)
        assert page.evaluate("window.retryView") == first
        live(first, second)
        before = page.evaluate("webCalls.length")
        click("AI 助手", page.locator(".wa-tools"))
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
        click("客户资料", page.locator(".wa-tools"))
        page.wait_for_function("n => webCalls.slice(n).some(c => c.action==='nexus-web-hide')", arg=before)
        expect(customer.get_by_text("可手动输入", exact=False)).to_be_visible()
        expect(phone).to_have_value(CONTACT)
        expect(customer.get_by_text("待关联", exact=True)).to_be_visible()
        expect(customer.get_by_role("button", name="读取网页号码", exact=True)).to_be_hidden()
        phone.fill(OTHER)
        click("查询客户", customer)
        expect(customer.locator(".wa-peer")).to_contain_text(OTHER)
        click("跟随当前聊天", customer)
        expect(phone).to_have_value(CONTACT)
        expect(customer.locator(".wa-peer")).to_contain_text(CONTACT)
        expect(customer.get_by_role("button", name="查询客户", exact=True)).to_have_count(0)
        if shots:
            page.screenshot(path=shots / "web-small-customer.png")
        before = page.evaluate("webCalls.length")
        click("关闭客户核对", customer)
        expect(customer).to_be_hidden()
        layout(first, before)
        expect(pane).to_have_attribute("data-state", "ready")
        page.set_viewport_size({"width": 1200, "height": 760})
        layout(first)
        expect(page.locator(".wa-guide")).to_contain_text("未匹配号码不建档")
        click("仅聊天", page)
        expect(page.locator(".wa-guide")).to_have_count(0)
        page.evaluate("([v,n]) => webOwner(v,n)", [first, SELF])
        initial = authorize("A", device, SELF)
        # A different web login never reassigns or terminates the independent receiver.
        page.evaluate("([v,n]) => webOwner(v,n)", [first, OTHER])
        expect(page.locator(".wa-guide")).to_contain_text("号码不一致")
        expect(page.get_by_role("button", name="客户资料", exact=True)).to_be_disabled()
        expect(page.get_by_role("button", name="翻译", exact=True)).to_be_disabled()
        assert device.commands("sync-settings") == [initial]
        page.evaluate("([v,n]) => webOwner(v,n)", [first, SELF])
        expect(page.get_by_role("button", name="客户资料", exact=True)).to_be_enabled()
        for enabled in (False, True):
            click("采集状态", page)
            details = page.locator("dialog .wa-stats")
            expect(details.get_by_role("group")).to_be_hidden()
            details.locator("summary").click()
            expect(details.get_by_role("group")).to_be_visible()
            switch = page.get_by_label("下次解锁自动恢复接收")
            expect(switch).to_be_checked(checked=not enabled)
            switch.click()
            expect(page.locator("dialog[open]")).to_have_count(0)
            page.wait_for_function("v=>placed===v", arg=first)
        assert device.commands("sync-settings")==[initial]
        before = page.evaluate("webCalls.length")
        page.set_viewport_size({"width": 1600, "height": 900})
        selected("A")
        layout(first, before)
        before = page.evaluate("webCalls.length")
        click("客户资料", page.locator(".wa-tools"))
        layout(first, before)
        expect(phone).to_have_value(CONTACT)
        expect(customer.get_by_text("待关联", exact=True)).to_be_visible()
        if shots:
            page.screenshot(path=shots / "web-waiting.png")

        # Another linked device sends a question. Only A has granted capture.
        now = int(time())
        device.private("Which city?", at=now-30, key="FROM_WEB", outgoing=True)
        live(first, second)
        selected("A")
        expect(accounts.get_by_text("已登录", exact=True)).to_have_count(2)
        expect(page.get_by_role("button", name="全部打开", exact=True)).to_have_count(0)
        assert page.evaluate("placed") == first
        if shots:
            page.screenshot(path=shots / "multi-open.png")
        click("切换到助理 B", accounts)
        layout(second)
        live(first, second)
        # A native resize or restore can request fresh placement without knowing
        # which account became active while the window was hidden.
        before = page.evaluate("webCalls.length")
        page.evaluate("webStatus('','layout')")
        layout(second, before)
        live(first, second)
        page.evaluate("view => webStatus(view,'activity')", first)
        assert page.evaluate("webActivity") == 0
        page.evaluate("view => webStatus(view,'activity')", second)
        assert page.evaluate("webActivity") == 1
        selected("B")
        expect(pane).to_have_attribute("data-state", "ready")
        assert not phone.count() or not phone.input_value()
        layout(second)
        # Round trips preserve page identity. A background crash only restarts B.
        click("切换到助理 A", accounts)
        layout(first)
        live(first, second)
        # Simulate network events without allowing the fixture internet access.
        page.evaluate("window.dispatchEvent(new Event('online'))")
        page.evaluate("view => webStatus(view,'failed')", second)
        expect(accounts).to_contain_text("重连中")
        page.evaluate("window.dispatchEvent(new Event('offline'))")
        expect(accounts).to_contain_text("等待网络")
        live(first)
        click("切换到助理 B", accounts)
        expect(pane).to_have_attribute("data-state", "waiting")
        expect(pane).to_contain_text("网络恢复后将自动重连")
        click("切换到助理 A", accounts)
        layout(first)
        page.evaluate("window.dispatchEvent(new Event('online'))")
        replacement = opened(3, "B")
        live(first, replacement)
        assert page.evaluate("placed") == first
        page.evaluate("view => webStatus(view,'closed')", second)
        expect(accounts.get_by_text("已登录", exact=True)).to_have_count(2)
        click("切换到助理 B", accounts)
        layout(replacement)
        click("账号设置 B", accounts)
        click("关闭当前网页", page)
        closed(replacement)
        page.evaluate("window.dispatchEvent(new Event('online'))")
        expect(pane).to_have_attribute("data-state", "idle")
        live(first)
        device.private("Delhi", at=now-20, key="INCOMING")
        with workspace(home) as peer:
            grants = {r["account"]: r["archive"] for r in peer("assistant.settings")}
            assert grants["A"] and not grants["B"]
            wait(lambda: peer("assistant.pending", account="A", phone=CONTACT), lambda p: p["total"] == 2)
            assert peer("assistant.pending", account="B")["total"] == 0
            assert peer("workspace.snapshot")["customerCount"] == 0
            page.set_viewport_size({"width": 1024, "height": 640})
            selected("B")
            click("下一个未读账号", accounts)
            selected("A")
            active = first
            layout(active)
            live(active)
            expect(pane).to_have_attribute("data-state", "ready")
            click("切换到助理 B", accounts)
            other = opened(4, "B")
            live(active,other)
            click("切换到助理 A", accounts)
            page.set_viewport_size({"width": 1600, "height": 900})
            selected("A")
            layout(active)
            click("客户资料", page.locator(".wa-tools"))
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
        expect(customer.get_by_text("测试群", exact=True)).to_be_visible()
        expect(customer.get_by_text("Delhi", exact=True)).to_be_visible()
        if shots:
            page.screenshot(path=shots / "web-matched.png")
        click("翻译", page.locator(".wa-tools"))
        click("翻译最近采集的文字", customer)
        translation = page.get_by_role("dialog", name="翻译原文")
        expect(translation).to_contain_text("Delhi")
        click("关闭", translation)
        click("快捷回复", page.locator(".wa-tools"))
        customer.get_by_label("常用语").fill("收到，谢谢")
        click("添加常用语", customer)
        expect(customer.get_by_text("收到，谢谢", exact=True)).to_be_visible()
        expect(customer).to_contain_text(SELF)
        expect(customer).to_contain_text(CONTACT)
        page.evaluate("""() => {
            window.copied = []
            Object.defineProperty(navigator,'clipboard',{value:{writeText:async text=>copied.push(text)}})
        }""")
        # Change the visible chat between rendering the panel and clicking copy.
        customer.get_by_role("button", name="复制", exact=True).evaluate(
            "(button,peer)=>{window.heading=peer;button.click()}", OTHER)
        expect(customer.get_by_role("alert")).to_contain_text("未复制")
        expect(customer).to_contain_text(OTHER)
        assert not page.evaluate("copied.length")
        click("复制", customer)
        page.wait_for_function("copied.length===1")
        assert page.evaluate("copied") == ["收到，谢谢"] and not device.commands("send")
        page.evaluate("phone=>window.heading=phone", CONTACT)
        for n in range(5):
            customer.get_by_label("常用语", exact=True).fill(f"Quick {n}")
            click("添加常用语", customer)
            expect(customer.get_by_text(f"Quick {n}", exact=True)).to_be_visible()
        customer.get_by_label("搜索常用语").fill("quick 2")
        expect(customer.get_by_role("button", name="复制", exact=True)).to_have_count(1)
        expect(customer).to_contain_text("Quick 2")
        click("关闭快捷回复", customer)
        click("账号设置 A", accounts)
        click("清除网页登录", page)
        click("取消", page)
        assert not page.evaluate("webCalls.some(c => c.action==='web.forget')")
        click("账号设置 A", accounts)
        click("清除网页登录", page)
        click("确认清除", page)
        closed(active)
        expect(pane).to_have_attribute("data-state", "idle")
        assert page.evaluate("webCalls.filter(c => c.action==='web.forget').map(c => c.args.account)") == ["A"]
        click("打开网页版", page)
        reopened = opened(5, "A")
        live(reopened,other)
        layout(reopened)
        expect(page.get_by_role("button", name="聊天记录", exact=True)).to_be_disabled()
        click("核对号码", page)
        page.get_by_label("网页版本人号码").fill(OTHER)
        click("确认号码", page)
        expect(page.locator("dialog .mt-error")).to_contain_text("号码不一致")
        page.get_by_label("网页版本人号码").fill(SELF)
        click("确认号码", page)
        click("聊天记录", page.locator(".wa-tools"))
        expect(pane).to_have_count(0)
        expect(page.locator(".wa-switch")).to_contain_text("后台已打开 2 个网页")
        live(reopened,other)
        assert not page.evaluate("placed")
        chat.locator(".person").filter(has_text="同号主档").click()
        device.private("仍在接收")
        expect(chat.locator(".messages")).to_contain_text("仍在接收")
        assert device.commands("sync-settings") == [initial] and not device.commands("send")
        click("WhatsApp 网页版", page)
        layout(reopened)
        live(reopened,other)
        # Both direct-device receivers are separately authorized. Identical message
        # keys and a shared, unlinked number must still belong to distinct inboxes.
        second_device = HistoryDevice(runtime).profile(OTHER, qr=True)
        click("切换到助理 B", accounts)
        layout(other)
        initial_b = authorize("B", second_device, OTHER)
        click("切换到助理 A", accounts)
        layout(reopened)
        live(reopened, other)
        page.locator("[data-tab=home]").click()
        expect(pane).to_have_count(0)
        live(reopened,other)
        # Lose B's web process outside the workbench. Both independent
        # receivers should keep their grants and store their own message.
        page.evaluate("window.dispatchEvent(new Event('offline'))")
        page.evaluate("view => webStatus(view,'failed')", other)
        live(reopened)
        unlinked = "+12025550156"
        device.private("仅助理 A", phone=unlinked, key="PARALLEL", at=int(time())-1200)
        second_device.private("仅助理 B", phone=unlinked, key="PARALLEL")
        with workspace(home) as peer:
            for code in ("A", "B"):
                result = wait(lambda: peer("assistant.pending", account=code, phone=unlinked), lambda p: p["total"] >= 1)
                assert [r["body"] for r in result["rows"]] == ["仅助理 " + code]
            assert peer("workspace.snapshot")["customerCount"] == 1
        assert device.commands("sync-settings") == [initial]
        assert second_device.commands("sync-settings") == [initial_b] and not second_device.commands("send")
        live(reopened)
        assert page.evaluate("webCalls.filter(c=>c.action==='web.open').length")==5
        page.evaluate("window.dispatchEvent(new Event('online'))")
        page.wait_for_function("webPages.size===2")
        assert not page.evaluate("placed")
        page.locator("[data-tab=chat]").click()
        layout(reopened)
        other = opened(6, "B")
        live(reopened,other)
        # B alone granted portrait access. The pending portrait must stay in
        # that inbox until a matching CRM record is independently created.
        request = lookup(second_device, 0)
        assert request["phone"] == unlinked
        respond(second_device, request)
        with workspace(home) as peer:
            def portrait(account):
                return peer("web.peer", account=account, generation=1, phone=unlinked)
            wait(lambda: portrait("B"), lambda match: match.get("portraitId", 0) > 0)
            assert portrait("A") == dict(status="waiting", portraitId=0)
            assert peer("workspace.snapshot")["customerCount"] == 1
        page.evaluate("value=>window.heading=value", unlinked)
        click("切换到助理 B", accounts)
        layout(other)
        page.evaluate("([v,n]) => webOwner(v,n)", [other, OTHER])
        # The reminder is independent of WebView unread counts. Heading text
        # never selects the recipient. Both views stay open through navigation.
        reminder = accounts.locator(".wa-reminder")
        queue = page.get_by_role("dialog", name="待回复", exact=True)
        expect(reminder).to_have_attribute("data-late", "true")
        reminder.click()
        shared = queue.locator(".wa-reply-list button").filter(has_text=unlinked)
        expect(shared).to_have_count(2)
        expect(shared.first).to_contain_text("助理 A")
        assert "仅助理" not in queue.inner_text()
        if shots:
            page.wait_for_timeout(280)
            page.screenshot(path=shots / "waiting-replies.png")
        # An identity change while the queue is open must remove the stale
        # account immediately, without hiding the verified account.
        page.evaluate("([v,n]) => webOwner(v,n)", [reopened, OTHER])
        expect(shared).to_have_count(1)
        expect(shared.first).to_contain_text("助理 B")
        page.evaluate("([v,n]) => webOwner(v,n)", [reopened, SELF])
        expect(shared).to_have_count(2)
        queue.get_by_label("待回复账号").select_option("A")
        expect(shared).to_have_count(1)
        shared.click()
        expect(chat.locator(".messages")).to_contain_text("仅助理 A")
        expect(chat.locator(".messages")).not_to_contain_text("仅助理 B")
        live(reopened,other)
        click("WhatsApp 网页版", page)
        layout(reopened)
        expect(reminder).to_have_attribute("data-late", "true")
        click("切换到助理 B", accounts)
        layout(other)
        click("客户资料", page.locator(".wa-tools"))
        expect(customer.get_by_text("待关联", exact=True)).to_be_visible()
        expect(customer).to_contain_text("本账号已有 1 条私聊待关联")
        photo = customer.locator(".wa-peer img")
        expect(photo).to_be_visible()
        with workspace(home) as peer:
            owner = group_customer(peer, "客户中心新档", unlinked)
            assert peer("customers.detail", id=owner["id"])["photo"] == PHOTO
            assert peer("workspace.snapshot")["customerCount"] == 2
        expect(customer.get_by_text("客户中心新档", exact=True)).to_be_visible()
        expect(photo).to_be_visible()
        page.evaluate("()=>window.heading=''")
        expect(photo).to_have_count(0)
        expect(customer.get_by_text("客户中心新档", exact=True)).to_have_count(0)
        click("关闭客户核对", customer)
        live(reopened,other)
        # A late CRM match now opens the correct linked thread instead.
        reminder.click()
        queue.get_by_label("待回复账号").select_option("B")
        linked = queue.locator(".wa-reply-list button").filter(has_text="客户中心新档")
        expect(linked).to_have_count(1)
        linked.click()
        expect(chat.locator(".messages")).to_contain_text("仅助理 B")
        expect(chat.locator(".messages")).not_to_contain_text("仅助理 A")
        click("WhatsApp 网页版", page)
        layout(other)
        live(reopened,other)
        # Manage a third, fresh account without terminating either running account.
        click("添加账号", accounts)
        page.get_by_label("账号名称", exact=True).fill("售后一组")
        click("去扫码", page)
        card = accounts.locator(".wa-card").filter(has_text="售后一组")
        expect(card.locator(".wa-account")).to_have_attribute("aria-pressed","true")
        code = page.evaluate("webCalls.filter(c=>c.action==='web.open').at(-1).args.account")
        third = opened(7, code)
        layout(third)
        live(reopened,other,third)
        card.locator(".wa-account").click(button="right")
        click("置顶", page)
        expect(accounts.locator(".wa-card").first).to_contain_text("售后一组")
        click("账号设置 " + code, accounts)
        page.get_by_label("工作台备注").fill("售后值班")
        click("保存显示设置", page)
        expect(accounts.locator(".wa-card").first).to_contain_text("售后值班")
        click("账号设置 " + code, accounts)
        click("删除账号", page)
        page.get_by_label("我确认从当前工作区删除账号").check()
        click("删除账号", page)
        closed(third)
        expect(accounts.locator(".wa-card")).to_have_count(2)
        live(reopened,other)
        page.keyboard.press("Control+l")
        closed(reopened)
        closed(other)
        live()
        expect(page.locator("input[name=password]")).to_be_visible()
        unlock(page)
        expect(accounts.get_by_text("已登录", exact=True)).to_have_count(2)
        assert len(page.evaluate("[...webPages.keys()]")) == 2
        assert device.commands("sync-settings") == [initial]
        assert second_device.commands("sync-settings") == [initial_b]
        assert not errors, errors
    except Exception:
        if shots:
            page.screenshot(path=shots / "error.png")
        print(errors)
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


def many(context, home):
    codes = [f"CS{i:02}" for i in range(1, 11)]
    with workspace(home, create=True) as call:
        for code in codes:
            bind(call, code, "assistant")
    context.add_init_script("Object.defineProperty(window,'nexusWhatsAppWeb',{value:true})")
    page, process, errors = connect(context, home, secure=True)
    page.set_default_timeout(15000)
    try:
        page.evaluate(HOST, CONTACT)
        page.evaluate("codes=>window.savedProfiles=codes", codes)
        unlock(page)
        rail = page.locator(".wa-accounts")
        cards = rail.locator(".wa-card")
        search = rail.get_by_label("搜索助理账号")
        expect(rail.get_by_text("已登录", exact=True)).to_have_count(10)
        assert rail.locator(".wa-avatar").all_text_contents() == [code[-2:] for code in codes]
        views = page.evaluate("Array.from(webPages.keys())")
        assert len(views) == len(codes)
        search.fill("cs10")
        expect(cards).to_have_count(1)
        search.press("Enter")
        expect(cards).to_have_count(10)
        wait(lambda: page.evaluate("webPages.get(placed)?.account"), lambda code: code == "CS10")
        click("账号设置 CS10", rail)
        click("置顶", page)
        expect(cards.first).to_contain_text("CS10")
        search.fill("CS0")
        expect(cards).to_have_count(9)
        search.press("Escape")
        expect(cards).to_have_count(10)
        for code in codes + list(reversed(codes)):
            click("切换到助理 " + code, rail)
        wait(lambda: page.evaluate("webPages.get(placed)?.account"), lambda code: code == "CS01")
        assert page.evaluate("Array.from(webPages.keys())") == views
        assert page.evaluate("webCalls.filter(c=>c.action==='web.open').length") == 10
        assert not page.evaluate("webCalls.some(c=>c.action==='web.close')")
        # A burst of background failures must not steal the active chat.
        # Rapid status changes for retired views cannot change the replacements.
        selected = page.evaluate("placed")
        retired = page.evaluate("""() => {
            dispatchEvent(new Event('offline'))
            const old = [...webPages.keys()].filter(id => id!==placed)
            for(const id of old)webStatus(id,'failed')
            return old
        }""")
        expect(rail.get_by_text("等待网络", exact=True)).to_have_count(9)
        page.evaluate("dispatchEvent(new Event('online'));dispatchEvent(new Event('online'))")
        expect(rail.get_by_text("已登录", exact=True)).to_have_count(10)
        assert page.evaluate("placed") == selected
        assert page.evaluate("webCalls.filter(c=>c.action==='web.open').length") == 19
        page.evaluate("""old => {
            for(const id of old)webStatus(id,'signed-99')
            for(const [id,r] of webPages)webStatus(id,'signed-'+Number(r.account.slice(2)))
        }""", retired)
        expect(rail.locator(".wa-unread")).to_have_count(10)
        for index, code in enumerate(codes, 1):
            expect(rail.get_by_role("button", name="切换到助理 "+code).locator(".wa-unread")).to_have_text(str(index))
        assert page.evaluate("placed") == selected
        if shots:
            page.screenshot(path=shots / "ten-accounts.png")
        page.keyboard.press("Control+l")
        expect(page.locator("input[name=password]")).to_be_visible()
        wait(lambda: page.evaluate("webPages.size"), lambda count: count == 0)
        unlock(page)
        expect(rail.get_by_text("已登录", exact=True)).to_have_count(10)
        expect(cards.first).to_contain_text("CS10")
        wait(lambda: page.evaluate("webPages.get(placed)?.account"), lambda code: code == "CS10")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    with temporary_device(HELPER) as runtime, TemporaryDirectory() as home, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home, runtime)
        with TemporaryDirectory() as larger:
            many(browser.new_context(offline=True, viewport={"width": 980, "height": 640}), larger)
        browser.close()
    print("Ten independent web sessions, background restart, two isolated receivers, CRM association and automatic fill passed.")
