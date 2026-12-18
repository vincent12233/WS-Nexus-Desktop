"""Scope changes and archive status in an offline browser with a synthetic linked device."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, group_customer, workspace
from desktop import connect
from device import CONTACT, OTHER, SELF
from device_archive import click
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind


def check(context, home, runtime):
    with workspace(home, create=True) as call:
        for account in ("A", "B"):
            bind(call, account, "assistant")
            call("assistant.authorize", account=account, archive=True)
        group_customer(call, "名单内客户", CONTACT)

    device = HistoryDevice(runtime).profile(SELF)
    page, process, errors = connect(context, home)
    page.set_default_timeout(15000)
    expect.set_options(timeout=15000)
    chat = page.locator(".chat-private")
    row = chat.locator(".empty-chat .device-row")
    dialog = page.get_by_role("dialog", name="接收私聊 · A", exact=True)
    picker = dialog.get_by_label("接收范围")
    consent = dialog.get_by_label("我允许检查此会话的登录身份")
    confirm = dialog.get_by_label("我确认这是助理 A 的账号")
    expand = row.get_by_role("button", name="切换到全部私聊")
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("[data-tab=chat]").click()
        click("登录 WhatsApp 并同步私聊", chat)
        click("助理 A · 测试设备-A", page.get_by_role("dialog", name="登录 WhatsApp"))
        dialog.get_by_label("本人登录号码").fill(SELF)
        picker.select_option("customers")
        expect(dialog).to_contain_text("仅接收客户中心名单内的号码")
        expect(dialog).to_contain_text("不请求整份历史")
        consent.check()
        click("核对身份", dialog)
        confirm.check()
        click("开始接收", dialog)
        expect(row).to_contain_text("跟随客户中心 · 1 位")
        old, = until(lambda: device.commands("sync-settings"))
        assert old["known"] == [CONTACT] and not old["discover"]
        device.emit("archive-limited")
        expect(row).to_contain_text("正在后台核对归档，已按授权接收私聊")
        expect(row).not_to_contain_text("收发已暂停")
        expand.click()
        click("取消", row)
        expect(expand).to_be_visible()
        device.emit("archive-ready")
        expect(row).not_to_contain_text("后台核对归档")
        assert device.commands("sync-settings") == [old]

        # Stop only the confirmed ticket. Reuse its account, with both consents reset.
        expand.click()
        click("停止并重新核对", row)
        expect(picker).to_have_value("all")
        expect(dialog.get_by_label("本人登录号码")).to_have_value(SELF)
        expect(consent).not_to_be_checked()
        expect(dialog.get_by_role("button", name="核对身份")).to_be_disabled()
        consent.check()
        click("核对身份", dialog)
        expect(confirm).not_to_be_checked()
        expect(dialog.get_by_role("button", name="开始接收")).to_be_disabled()
        suggestions = dialog.get_by_label("对照客户中心生成补档建议")
        automatic = dialog.get_by_label("匹配后自动补空")
        expect(automatic).to_be_checked()
        confirm.check()
        suggestions.uncheck()
        expect(automatic).to_have_count(0)
        expect(confirm).not_to_be_checked()
        suggestions.check()
        expect(automatic).not_to_be_checked()
        automatic.check()
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 760})
            assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
        assert device.commands("sync-settings") == [old]
        confirm.check()
        click("开始接收", dialog)
        expect(row).to_contain_text("全部可用私聊")
        expect(expand).to_have_count(0)
        new, = until(lambda: device.commands("sync-settings")[1:])
        assert new["connectionId"] != old["connectionId"] and new["discover"] and new["initialSync"]

        device.emit("archive-wait")
        expect(row).to_contain_text("收发已暂停")
        device.emit("archive-limited")
        device.emit("private-sync", result="requested")
        expect(row).to_contain_text("正在后台核对归档，已按授权接收私聊")
        expect(row).to_contain_text("已请求手机历史")
        expect(row).not_to_contain_text("收发已暂停")
        counts = row.get_by_role("group", name="本次连接的接收统计")
        expect(counts).to_contain_text("已核对会话 0 个")
        expect(counts).to_contain_text("实时新增 0 条")
        expect(counts).to_contain_text("历史补收 0 条")
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 760})
            assert row.evaluate("e=>e.scrollWidth<=e.clientWidth")
        device.emit("private-directory", chats=[dict(phone=OTHER, at=0)])
        person = chat.locator(".person").filter(has_text=OTHER)
        expect(person).to_contain_text("等待同步消息")
        device.private("未匹配号码的实时来信", phone=OTHER)
        expect(person).to_have_count(1)
        person.click()
        expect(chat.locator(".messages")).to_contain_text("未匹配号码的实时来信")
        page.set_viewport_size({"width": 390, "height": 760})
        click("会话列表", chat)
        chat.locator(".chat-sync").click()
        status = page.get_by_role("dialog", name="WhatsApp 同步状态")
        expect(status).to_contain_text("最近新消息")
        expect(status).to_contain_text("正在后台核对归档")
        counts = status.get_by_role("group", name="本次连接的接收统计")
        expect(counts).to_contain_text("已核对会话 1 个")
        expect(counts).to_contain_text("实时新增 1 条")
        older = dict(phone=OTHER, key="previous", outgoing=False, at=int(time())-90, body="更早的历史消息")
        device.emit("private-batch", texts=[older])
        expect(counts).to_contain_text("历史补收 1 条")
        expect(counts).to_contain_text("接收时待关联 2 条")
        device.emit("private-batch", texts=[older])
        expect(counts).to_contain_text("已去重 1 条")
        expect(counts).to_contain_text("历史补收 1 条")
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 760})
            assert status.evaluate("e=>e.scrollWidth<=e.clientWidth")
        device.emit("archive-ready")
        expect(status).not_to_contain_text("后台核对归档")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        check(browser.new_context(offline=True), home, runtime)
        browser.close()
    print("Private scope confirmation, background archive checks and live inbox passed.")
