"""Delete workspace accounts in an offline browser, never a real WhatsApp login."""
from hashlib import sha256
from pathlib import Path
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import group_chat, workspace
from device import OTHER
from device_archive import click, opened_device
from device_direct import temporary_device
from direct_groups import FAKE, bind


def check(context, home, runtime):
    with opened_device(context, home, runtime) as (page, device, _), workspace(home) as peer:
        accounts = page.locator("[data-screen=accounts]")
        live = accounts.locator(".device-row")

        def roster():
            return {row["code"]: row for row in peer("maintenance.accounts")["rows"]}

        def open_delete(code):
            name = "删除账号 · " + (code or "监控号")
            accounts.get_by_title(name, exact=True).click()
            dialog = page.get_by_role("dialog", name=name, exact=True)
            expect(dialog.get_by_role("button", name="删除账号")).to_be_disabled()
            expect(dialog.get_by_role("checkbox")).not_to_be_checked()
            expect(dialog).to_contain_text("停止该账号在当前工作区的收发并解除授权")
            expect(dialog).to_contain_text("客户资料和历史会话会保留")
            expect(dialog).to_contain_text("不能复用" if code else "重新绑定监控号")
            return dialog

        def remove(code):
            dialog = open_delete(code)
            dialog.get_by_role("checkbox").check()
            click("删除账号", dialog)
            expect(dialog).not_to_be_visible()
            expect(accounts.get_by_title("删除账号 · " + (code or "监控号"), exact=True)).to_have_count(0)
            assert code not in roster()

        bind(peer, "", "monitor")
        bind(peer, "SUP", "support")
        bind(peer, "VIP", "vip")
        bind(peer, "THIRD", "third")
        group_chat(peer, name="旧本机客户", phone=OTHER, account="LOCAL")
        for code, operation in (("SUP", "revoke"), ("VIP", "pause"), ("THIRD", "scope")):
            row = roster()[code]
            peer("maintenance.account", operation=operation, code=code, role=row["role"],
                 revision=row["revision"], confirm=True, scope="none")
        initial = roster()
        assert initial["LOCAL"]["revision"] == 0
        expect(accounts.locator(".mt-delete")).to_have_count(6)

        # Consent must not survive Escape, Cancel or closing the dialog.
        for action in ("Escape", "取消", "关闭"):
            dialog = open_delete("A")
            dialog.get_by_role("checkbox").check()
            if action == "Escape":
                page.keyboard.press("Escape")
            else:
                click(action, dialog)
            expect(dialog).not_to_be_visible()
            assert roster() == initial

        device.private("取消后仍可接收")
        expect(live).to_contain_text("新增 1 条")
        unmatched = "+12025550148"
        device.private("未关联的原文", phone=unmatched)
        expect(live).to_contain_text("新增 2 条")
        # Keep the thread mounted while deleting the account in another tab.
        chat = page.locator(".chat-private")
        page.locator("[data-tab=chat]").click()
        chat.locator(".person").filter(has_text="测试联系人").click()
        expect(chat.get_by_label("回复草稿", exact=True)).to_be_editable()
        page.locator("[data-tab=accounts]").click()
        state = peer("workspace.snapshot")
        original, = [c for c in state["contacts"] if c["account"] == "A"]
        remove("A")
        expect(accounts.get_by_title("删除账号 · SUP")).to_be_visible()
        expect(live).to_have_count(0)
        assert peer("workspace.snapshot")["customerCount"] == state["customerCount"]
        history = peer("workspace.thread", threadId=original["threadId"])
        assert history["messages"][-1]["text"] == "取消后仍可接收"
        page.locator("[data-tab=chat]").click()
        expect(chat.locator(".messages")).to_contain_text("取消后仍可接收")
        expect(chat.locator(".compose")).to_contain_text("账号已删除，仅可查看历史")
        expect(chat.get_by_role("button", name="在线发送")).to_have_count(0)
        chat.locator(".person").filter(has_text=unmatched).click()
        expect(chat.locator(".messages")).to_contain_text("未关联的原文")
        expect(chat.locator(".compose")).to_contain_text("账号已删除，仅可查看历史")
        expect(chat.locator(".compose textarea")).to_have_count(0)
        expect(chat.get_by_role("button", name="连接助理")).to_have_count(0)
        page.locator("[data-tab=accounts]").click()
        click("工作区诊断", accounts)
        maintenance = page.locator("[data-screen=maintenance]")
        click("私聊保留", maintenance)
        retained = maintenance.get_by_label("已停用或删除的普通助理")
        expect(retained.locator("option[value=A]")).to_have_text("A · 已删除")
        page.locator("[data-tab=accounts]").click()

        click("新增账号", accounts)
        add = page.get_by_role("dialog", name="登记本机绑定")
        add.get_by_label("独立账号编号").fill("A")
        add.get_by_label("绑定名称").fill("不可复用")
        click("登记本机绑定", add)
        expect(add.get_by_role("alert")).to_contain_text("不能复用")
        click("取消", add)
        # Block acquisition of the cleanup lock in this disposable workspace.
        # The account is retired even when local pairing cleanup needs attention.
        database, = Path(home).rglob("workspace.db")
        Path(str(database) + ".wa-" + sha256(b"account/VIP").hexdigest().upper()).mkdir()
        remove("VIP")
        warning = accounts.get_by_role("alert").filter(has_text="已关联设备")
        expect(warning).to_contain_text("VIP")
        expect(warning).to_contain_text("本机仍留有配对资料")
        click("知道了", warning)
        expect(warning).to_have_count(0)
        for code in ("SUP", "THIRD", "LOCAL", ""):
            remove(code)
        expect(accounts).to_contain_text("没有符合条件的账号")
        assert not roster()

        # Only the fixed monitor slot may return, under a new generation.
        click("新增账号", accounts)
        add.get_by_label("用途").select_option("monitor")
        add.get_by_label("绑定名称").fill("新监控设备")
        click("登记本机绑定", add)
        expect(accounts.locator("tbody")).to_contain_text("新监控设备")
        current = roster()
        assert set(current) == {""} and current[""]["generation"] > initial[""]["generation"]
    with workspace(home) as reopened:
        assert [row["code"] for row in reopened("maintenance.accounts")["rows"]] == [""]
        assert reopened("workspace.snapshot")["customerCount"] == state["customerCount"]


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        check(browser.new_context(offline=True), home, runtime)
        browser.close()
    print("Account deletion, cancel, disconnect, history retention and monitor rebinding passed.")
