"""Actual 10,000-row CSV, encrypted reload and scoped registry undo, with synthetic data only."""
import csv
import shutil
import tempfile
from pathlib import Path

from playwright.sync_api import expect, sync_playwright
from capture import workspace
from desktop import connect, shots


def check_filling_empty_slot():
    with tempfile.TemporaryDirectory() as home, workspace(home, create=True) as call:
        slot = dict(device="设备1", slot="001")
        original = call("registry.save", row=slot)
        local = dict(slot, phone="9876543210")
        abroad = dict(phone="+91 98765-43210")
        other = dict(phone="1236543210")
        for rows, status in [([abroad, other, local], "更新"), ([local, abroad], "新增")]:
            first, *rest = call("registry.preview", rows=rows)["rows"]
            assert "相同尾号" not in first["reason"]
            assert rest[-1]["status"] == status and all("相同尾号" in r["reason"] for r in rest)

        existing = call("registry.save", row=abroad)
        plan = call("registry.preview", rows=[local])
        line, = plan["rows"]
        assert line["status"] == "更新" and "相同尾号" in line["reason"]
        assert "号码 未填 → 9876543210" in line["reason"]
        batch = call("registry.import", **plan)
        assert batch["count"] == batch["summary"]["updated"] == 1
        assert {r["phone"] for r in call("registry.list")["rows"]} == {local["phone"], abroad["phone"]}
        call("registry.undo", batchId=batch["batchId"])
        assert call("registry.list")["rows"] == [existing, original]


def check(context, home, first):
    page, process, errors = connect(context, home)
    page.set_default_timeout(30000)
    ledger = page.locator(".registry")
    dialog = ledger.locator("dialog[open]")
    totals = ledger.locator(".subnav span")

    def click(name, scope=ledger):
        scope.get_by_role("button", name=name, exact=True).click()

    def snap(name):
        if shots:
            page.mouse.move(1, 1)
            page.evaluate("document.fonts.ready")
            page.screenshot(path=shots / (name + ".png"))

    try:
        password = "local-test-123"
        page.locator("input[name=password]").fill(password)
        if first:
            page.locator("input[name=confirm]").fill(password)
        click("创建并进入" if first else "解锁并进入", page)
        page.locator("[data-tab=phone]").click()
        if first:
            click("批量导入")
            file = Path(home) / "设备一清单.csv"
            with file.open("w", encoding="utf-8-sig", newline="") as stream:
                writer = csv.writer(stream)
                writer.writerow(["设备", "编号", "手机号", "角色"])
                writer.writerows(("设备1", f"{i:05}", f"09876{i:05}", "助理") for i in range(9997))
                writer.writerows([["设备1", "00000", "0987600000", ""],
                                  ["设备2", "007", "0987600000", ""], ["设备1", "008", "2026-12-15", ""]])
            ledger.locator(".source input[type=file]").set_input_files(file)
            ledger.get_by_label("页码").fill("100")
            click("跳转")
            expect(ledger.locator(".flag").last).to_have_text("异常")
            click("确认导入 9997 条")
            expect(totals).to_have_text("9997", timeout=30000)
            receipt = ledger.locator(".number-receipt")
            expect(receipt).to_contain_text("设备一清单.csv")
            expect(receipt).to_contain_text("跳过 3 条")
            snap("phone-import-result")
            with page.expect_download() as download:
                click("导出跳过明细")
            with download.value.path().open(encoding="utf-8-sig") as stream:
                issues = list(csv.DictReader(stream))
            assert {r["来源"] for r in issues} == {file.name}
            assert [r["状态"] for r in issues] == ["重复", "冲突", "异常"]
            assert [r["清单行号"] for r in issues] == ["9999", "10000", "10001"]
            click("批量导入")
            ledger.get_by_label("号码清单").fill("设备1\n00000 0987600000 客服\n00002 0987600002 监控\n设备3\n002 0987600001 客服")
            expect(ledger.locator(".flag")).to_have_text(["更新", "更新", "冲突"])
            ledger.get_by_label("更新资料").last.uncheck()
            ledger.get_by_label("从 设备1 转移").check()
            click("确认导入 2 条")
            expect(receipt).to_contain_text("转移 1")
            expect(receipt).to_contain_text("取消更新 1")
            with page.expect_download() as download:
                click("导出跳过明细")
            with download.value.path().open(encoding="utf-8-sig") as stream:
                issues = list(csv.DictReader(stream))
            assert len(issues) == 1 and issues[0]["手机号码"] == "0987600002"
        else:
            expect(totals).to_have_text("9997")
            click("批次记录")
            expect(dialog.locator("tbody tr")).to_have_count(2)
            expect(dialog.locator("tbody tr").last).to_contain_text("2 条后续变更")
            snap("phone-batches")
            click("查看明细", dialog.locator("tbody tr").last)
            expect(dialog.locator("tbody tr")).to_have_count(20)
            expect(dialog.locator("tbody tr").first).to_contain_text("0987600000")
            expect(dialog.get_by_role("button", name="确认撤销")).to_be_disabled()
            click("下一页", dialog)
            expect(dialog.locator("tbody tr").first).to_contain_text("0987600020")
            dialog.get_by_label("页码").fill("500")
            click("跳转", dialog)
            expect(dialog.locator("tbody tr").last).to_contain_text("0987609996")
            click("取消", dialog)
            click("撤销导入")
            expect(dialog.locator("tbody")).to_contain_text("设备3 → 设备1")
            expect(dialog.locator("tbody")).to_contain_text("客服 → 助理")
            snap("phone-undo-review")
            click("取消", dialog)
            click("撤销导入")
            click("确认撤销", dialog)
            expect(dialog).to_have_count(0)
            expect(ledger.get_by_role("status")).to_contain_text("已撤销")
            click("撤销导入")
            expect(dialog).to_contain_text("移除新增 9997 条")
            click("确认撤销", dialog)
            expect(totals).to_have_text("0", timeout=30000)
            click("批次记录")
            expect(dialog).to_contain_text("暂无批次记录")
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1000:])
        snap("phone-failed")
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    check_filling_empty_slot()
    expect.set_options(timeout=30000)
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        context = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
        check(context, home, True)
        check(context, home, False)
        browser.close()
        print("10,000-row registry import, exception export, batch review, encrypted restart and undo passed")
