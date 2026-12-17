"""Offline ledger, evidence, CRM and task round trips through the desktop bridge.

Run after building next/ui and next/Bridge in Release. Uses a disposable Linux
home, a real SQLCipher database and synthetic data. No accounts are connected.
"""
import csv
import datetime
import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

from playwright.sync_api import expect, sync_playwright
from roster_ui import group_chat_ui


ROOT = Path(__file__).resolve().parents[1]
HTML = ROOT / "ui/dist/WS-Nexus.html"
BRIDGE = ROOT / "Bridge/bin/Release/net10.0/Nexus.Bridge.dll"
PASSWORD = "synthetic-ledger-A812"
NAME = "测试客户"
PHONE = "0980001234"
EVIDENCE = "我目前在上海，希望参加说明会。"


def run(page, temporary):
    process = subprocess.Popen(
        ["dotnet", str(BRIDGE)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
        cwd=temporary, env={**os.environ, "HOME": temporary, "XDG_DATA_HOME": temporary},
        encoding="utf-8",
    )
    errors = []

    def dispatch(request):
        print(json.dumps(request), file=process.stdin, flush=True)
        return json.loads(process.stdout.readline())

    def click(name, within=page):
        within.get_by_role("button", name=name, exact=True).click()

    def save():
        click("确认保存", dialog)

    def field(label):
        return dialog.get_by_label(label, exact=True)

    page.expose_function("dispatch", dispatch)
    page.on("pageerror", lambda error: errors.append(str(error)))
    page.on("request", lambda req: errors.append(req.url[:80]) if req.url.startswith(("http:", "https:")) else None)
    page.set_default_timeout(9000)
    page.evaluate("""() => {
        let receive
        window.chrome.webview = {
            addEventListener: (name, callback) => { receive = callback },
            postMessage: request => window.dispatch(request).then(data => receive({data}))
        }
    }""")
    dialog = page.locator("dialog[open]")
    ledger = page.locator('[data-screen="business"]')
    tasks = page.locator('[data-screen="tasks"]')
    chat = page.locator('[data-screen="chat"]')
    customer_row = page.locator('[data-screen="customers"] .crm-name').filter(has_text=NAME)
    ledger_rows = ledger.locator("tbody tr")
    task_rows = tasks.locator("tbody tr")

    try:
        page.set_content(HTML.read_text(encoding="utf-8"))
        page.locator("input[name=password]").fill(PASSWORD)
        page.locator("input[name=confirm]").fill(PASSWORD)
        click("创建并进入")
        group_chat_ui(page, NAME, PHONE, account="B", channel="临时验证组", city="广州")
        expect(chat.locator(".identity h2")).to_have_text(NAME)

        # The same incoming message can be profile evidence and business evidence.
        # Confirming a profile change must never record a registration or deposit.
        click("记录来信", chat)
        chat.locator(".compose textarea").fill(EVIDENCE)
        click("保存来信", chat)
        click("标记资料", chat)
        page.get_by_label("建议值").fill("上海")
        click("加入核对")
        click("确认更新", chat)
        expect(chat.locator(".details dl")).to_contain_text("上海")
        message = chat.locator(".message").filter(has_text=EVIDENCE)
        message.hover()
        click("消息操作", message)
        click("标记业务自述", dialog)
        expect(dialog.locator('input[type=radio]')).to_be_checked()
        dialog.locator("select").select_option("报名")
        save()
        expect(ledger_rows).to_have_count(1)
        expect(ledger_rows.first).to_contain_text(EVIDENCE)
        click("报名", ledger)
        expect(ledger.locator(".empty")).to_contain_text("没有匹配")
        click("业务自述", ledger)
        click("核实登记", ledger)
        field("业务名称").fill("六月说明会")
        save()
        click("原单 #1", ledger)
        expect(ledger_rows.first).to_contain_text("待确认")
        click("原单历程", ledger)
        expect(dialog).to_contain_text(EVIDENCE)
        click("查看会话", dialog)
        expect(chat.locator(".messages")).to_contain_text(EVIDENCE)
        expect(chat.locator(".sender")).to_have_text("助理 B")

        # Create a deposit from a customer, then verify the independent amount.
        page.locator('[data-page="customers"]').click()
        customer_row.click()
        click("入金", dialog)
        click("进入入金登记", dialog)
        click("新增登记", ledger)
        field("业务名称").fill("模拟测试款")
        field("申报金额").fill("100.00")
        field("币种").fill("inr")
        save()
        expect(ledger_rows.first).to_contain_text("待核实")
        expect(ledger.locator(".bz-summary")).not_to_contain_text("已核实")
        click("审核", ledger)
        field("核实金额").fill("90.50")
        save()
        expect(dialog.get_by_role("alert")).to_contain_text("凭证")
        field("流水号").fill("DEMO-LEDGER-001")
        save()
        expect(dialog.get_by_role("alert")).to_contain_text("差异原因")
        field("原因").fill("测试手续费")
        save()
        expect(ledger.locator(".bz-summary")).to_contain_text("INR 90.50")
        expect(ledger_rows).to_have_count(1)
        with page.expect_download() as info:
            click("导出结果", ledger)
        with info.value.path().open(newline="", encoding="utf-8-sig") as handle:
            exported = list(csv.DictReader(handle))
        assert len(exported) == 1
        assert (exported[0]["申报金额"], exported[0]["核实金额"], exported[0]["币种"]) == ("100.00", "90.50", "INR")

        # Follow-up, actual visit and next task share the originating entry.
        click("建任务", ledger)
        field("任务名称").fill("复核测试款")
        save()
        expect(dialog).to_have_count(0)
        click("本单待办", ledger)
        expect(task_rows).to_have_count(1)
        expect(task_rows.first).to_contain_text("复核测试款")
        click("完成", tasks)
        field("实际跟进结果").fill("已核对，资料齐全")
        field("下次任务（可选）").fill("复查到账")
        click("明天", dialog)
        click("完成任务", dialog)
        expect(task_rows).to_have_count(2)
        expect(task_rows.filter(has_text="复核测试款")).to_contain_text("已完成")
        expect(task_rows.filter(has_text="复查到账")).to_contain_text("待跟进")
        click("返回来源")
        expect(ledger_rows).to_have_count(1)
        expect(ledger_rows.first).to_contain_text("模拟测试款")
        click("原单历程", ledger)
        expect(dialog).to_contain_text("已核对，资料齐全")
        click("关闭", dialog)
        ledger.locator(".bz-person").click()
        click("入金", dialog)
        expect(dialog).to_contain_text("INR 90.50")
        click("跟进", dialog)
        expect(dialog).to_contain_text("复查到账")
        click("关闭", dialog)

        # Exercise CSV preview/expansion, row conflicts, apply and snapshot undo.
        page.locator('[data-tab="business"]').click()
        click("跟票", ledger)
        click("导入", ledger)
        today = datetime.date.today().isoformat()
        dialog.locator("textarea").fill(
            "姓名,号码,名称,日期,方向\n"
            f"{NAME},{PHONE},产品甲、产品乙,{today},买入\n"
            f"{NAME},{PHONE},产品甲,{today},买入\n"
            f"不匹配,99999,产品丙,{today},买入"
        )
        click("预览", dialog)
        expect(dialog).to_contain_text("可导入 2 条 · 异常 2 条")
        click("只导入有效记录", dialog)
        expect(ledger_rows).to_have_count(2)
        ledger.get_by_label("选择本页").check()
        click("批量编辑 · 2", ledger)
        dialog.locator("select").select_option("卖出")
        click("预览", dialog)
        click("确认更新", dialog)
        expect(ledger_rows.filter(has_text="卖出")).to_have_count(2)
        click("撤销批次 #2", ledger)
        save()
        expect(ledger_rows.filter(has_text="买入")).to_have_count(2)
        page.locator('[data-tab="tasks"]').click()
        click("回访记录", tasks)
        expect(task_rows).to_have_count(1)
        expect(task_rows.first).to_contain_text("已核对，资料齐全")
        click("阶段看板", tasks)
        tasks.locator(".bz-lane article").filter(has_text=NAME).locator("select").select_option("持续跟进")
        lane = tasks.locator(".bz-lane").filter(has=page.locator("h3").filter(has_text="持续跟进"))
        expect(lane.locator("article")).to_contain_text(NAME)
        click("七天内", tasks)
        expect(task_rows.first).to_contain_text("复查到账")
        click("改期", tasks)
        click("今天", dialog)
        save()
        expect(tasks.locator(".empty")).to_contain_text("没有匹配")
        click("今日", tasks)
        expect(task_rows.first).to_contain_text("复查到账")
        click("已到期", tasks)
        expect(task_rows).to_have_count(1)
        expect(task_rows.first).to_contain_text("复查到账")
        click("已完成", tasks)
        click("重开", tasks)
        click("重开", dialog)
        expect(tasks.locator(".empty")).to_contain_text("没有匹配")
        click("待跟进", tasks)
        expect(task_rows).to_have_count(2)
        # In a narrow pane the details card becomes a drawer. Returning from
        # the filtered task list must restore the original assistant and chat.
        page.set_viewport_size({"width": 820, "height": 720})
        page.locator('[data-tab="chat"]').click()
        click("客户资料", chat)
        click("跟进任务", chat)
        expect(task_rows).to_have_count(2)
        click("返回来源")
        if chat.get_by_role("button", name="关闭资料").is_visible():
            click("关闭资料", chat)
        expect(chat.locator(".sender")).to_have_text("助理 B")
        expect(chat.locator(".messages")).to_contain_text(EVIDENCE)

        # A synthetic third-party seat has no receiving permission. A local
        # visit links the customer to the seat without creating a new contact.
        page.set_viewport_size({"width": 1440, "height": 900})
        click("工作区设置")
        click("账号管理", dialog)
        click("新增账号")
        dialog.get_by_role("combobox", name="用途").select_option("third")
        field("独立账号编号").fill("LOCAL3")
        field("绑定名称").fill("本机测试三方")
        expect(dialog.get_by_role("combobox", name="授权接收范围")).to_have_value("none")
        click("登记本机绑定", dialog)
        expect(dialog).to_have_count(0)
        page.locator('[data-tab="tasks"]').click()
        click("三方跟进", tasks)
        click("登记回访", tasks)
        expect(dialog.get_by_label("使用三方账号跟进")).to_be_checked()
        dialog.locator("select").first.select_option("LOCAL3")
        field("实际跟进结果").fill("本机三方登记")
        save()
        expect(task_rows).to_have_count(1)
        expect(task_rows.first).to_contain_text("LOCAL3")
        click("对应会话", tasks)
        expect(chat.get_by_label("当前账号")).to_have_value("LOCAL3")
        expect(chat.get_by_placeholder("搜索联系人")).to_have_value(PHONE)

        if os.environ.get("NEXUS_LARGE_LEDGER") == "1":
            # The ordinary desktop suite stays short. Set NEXUS_LARGE_LEDGER=1
            # for a real 100,000-row CSV through the same UI, bridge and DB.
            table = Path(temporary) / "ledger.csv"
            with table.open("w", encoding="utf-8-sig", newline="") as stream:
                writer = csv.writer(stream)
                writer.writerow(["号码", "台账", "登记日期", "业务内容", "业务编号"])
                for index in range(100000):
                    writer.writerow([PHONE, "跟票", today, f"大表产品{index}", f"local-{index}"])
            page.locator('[data-tab="business"]').click()
            click("跟票", ledger)
            click("导入", ledger)
            dialog.locator('input[type=file]').set_input_files(table)
            expect(dialog).to_contain_text("100001 行", timeout=60000)
            click("预览", dialog)
            expect(dialog).to_contain_text("可导入 100000 条 · 异常 0 条", timeout=180000)
            expect(dialog.locator("tbody tr")).to_have_count(100)
            click("只导入有效记录", dialog)
            expect(dialog).to_have_count(0, timeout=180000)
            expect(ledger.locator(".bz-summary")).to_contain_text("100002 条记录", timeout=60000)
            click("撤销批次 #3", ledger)
            save()
            expect(dialog).to_have_count(0, timeout=180000)
            expect(ledger_rows.filter(has_text="买入")).to_have_count(2, timeout=60000)

        # Same name, distinct customer identities. The original registration was
        # created from message evidence above and must survive the batch and undo.
        for phone in ["0980001235", "0980001236"]:
            group_chat_ui(page, NAME, phone)
        customers = page.locator('[data-screen="customers"]')
        batch = 4 if os.environ.get("NEXUS_LARGE_LEDGER") == "1" else 3

        def preview_registration():
            page.locator('[data-page="customers"]').click()
            expect(customer_row).to_have_count(3)
            customers.get_by_label("选择本页").check()
            click("预览报名", customers)
            expect(dialog).to_contain_text("将新增 2 人 · 未变 1 人（已有报名 1 人）")
            expect(dialog.locator("tbody tr").filter(has_text=PHONE)).to_contain_text("六月说明会")
            field("业务名称").fill("七月说明会")
            field("报名渠道").fill("现场")
            click("预览变更", dialog)
            expect(dialog).to_contain_text("报名渠道 现场")
            expect(dialog).to_contain_text("七月说明会")

        preview_registration()
        if len(sys.argv)>1:
            page.screenshot(path=Path(sys.argv[1]) / "signup-preview.png")
        click("取消", dialog)
        expect(ledger_rows).to_have_count(1)
        preview_registration()
        click("确认新增 2 张待确认原单", dialog)
        expect(ledger.locator(".bz-summary")).to_contain_text(f"报名批次 #{batch}")
        expect(ledger_rows.filter(has_text="七月说明会")).to_have_count(2)
        expect(ledger_rows.filter(has_text="待确认")).to_have_count(2)
        expect(ledger.locator(".bz-summary")).to_contain_text("已确认 0 人")
        click(f"撤销批次 #{batch}", ledger)
        save()
        expect(ledger_rows).to_have_count(1)
        expect(ledger_rows.first).to_contain_text("六月说明会")

        preview_registration()
        click("确认新增 2 张待确认原单", dialog)
        expect(ledger_rows).to_have_count(2)
        signup = ledger_rows.filter(has_text="0980001235")
        click("建任务", signup)
        field("任务名称").fill("回收报名表")
        save()
        click(f"撤销批次 #{batch + 1}", ledger)
        save()
        expect(dialog.get_by_role("alert")).to_contain_text("关联任务")
        click("取消", dialog)
        click("本单待办", signup)
        expect(task_rows).to_have_count(1)
        expect(task_rows.first).to_contain_text("回收报名表")
        expect(task_rows.first).to_contain_text("0980001235")
        click("返回来源")
        click("审核", signup)
        field("回表日期").fill(today)
        save()
        expect(ledger.locator(".bz-summary")).to_contain_text("已确认 1 人")
        click("查看全部报名", ledger)
        expect(ledger_rows).to_have_count(3)
        expect(ledger_rows.filter(has_text=PHONE)).to_contain_text("六月说明会")
        click("入金", ledger)
        expect(ledger.locator(".bz-summary")).to_contain_text("INR 90.50")
        assert not errors, errors
    except Exception:
        print("Bridge / UI errors", errors)
        print(page.locator("body").inner_text()[-950:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    if not sys.platform.startswith("linux"):
        raise SystemExit("Requires an isolated Linux HOME and XDG_DATA_HOME")
    with tempfile.TemporaryDirectory() as temporary, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=shutil.which("chromium"))
        try:
            run(browser.new_page(offline=True, viewport={"width": 1440, "height": 900}), temporary)
        finally:
            browser.close()
    print("Ledger, evidence, customer, task, deposit review and batch registration journeys passed")
