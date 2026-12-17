"""Seat controls with an isolated fake linked device and an encrypted desktop workspace."""
from playwright.sync_api import expect

from capture import PASSWORD, workspace
from desktop import connect
from seat_online import FIRST, SECOND, SELF, VIP


def check(context, home, fixture):
    with workspace(home, create=True) as call:
        for code, role, transport in (("S", "support", "waha"), ("V", "vip", "device")):
            call("maintenance.account", operation="bind", code=code, role=role,
                 binding="测试设备-" + code, scope="all", transport=transport)

    page, process, errors = connect(context, home)
    page.set_default_timeout(30000)
    expect.set_options(timeout=30000)
    dialog = page.locator("dialog[open]").last
    chat = page.locator(".chat-seats")
    draft = chat.get_by_role("textbox", name="回复草稿", exact=True)
    status = chat.locator(".seat-status")
    messages = chat.locator(".messages")
    method = dialog.get_by_label("接入方式")
    consent = dialog.get_by_label("我允许检查")
    phone = dialog.get_by_label("本人登录号码")

    def button(name):
        return page.get_by_role("button", name=name, exact=True)

    def login(number, pair):
        fixture.profile(number, qr=pair)
        page.keyboard.press("Alt+2" if pair else "Alt+3")
        button("连接账号").click()
        if pair:
            expect(method).to_have_value("waha")
            dialog.get_by_label("访问密钥").fill("unused")
            consent.check()
            method.select_option("device")
        expect(method).to_have_value("device")
        expect(dialog.get_by_label("测试联系人号码")).to_have_count(0)
        expect(dialog.get_by_label("本机端口")).to_have_count(0)
        expect(consent).not_to_be_checked()
        consent.check()
        expect(button("核对身份")).to_be_disabled()
        phone.fill(number)
        expect(consent).not_to_be_checked()
        consent.check()
        button("核对身份").click()
        if pair:
            expect(button("显示配对码")).to_be_disabled()
            dialog.get_by_label("我确认这是自己的本机测试会话").check()
            button("显示配对码").click()
            expect(dialog.get_by_alt_text("本机会话配对码")).to_be_visible()
            fixture.emit("online")
        expect(dialog).to_contain_text(number)
        expect(dialog).to_contain_text("逐群选择是否接收附件")
        expect(dialog).to_contain_text("手动补收仅含文字")
        expect(dialog.get_by_label("允许逐条发送")).not_to_be_checked()
        if pair:
            dialog.get_by_label("我确认这是").check()
            dialog.get_by_label("允许逐条发送").check()
            expect(dialog.get_by_label("我确认这是")).not_to_be_checked()
        expect(button("读取群目录")).to_be_disabled()
        assert not fixture.commands("groups-refresh")
        dialog.get_by_label("我确认这是").check()
        button("读取群目录").click()
        button("在线群目录").click()
        choices = dialog.locator(".seat-choices button")
        expect(choices).to_have_count(2)
        expect(choices.filter(has_text=SECOND)).to_have_count(1)
        choices.filter(has_text=FIRST).click()
        expect(button("确认接收")).to_be_disabled()
        assert not fixture.watch()
        dialog.get_by_role("checkbox").check()
        button("确认接收").click()
        expect(status).to_contain_text(FIRST)

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        button("解锁并进入").click()
        page.locator("[data-tab=chat]").click()
        login(SELF, True)
        fixture.incoming(FIRST, "客服群来信")
        expect(messages).to_contain_text("客服群来信")
        assert list(fixture.watch()) == [FIRST]
        draft.fill("客服群回复")
        button("在线发送").click()
        dialog.get_by_role("checkbox").check()
        fixture.emit("archive-wait")
        expect(dialog.get_by_role("alert")).to_contain_text("确认已失效")
        expect(button("确认发送这一条")).to_have_count(0)
        button("返回会话").click()
        expect(status).to_contain_text("等待核实归档状态")
        expect(button("在线发送")).to_be_disabled()
        fixture.emit("reconnecting")
        expect(status).to_contain_text("正在重连")
        expect(button("在线发送")).to_be_disabled()
        fixture.emit("online")
        expect(status).to_contain_text("接收中")
        expect(draft).to_have_value("客服群回复")
        button("在线发送").click()
        expect(dialog).to_contain_text(FIRST)
        expect(dialog).to_contain_text(SELF)
        expect(dialog.get_by_label("群消息内容")).to_have_value("客服群回复")
        expect(button("确认发送这一条")).to_be_disabled()
        dialog.get_by_role("checkbox").check()
        assert not fixture.commands("group-send")
        button("确认发送这一条").click()
        expect(messages.locator(".message.outgoing")).to_contain_text("客服群回复")
        sent, = fixture.commands("group-send")
        assert sent["jid"] == FIRST and sent["text"] == "客服群回复"

        login(VIP, False)
        fixture.incoming(FIRST, "VIP 群来信")
        expect(messages).to_contain_text("VIP 群来信")
        expect(messages).not_to_contain_text("客服群来信")
        expect(button("在线发送")).to_have_count(0)
        assert not fixture.commands("group-send")

        button("查看在线连接").click()
        row = page.locator(".device-row").filter(has_text="VIP V")
        row.get_by_role("button", name="停止连接").click()
        expect(row).to_have_count(0)
        page.locator("tr").filter(has_text="测试设备-V").get_by_role("button", name="连接群聊").click()
        expect(phone).to_have_value(VIP)
        expect(phone).not_to_be_editable()
        button("清除本机配对").click()
        button("取消操作").click()
        button("清除本机配对").click()
        button("确认清除本机配对").click()
        expect(phone).to_have_value(VIP)
        expect(button("清除本机配对")).to_have_count(0)
        method.select_option("waha")
        expect(dialog.get_by_label("会话名称")).to_have_value("default")
        expect(dialog.get_by_label("访问密钥")).to_have_value("")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=20)
