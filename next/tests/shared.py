"""Live changes across two desktop processes, including a conflicted inline edit."""
import secrets
import shutil
import tempfile
from contextlib import ExitStack
from playwright.sync_api import sync_playwright, expect
from desktop import connect, shots
from roster_ui import group_chat_ui

expect.set_options(timeout=18000)


def click(root, name):
    root.get_by_role("button", name=name, exact=True).click()


def activate(page):
    page.bring_to_front()
    page.evaluate("window.dispatchEvent(new Event('focus'))")


def check(ctx, home):
    password = secrets.token_hex(12)
    failures = []
    with ExitStack() as stack:
        def start(first=False):
            p, proc, errors = connect(ctx, home)
            stack.callback(proc.wait, timeout=20)
            stack.callback(proc.stdin.close)
            stack.callback(p.close)
            failures.append(errors)
            p.set_default_timeout(20000)
            p.locator(".entry [name=password]").fill(password)
            if first:
                p.locator(".entry [name=confirm]").fill(password)
            click(p, "创建并进入" if first else "解锁并进入")
            expect(p.locator(".metrics strong")).to_have_text(["0", "0", "0"])
            return p

        a = start(True)
        b = start()
        dialog = b.get_by_role("dialog")
        activate(a)
        group_chat_ui(a, "甲组", "0980003321")
        expect(a.locator(".identity h2")).to_have_text("甲组")
        activate(b)
        expect(b.locator(".metrics strong")).to_have_text(["1", "0", "1"])
        click(b, "工作区设置")
        field = dialog.get_by_label("工作区名称")
        field.fill("尚未提交的设置")
        activate(a)
        click(a, "工作区设置")
        a.get_by_label("工作区名称").fill("已保存的设置")
        click(a, "保存设置")
        expect(a.locator(".workspace-name")).to_have_text("已保存的设置")
        activate(b)
        expect(b.locator(".data-refresh")).to_have_count(1)
        expect(field).to_have_value("尚未提交的设置")
        click(dialog, "保存设置")
        expect(dialog.get_by_role("alert")).to_contain_text("另一窗口")
        expect(field).to_have_value("尚未提交的设置")
        click(dialog, "取消")
        activate(b)
        expect(b.locator(".workspace-name")).to_have_text("已保存的设置")
        click(b, "工作区设置")
        expect(field).to_have_value("已保存的设置")
        click(dialog, "取消")

        for p in [b, a]:
            activate(p)
            p.locator("[data-tab=phone]").click()
            expect(p.locator(".ledger")).to_be_visible()
        click(a, "新增手机号")
        for label, value in [("手机位置","本机一"), ("手机号码","0980003321"), ("备注","原始备注")]:
            a.get_by_role("dialog").get_by_label(label, exact=True).fill(value)
        click(a.get_by_role("dialog"), "保存")
        expect(a.locator(".ledger tbody")).to_contain_text("原始备注")
        activate(b)
        expect(b.locator(".ledger tbody")).to_contain_text("原始备注")
        click(b, "快改")
        note = b.locator(".ledger").get_by_label("备注", exact=True)
        note.fill("尚未提交的备注")
        activate(a)
        click(a, "快改")
        a.locator(".ledger").get_by_label("备注", exact=True).fill("另一窗口已保存")
        click(a.locator(".ledger"), "保存")
        expect(a.locator(".ledger tbody")).to_contain_text("另一窗口已保存")
        activate(b)
        expect(b.locator(".data-refresh")).to_be_visible()
        expect(note).to_have_value("尚未提交的备注")
        click(b.locator(".ledger"), "保存")
        expect(b.locator(".registry").get_by_role("alert")).to_contain_text("已变更")
        expect(note).to_have_value("尚未提交的备注")
        if shots:
            b.screenshot(path=shots/"shared-conflict.png")
        click(b.locator(".ledger"), "取消")
        activate(b)
        expect(b.locator(".ledger tbody")).to_contain_text("另一窗口已保存")
        expect(b.locator(".data-refresh")).to_have_count(0)
        # A held selection on an inactive tab must not block refresh elsewhere.
        selected=b.get_by_label("选择 0980003321",exact=True)
        selected.check()
        b.locator("[data-page=customers]").click()
        expect(b.locator(".crm-name")).to_have_count(1)
        activate(a)
        group_chat_ui(a, "乙组", "0980003322")
        expect(a.locator(".identity h2")).to_have_text("乙组")
        activate(b)
        expect(b.locator(".crm-name")).to_have_count(2)
        b.locator("[data-tab=phone]").click()
        expect(selected).to_be_checked()
        click(b,"取消选择")
        expect(selected).not_to_be_checked()
        assert not any(failures), failures
        print("Two active SQLCipher processes: automatic refresh, settings conflict and protected phone edit passed.")


with tempfile.TemporaryDirectory() as tmp, sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
    try:
        check(browser.new_context(offline=True,viewport={"width":1440,"height":900}),tmp)
    finally:
        browser.close()
