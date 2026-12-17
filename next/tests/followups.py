"""Offline task and visit regression against two successive .NET processes."""
import datetime
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright
from roster_ui import group_chat_ui

from desktop import connect, shots


PASSWORD = "local-synthetic-followup-812"
PHONES = ["0900011121", "0900011122", "0900011123"]
TITLE = "核对客户来访安排"
TODAY = datetime.date.today()
TOMORROW = (TODAY + datetime.timedelta(days=1)).isoformat()


def run(context, directory, restart=False):
    page, process, errors = connect(context, directory)
    page.set_default_timeout(15000)
    dialog = page.locator("dialog[open]")
    customers = page.locator('[data-screen="customers"]')
    tasks = page.locator('[data-screen="tasks"]')
    rows = tasks.locator(".module-table tbody tr")
    home = page.locator('[data-screen="home"]')

    def click(label, scope=page):
        scope.get_by_role("button", name=label, exact=True).click()

    def field(label):
        return dialog.get_by_label(label, exact=True)

    def navigate(key):
        page.locator(f'[data-page="{key}"]').click()

    def preview():
        navigate("customers")
        expect(customers.locator(".crm-name")).to_have_count(3)
        customers.get_by_label("选择本页").check()
        click("安排跟进", customers)
        expect(dialog.locator("tbody tr")).to_have_count(3)
        field("任务名称").fill(TITLE)
        field("负责人").fill("测试负责人")
        field("优先级").select_option("高")
        click("预览任务", dialog)

    def check_workbench():
        navigate("home")
        agenda = home.locator(".agenda-days button")
        for index, count in [(0, 0), (1, 1), (2, 1), (4, 1)]:
            expect(agenda.nth(index).locator("strong")).to_have_text(str(count))
        expect(home.locator(".desk-visit")).to_contain_text("近七日回访 2")
        agenda.nth(2).click()
        expect(rows).to_have_count(1)
        expect(rows.first).to_contain_text(PHONES[0])
        expect(rows.first).to_contain_text("约好明日再确认")
        rows.first.locator(".bz-person").click()
        expect(dialog).to_contain_text(TOMORROW)
        expect(dialog).to_contain_text("待跟进")
        click("时间线", dialog)
        dialog.get_by_label("时间线来源").select_option("跟进")
        history = dialog.locator(".crm-history")
        expect(history).to_contain_text("登记回访")
        expect(history).to_contain_text("约好明日再确认")
        expect(history).not_to_contain_text("完成跟进")
        click("返回来源", dialog)
        expect(rows).to_have_count(1)
        click("全部任务", tasks)
        expect(rows).to_have_count(4)
        expect(rows.filter(has_text="已完成")).to_have_count(1)
        expect(rows.filter(has_text="测试负责人")).to_have_count(4)
        click("今日", tasks)
        expect(rows).to_have_count(1)
        expect(rows.first).to_contain_text("下次复查资料")
        click("回访记录", tasks)
        expect(rows).to_have_count(2)
        expect(rows.filter(has_text="确认收到资料")).to_have_count(1)
        expect(rows.filter(has_text="约好明日再确认")).to_have_count(1)

    try:
        page.locator(".entry input[name=password]").fill(PASSWORD)
        if restart:
            click("解锁并进入")
            check_workbench()
            assert not errors, errors
            return
        page.locator(".entry input[name=confirm]").fill(PASSWORD)
        click("创建并进入")
        for phone in PHONES:
            group_chat_ui(page, "同名客户", phone)

        # Replay the same bridge request. Only the first human confirmation
        # should commit. No database files or session credentials leave this page.
        page.evaluate("""() => {
          const send = window.chrome.webview.postMessage
          window.chrome.webview.postMessage = request => {
            if (request.action === 'business.planApply') window.lastPlan = structuredClone(request)
            send(request)
          }
        }""")
        preview()
        expect(dialog).to_contain_text("新增 3 项")
        click("取消", dialog)
        expect(tasks.locator(".bz-summary")).to_contain_text("0 条记录")
        preview()
        if shots: page.screenshot(path=shots / "task-plan.png")
        click("确认新增 3 项任务", dialog)
        expect(rows).to_have_count(3)
        expect(rows.filter(has_text="测试负责人")).to_have_count(3)
        assert "error" in page.evaluate("() => window.dispatch(window.lastPlan)")
        preview()
        expect(dialog).to_contain_text("新增 0 项 · 未变 3 人")
        click("查看已有任务", dialog)
        expect(rows).to_have_count(3)

        # A failed date change must not write even one visit.
        first = rows.filter(has_text=PHONES[0])
        click("回访", first)
        field("实际跟进结果").fill("约好明日再确认")
        field("回访后").select_option("完成")
        field("下次任务（可选）").fill("切换回改期后不能创建")
        field("回访后").select_option("回访改期")
        expect(field("实际跟进结果")).to_have_value("约好明日再确认")
        field("新跟进日期").fill(TODAY.isoformat())
        click("登记并改期", dialog)
        expect(dialog.get_by_role("alert")).to_contain_text("不同的跟进日期")
        click("明天", dialog)
        click("登记并改期", dialog)
        expect(first).to_contain_text(TOMORROW)
        expect(first).to_contain_text("约好明日再确认")
        click("任务历程", first)
        expect(dialog).to_contain_text("回访后改期")
        click("关闭", dialog)

        click("今日", tasks)
        expect(rows).to_have_count(2)
        tasks.get_by_label("选择本页").check()
        click("批量改期 · 2", tasks)
        expect(dialog).to_contain_text(PHONES[1])
        expect(dialog).to_contain_text(PHONES[2])
        click("三天后", dialog)
        click("确认保存", dialog)
        expect(tasks.locator(".empty")).to_contain_text("没有匹配")
        click("七天内", tasks)
        expect(rows).to_have_count(3)
        click("完成", rows.filter(has_text=PHONES[1]))
        field("实际跟进结果").fill("确认收到资料")
        field("下次任务（可选）").fill("下次复查资料")
        click("今天", dialog)
        click("完成任务", dialog)
        expect(rows).to_have_count(2)
        check_workbench()
        # Start without customer-center selection and verify the direct picker
        # rejects adding one person twice while accepting a same-name peer.
        click("批量安排", tasks)
        for attempt, index in enumerate((0, 0, 1)):
            field("搜索姓名或号码加入名单").fill(PHONES[index])
            dialog.locator(".picker-results button").filter(has_text=PHONES[index]).click()
            if attempt == 1:
                expect(dialog.get_by_role("alert")).to_contain_text("已在本次名单")
            expect(dialog.locator("tbody tr")).to_have_count(index + 1)
        click("取消", dialog)
        assert not errors, errors
    except Exception:
        print("UI errors", errors)
        print(page.locator("body").inner_text()[-1300:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temporary, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=shutil.which("chromium"))
        try:
            context = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
            run(context, temporary)
            run(context, temporary, restart=True)
        finally:
            browser.close()
    print("Follow-up planning, replay, rescheduling, visits and encrypted restart passed")
