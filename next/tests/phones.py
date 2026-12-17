"""Offline registry round trip through Chromium, the desktop bridge and an encrypted local workspace."""
import shutil
import tempfile
from pathlib import Path

from playwright.sync_api import expect, sync_playwright
from roster_ui import group_chat_ui
from desktop import connect, shots


def check(context, home, first):
    page, process, errors = connect(context, home)
    page.set_default_timeout(12000)
    find = page.locator
    ledger = find(".registry")
    rows = ledger.locator(".ledger tbody tr")
    flags = ledger.locator(".flag")
    dialog = find("dialog[open]").last

    def click(name, scope=ledger):
        scope.get_by_role("button", name=name, exact=True).click()

    def upload(path):
        ledger.locator(".source input[type=file]").set_input_files(path)

    def verify_customer():
        find('[data-tab="home"]').click()
        expect(find(".metrics strong").first).to_have_text("1")
        find('[data-tab="chat"]').click()
        expect(find(".identity h2")).to_have_text("同号客户")
        expect(find(".details dl")).to_contain_text("成都")
        click("查看主档", find(".details"))
        expect(dialog).to_contain_text("0980001234")
        click("返回来源", dialog)
        find('[data-tab="phone"]').click()

    try:
        password = "test-phones-123"
        find("input[name=password]").fill(password)
        if first:
            find("input[name=confirm]").fill(password)
        click("创建并进入" if first else "解锁并进入", page)
        if first:
            group_chat_ui(page, "同号客户", "0980001234", city="成都")
            expect(find(".identity h2")).to_have_text("同号客户")
        find('[data-tab="phone"]').click()
        if first:
            click("批量导入")
            ledger.get_by_label("号码清单").fill("多开手机1     多开手机2\n001 098 000 1234 助理 甲     A02 +91 91000 56789 客服 乙")
            expect(flags).to_have_text(["新增", "新增"])
            expect(ledger.locator(".phone-text")).to_have_text(["098 000 1234", "+91 91000 56789"])
            source = Path(home) / "设备清单.csv"
            source.write_text("多开手机1,,,,设备2,,,\n001,0980001234,助理,甲,A02,15-12-2026,客服,乙", encoding="gb18030")
            upload(source)
            click("替换预览", dialog)
            expect(flags).to_have_text(["新增", "异常"])
            click("修正", ledger.locator(".preview tr.warning"))
            dialog.get_by_label("手机号码").fill("+91 91000 56789")
            click("修正并重新识别", dialog)
            expect(flags).to_have_text(["新增", "新增"])
            expect(ledger.locator(".phone-text small")).to_have_text(["原文 · 第 2 行"]*2)
            if shots: page.screenshot(path=shots / "number-preview.png")
            click("确认导入 2 条")
            expect(rows).to_have_count(2)
            expect(rows.filter(has_text="设备2")).to_contain_text("A02")
            ledger.get_by_label("选择本页").check()
            click("批量编辑")
            dialog.get_by_label("接码渠道").fill("测试渠道")
            dialog.get_by_label("备注").fill("=原文")
            click("确认编辑 2 条", dialog)
            expect(rows.filter(has_text="测试渠道")).to_have_count(2)
            for fmt in ("xlsx", "csv", "json", "vcf"):
                with page.expect_download() as download:
                    ledger.get_by_label("导出当前筛选的号码").select_option(fmt)
                path = Path(home) / ("回导." + fmt)
                download.value.save_as(path)
                click("批量导入")
                click("清空")
                expect(flags).to_have_count(0)
                upload(path)
                expect(flags).to_have_text(["重复", "重复"])
                expect(ledger.locator(".preview tr").filter(has_text="=原文")).to_have_count(2)
                ledger.locator(".subnav button").first.click()
            click("批量导入")
            ledger.get_by_label("号码清单").fill("设备3\n003 098-000-1234 客服")
            expect(flags).to_have_text(["冲突"])
            expect(ledger.locator(".preview footer button")).to_be_disabled()
            ledger.get_by_label("从 多开手机1 转移").check()
            click("确认导入 1 条")
            expect(rows.filter(has_text="设备3")).to_contain_text("0980001234")
            verify_customer()
            ledger.get_by_label("手机位置", exact=True).select_option("设备3")
            expect(rows).to_have_count(1)
            ledger.get_by_label("选择本页").check()
            click("批量删除")
            click("确认删除 1 条", dialog)
            expect(rows).to_have_count(0)
            click("重置筛选")
            expect(rows).to_have_count(1)
            click("新增手机号")
            dialog.get_by_label("手机号码").fill("098（000）-1234")
            click("保存", dialog)
            expect(rows).to_have_count(2)
            click("撤销删除")
            expect(dialog).to_contain_text("原号码已重新登记")
            expect(dialog.get_by_role("button", name="确认撤销")).to_be_disabled()
            click("取消", dialog)
            click("删除", rows.filter(has_text="098（000）-1234"))
            click("确认删除", dialog)
            expect(rows).to_have_count(1)
            verify_customer()
        else:
            expect(rows).to_have_count(1)
            click("撤销删除")
            click("确认撤销")
            expect(rows).to_have_count(2)
            click("撤销导入")
            click("确认撤销")
            expect(rows.filter(has_text="多开手机1")).to_contain_text("测试渠道")
            click("撤销编辑")
            click("确认撤销")
            expect(rows.filter(has_text="多开手机1")).to_contain_text("甲")
            expect(rows.filter(has_text="设备2")).to_contain_text("乙")
            click("撤销导入")
            click("确认撤销")
            expect(rows).to_have_count(0)
            verify_customer()
        assert not errors, errors
    except Exception:
        print(errors, find("body").inner_text()[-800:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        context = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
        check(context, home, True)
        check(context, home, False)
        browser.close()
        print("Registry import, correction, round trips, transfer, restart, undo and CRM isolation passed")
