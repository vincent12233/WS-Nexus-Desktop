"""W023. Offline, generated groups and orders in a disposable encrypted workspace."""
import shutil
import tempfile
from zipfile import ZipFile
from xml.etree import ElementTree
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def worksheet(download):
    with ZipFile(download.path()) as output:
        xml = ElementTree.fromstring(output.read("xl/worksheets/sheet1.xml"))
    return [[t.text or "" for t in row.findall(".//{*}t")] for row in xml.findall(".//{*}row")]


def run(ctx, home):
    page, proc, errors = connect(ctx, home)
    page.set_default_timeout(15000)
    expect.set_options(timeout=15000)
    dialog = page.locator("dialog[open]").last
    ledger = page.locator('[data-screen="business"]')
    reports = page.locator('.reports:visible')
    summary = reports.locator('.report-groups')
    group = summary.locator("tbody tr").filter(has_text="sample-A")
    detail = reports.locator("tbody tr")

    def click(text, scope=page):
        scope.get_by_role("button", name=text, exact=True).click()

    def launch(name):
        click("更多模块")
        page.locator("[data-launch="+name+"]").click()

    def snap(name):
        if shots:
            page.mouse.move(0, 0)
            page.evaluate("document.fonts.ready")
            page.screenshot(path=shots / (name+".png"))

    try:
        page.locator("input[name=password]").fill("fake-groups-9038")
        page.locator("input[name=confirm]").fill("fake-groups-9038")
        click("创建并进入")
        page.locator('nav [data-page=groups]').click()
        click("导入群表")
        dialog.get_by_label("群组资料").fill(
            "群标识,群名称,建档渠道,姓名,号码,成员标识,观察时间\n"
            "sample-A,研习社,门店,合成甲,0980001234,A,2025-04-01 09:00\n"
            "sample-B,研习社,转介,合成甲,0980001234,A,2025-04-01 10:00\n"
            "sample-A,研习社,门店,合成乙,0980001235,B,2025-04-01 09:10\n"
            "sample-B,研习社,转介,合成乙,0980001235,B,2025-04-01 09:10\n"
            "sample-A,研习社,门店,待核验,,C,2025-04-01 09:30")
        click("预览", dialog)
        expect(dialog).to_contain_text("待核对 1")
        click("确认写入 5 行", dialog)
        expect(dialog).not_to_be_visible()
        launch("business")
        click("导入", ledger)
        dialog.locator("textarea").fill(
            "类型,号码,日期,名称,状态,币种,申报金额,流水号,业务编号\n"
            "报名,0980001234,2025-04-02,春季班,待确认,,,,R101\n"
            "开户,0980001234,2025-04-02,样例平台,已开户,,,,X123\n"
            "入金,0980001234,2025-04-03,首笔,待核实,USD,11.30,TX01,D101\n"
            "入金,0980001234,2025-04-04,第二笔,待核实,USD,50,TX02,D102\n"
            "入金,0980001235,2025-04-05,归属并列,待核实,INR,200,TX03,D103\n"
            "入金,0980001235,2025-04-05,待复核,待核实,INR,600,TX04,D104")
        click("预览", dialog)
        expect(dialog).to_contain_text("可导入 6 条")
        click("只导入有效记录", dialog)
        for title, amount in (("首笔", "11.30"), ("第二笔", "50"), ("归属并列", "200")):
            click("审核", ledger.locator("tbody tr").filter(has_text=title))
            dialog.get_by_label("核实金额", exact=True).fill(amount)
            click("确认保存", dialog)
            expect(dialog).not_to_be_visible()
        launch("analytics")
        click("群组入金明细", reports)
        expect(reports.locator(".report-metrics strong").first).to_have_text("2")
        click("排除名单", reports)
        click("批量排除")
        dialog.get_by_label("每行一个号码").fill("0980001234")
        click("预览", dialog)
        click("确认写入", dialog)
        expect(dialog).not_to_be_visible()
        page.keyboard.press("Alt+ArrowLeft")
        expect(reports.locator(".report-metrics strong").first).to_have_text("1")
        expect(summary.locator("tfoot")).to_contain_text("INR 200.00")
        expect(summary.locator("tfoot")).not_to_contain_text("USD")
        with page.expect_download() as filtered:
            click("导出全部结果", reports)
        assert all("USD" not in value for row in worksheet(filtered.value) for value in row)
        click("排除名单", reports)
        click("解除", page.locator(".grp:visible tbody tr").filter(has_text="0980001234"))
        expect(page.locator(".grp:visible tbody tr")).to_have_count(0)
        page.keyboard.press("Alt+ArrowLeft")
        expect(summary.locator("tbody tr")).to_have_count(3)
        expect(group).to_contain_text("USD 61.30")
        expect(summary.locator("tfoot")).to_contain_text("INR 200.00")
        group.locator('.tier').click()
        dialog.get_by_label("梯队名称").fill("一梯队")
        click("保存", dialog)
        expect(group).to_contain_text("一梯队")
        snap('group-deposits')
        click("更多筛选", reports)
        dialog.get_by_label("群组梯队").fill("一梯队")
        click("应用", dialog)
        expect(summary.locator("tbody tr")).to_have_count(1)
        group.get_by_role("button", name="报名 1 人").click()
        detail.get_by_role("button", name="核对回表").click()
        expect(dialog).to_contain_text("R101")
        dialog.get_by_label("回表日期").fill("2025-04-06")
        click("确认保存", dialog)
        expect(reports).to_be_visible()
        click("返回群组入金明细", reports)
        group.get_by_role("button", name="回表 1 人").click()
        expect(detail).to_contain_text("2025-04-06")
        click("合成甲", detail)
        click("返回来源", dialog)
        expect(detail).to_contain_text("2025-04-06")
        click("返回群组入金明细", reports)
        with page.expect_download() as event:
            click("导出全部结果", reports)
        rows = worksheet(event.value)
        assert len(rows)==3 and "一梯队" in rows[1] and rows[-1][-1]=="61.30", rows
        click("重置", reports)
        click("USD 61.30", summary.locator("tfoot"))
        expect(detail).to_have_count(2)
        expect(reports.locator('tbody')).to_contain_text("D102")
        snap('group-deposit-orders')
        with page.expect_download() as event:
            click("导出全部结果", reports)
        orders=worksheet(event.value)
        assert {r[-1] for r in orders[1:]}=={"D101","D102"}
        detail.first.locator("button").filter(has_text="#").click()
        expect(dialog).to_contain_text("D102")
        click("取消", dialog)
        page.keyboard.press("Alt+ArrowLeft")
        expect(detail).to_have_count(2)
        click("返回群组入金明细", reports)
        click("核对原因", summary)
        expect(detail).to_contain_text("多个群首次记录时间相同")
        click("返回群组入金明细", reports)
        reports.get_by_label("查找群组").fill("sample-A")
        click("查群", reports)
        expect(summary.locator("tbody tr")).to_have_count(1)
        group.get_by_role("button", name="待核对成员 1 条").click()
        expect(detail).to_contain_text("待核验")
        click("前往核对", reports)
        expect(page.locator(".grp-main")).to_contain_text("待核验")
        assert not errors,errors
        print("W023 · Same names, tiers, attribution, returns, orders, identity queues and both XLSX exports passed")
    except Exception:
        print(page.locator("body").inner_text()[-1500:], errors)
        snap("group-deposit-error")
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser=pw.chromium.launch(executable_path=shutil.which('chromium'))
        run(browser.new_context(offline=True,viewport={"width":1440,"height":900}),home)
        browser.close()
