"""Desktop history controls, with a fake phone and an isolated encrypted workspace."""
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect
from device_direct import until
from device_history import CONTACT, FIRST, MOBILE, SELF, HistoryDevice, bind, seed_private


def check(runtime):
    with TemporaryDirectory() as home, sync_playwright() as p:
        with workspace(home, create=True) as call:
            seed_private(call)
            bind(call, "S", "support")
        browser = p.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        try:
            exercise(browser.new_context(offline=True), home, runtime)
        finally:
            browser.close()


def exercise(context, home, runtime):
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    expect.set_options(timeout=20000)
    dialog = page.locator("dialog[open]").last
    chat = page.locator("[data-screen=chat] .chat-center")
    person = page.locator("[data-screen=chat] .person[aria-current=true]")
    messages = chat.locator(".messages")
    draft = chat.get_by_role("textbox", name="回复草稿", exact=True)

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    def login(number):
        dialog.get_by_label("本人登录号码").fill(number)
        if number == MOBILE:
            dialog.get_by_label("测试联系人号码").fill(CONTACT)
        dialog.get_by_label("我允许检查").check()
        click("核对身份")
        dialog.get_by_label("我确认这是").check()
        click("开始接收" if number == MOBILE else "读取群目录")
        expect(dialog).to_have_count(0)

    def start(device, index):
        expect(dialog).to_contain_text("最多 50 条")
        click("确认补收")
        expect(dialog).to_contain_text("正在等待手机")
        return device.request(index)

    def pages(device, limit):
        first = len(device.commands("desktop-history"))
        click("从手机补收", chat)
        select = dialog.get_by_label("补收批次")
        expect(select).to_have_value("1")
        select.select_option(str(limit))
        click("确认补收")
        for n in range(limit):
            expect(dialog).to_contain_text(f"第 {n+1} / {limit} 批")
            # Pump the browser binding while the real Bridge requests the next page.
            yield until(lambda: device.commands("desktop-history")[first+n:] or page.wait_for_timeout(40))[0]

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        private = HistoryDevice(runtime).profile(MOBILE)
        click("设备登录", page.locator("[data-screen=accounts] tbody tr").filter(has_text="测试设备-A"))
        login(MOBILE)
        page.locator("nav [data-page=chat]").click()
        page.locator("[data-screen=chat] .person").filter(has_text="测试联系人").first.click()
        draft.fill("私聊草稿")
        click("从手机补收", chat)
        expect(dialog).to_contain_text("还没有可用于定位的设备消息")
        click("返回会话")
        private.private("现有私聊")
        expect(messages).to_contain_text("现有私聊")
        expect(draft).to_have_value("私聊草稿")
        expect(person.locator("i[aria-label^=未读]")).to_have_count(0)
        click("从手机补收", chat)
        expect(dialog).to_contain_text(CONTACT)
        canceled = start(private, 0)
        click("取消补收")
        private.reply(canceled, ["已取消记录"])
        click("从手机补收", chat)
        private.reply(start(private, 1), [], result="error")
        expect(dialog.get_by_role("alert")).to_be_visible()
        click("重新核对")
        request = start(private, 2)
        private.private("补收时的新私聊")
        private.reply(request, [f"较早私聊 {i}" for i in range(50)])
        expect(dialog).to_contain_text("本机新增 50 条")
        click("返回会话")
        # The connected composer follows live arrivals at the bottom even when
        # an older batch was committed after the latest incoming message.
        expect(messages).to_contain_text("补收时的新私聊")
        expect(draft).to_have_value("私聊草稿")
        expect(person.locator("i[aria-label^=未读]")).to_have_count(0)
        click("查看补收的 50 条记录", chat)
        expect(messages.locator(".chat-anchor")).to_contain_text("较早私聊 0")
        click("从手机补收", chat)
        private.reply(start(private, 3), ["更早的私聊"])
        click("查看补收记录")
        expect(messages.locator(".chat-anchor")).to_contain_text("更早的私聊")
        click("较新的消息", chat)
        expect(messages).to_contain_text("现有私聊")
        expect(messages).not_to_contain_text("已取消记录")
        expect(draft).to_have_value("私聊草稿")
        # Explicitly reading a historical anchor must not consume new arrivals.
        private.private("查看历史时的新私聊")
        expect(person.get_by_label("未读 1", exact=True)).to_be_visible()
        expect(messages).not_to_contain_text("查看历史时的新私聊")
        chat.get_by_role("button", name="有新消息 · 查看最新").click()
        expect(messages).to_contain_text("查看历史时的新私聊")
        expect(draft).to_have_value("私聊草稿")
        expect(person.locator("i[aria-label^=未读]")).to_have_count(0)

        for n, command in enumerate(pages(private, 3)):
            assert command["phone"] == CONTACT
            if n:
                assert command["anchor"]["key"] == previous["id"]
            text = dict(id=f"PAGE{n}", at=command["anchor"]["at"]-1, body=f"补收私聊 {n}", outgoing=False)
            rows = [text] if not n else [text, previous, dict(text, id="LATE", at=text["at"]+2)]
            private.reply(command, rows)
            previous = text
        expect(dialog).to_contain_text("本机新增 3 条")
        expect(dialog).to_contain_text("重复 2 条")
        expect(dialog).to_contain_text("跳过 2 条")
        expect(dialog).to_contain_text("最早")
        click("查看补收记录")
        expect(messages.locator(".chat-anchor")).to_contain_text("补收私聊 2")
        assert len(private.commands("desktop-history")) == 7
        pending = pages(private, 5)
        private.reply(next(pending), ["停止前已保存"])
        cancelled = next(pending)
        click("取消补收")
        private.reply(cancelled, ["不应保存"])
        expect(dialog).to_contain_text("已停止补收")
        click("查看补收记录")
        expect(messages.locator(".chat-anchor")).to_contain_text("停止前已保存")
        expect(messages).not_to_contain_text("不应保存")
        expect(draft).to_have_value("私聊草稿")

        seat = HistoryDevice(runtime).profile(SELF)
        page.keyboard.press("Alt+2")
        click("连接账号", page)
        login(SELF)
        click("在线群目录", page)
        dialog.locator(".seat-choices button").filter(has_text=FIRST).click()
        dialog.get_by_role("checkbox").check()
        click("确认接收")
        seat.incoming(FIRST, "现有群聊")
        expect(messages).to_contain_text("现有群聊")
        draft.fill("群聊草稿")
        click("从手机补收", chat)
        expect(dialog).to_contain_text(FIRST)
        request = start(seat, 0)
        seat.incoming(FIRST, "补收时的新来信")
        seat.reply(request, [f"较早群聊 {i}" for i in range(50)])
        expect(dialog).to_contain_text("本机新增 50 条")
        click("查看补收记录")
        expect(messages.locator(".chat-anchor")).to_contain_text("较早群聊 0")
        click("较新的消息", chat)
        expect(messages).to_contain_text("现有群聊")
        unread = person.get_by_label("未读 1", exact=True)
        expect(unread).to_be_visible()
        expect(unread).to_have_text("1")
        click("更早的消息", chat)
        expect(messages).to_contain_text("较早群聊 0")
        expect(unread).to_be_visible()
        click("返回最新", chat)
        expect(messages).to_contain_text("补收时的新来信")
        expect(person.locator("i[aria-label^=未读]")).to_have_count(0)
        click("从手机补收", chat)
        request = start(seat, 1)
        seat.incoming(FIRST, "返回会话后的最新消息")
        seat.reply(request, [])
        expect(dialog).to_contain_text("没有新增文字")
        click("返回会话")
        expect(messages).to_contain_text("返回会话后的最新消息")
        expect(draft).to_have_value("群聊草稿")
        for n, command in enumerate(pages(seat, 5)):
            assert command["jid"] == FIRST
            seat.reply(command, [f"补收群聊 {n}"])
        expect(dialog).to_contain_text("本机新增 5 条")
        expect(dialog).to_contain_text("已完成 5 批")
        click("返回会话")
        assert len(seat.commands("desktop-history")) == 7
        for outcome in ("returned", "timeout"):
            pending = pages(seat, 3)
            seat.reply(next(pending), [f"群聊 {outcome}"])
            seat.reply(next(pending), [], result=outcome)
            if outcome == "returned":
                expect(dialog).to_contain_text("本批没有新增文字")
            else:
                expect(dialog.get_by_role("alert")).to_contain_text("没有及时返回")
            expect(dialog).to_contain_text("本机新增 1 条")
            click("查看补收记录")
            expect(messages.locator(".chat-anchor")).to_contain_text(f"群聊 {outcome}")
        assert len(seat.commands("desktop-history")) == 11
        expect(draft).to_have_value("群聊草稿")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)
