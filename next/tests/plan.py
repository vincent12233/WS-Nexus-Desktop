"""Private history before a group join, evidence review, selected follow-up tasks and restart."""
import shutil
import tempfile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def check(context, home, first):
    page, process, errors = connect(context, home)
    page.set_default_timeout(14000)
    find = page.locator
    dialog = find("dialog[open]")
    tasks = find("[data-screen=tasks]")
    plan = find(".as-plan")

    def click(name, scope=page):
        scope.get_by_role("button", name=name, exact=True).click()

    def open_module(key):
        click("更多模块")
        find("[data-launch="+key+"]").click()
        return find("[data-screen="+key+"]")

    try:
        find("input[name=password]").fill("synthetic-only")
        if first:
            find("input[name=confirm]").fill("synthetic-only")
        click("创建并进入" if first else "解锁并进入")
        if first:
            enrich = open_module("enrich")
            click("导入私聊", enrich)
            click("登记普通助理", enrich)
            accounts = find("[data-screen=accounts]")
            click("新增账号", accounts)
            dialog.get_by_label("用途").select_option("assistant")
            dialog.get_by_label("独立账号编号").fill("P")
            dialog.get_by_label("绑定名称").fill("合成账号")
            dialog.get_by_label("授权接收范围").select_option("all")
            click("登记本机绑定", dialog)
            expect(dialog).to_have_count(0)
            find("[data-tab=enrich]").click()
            click("开启私聊归档", enrich)
            dialog.get_by_label("允许导入一对一聊天记录").check()
            click("保存设置", dialog)
            expect(dialog).to_have_count(0)
            enrich.get_by_label("对方号码").fill("0962000010")
            expect(enrich.get_by_label("对方号码")).to_have_value("0962000010")
            enrich.locator("textarea").fill(
                "2026-01-01 09:15,回复,question,How long have you been investing?\n"
                "2026-01-01 09:16,来信,answer,3 saal")
            click("预览归档", enrich)
            enrich.get_by_label("我已确认这是助理").check()
            click("保存 2 条", enrich)
            expect(enrich.locator("textarea")).to_have_value("")
            click("待关联", enrich)
            expect(enrich.locator("tbody tr")).to_have_count(2)
            groups = open_module("groups")
            click("登记群组", groups)
            dialog.locator("[name=name]").fill("合成群")
            dialog.locator("[name=externalId]").fill("synthetic-plan")
            click("保存", dialog)
            click("录入名册", groups)
            dialog.locator("textarea").fill("0962000010,客户甲\n0962000011,客户乙\n0962000012,客户丙")
            click("预览", dialog)
            expect(dialog).to_contain_text("新建档案 3")
            click("确认写入 3 行", dialog)
            expect(dialog).to_have_count(0)
            expect(groups.locator("tbody")).to_contain_text("客户甲")
            find("[data-tab=enrich]").click()
            expect(enrich).to_contain_text("暂无等待关联")
            click("归档记录", enrich)
            expect(enrich.get_by_role("button", name="打开会话")).to_have_count(2)
            enrich.locator(".module-tabs button").first.click()
            click("检查私聊问答", enrich)
            click("核对", enrich)
            expect(dialog).to_contain_text("How long have you been investing?")
            expect(dialog).to_contain_text("3 saal")
            click("采纳并更新", dialog)
            click("审核历史", enrich)
            click("查看", enrich)
            expect(dialog).to_contain_text("3 年")
            click("拟定跟进建议", dialog)
            assistant = find("[data-screen=assistant]")
            expect(assistant.get_by_label("数据范围")).to_have_value("当前客户")
            click("安排客户回访", assistant)
            click("生成跟进建议", assistant)
            expect(plan.locator(".as-person")).to_have_count(1)
            expect(plan).to_contain_text("客户甲")
            assistant.get_by_label("数据范围").select_option(label="全部在档")
            click("明天核对待补资料", assistant)
            click("生成跟进建议", assistant)
            expect(plan.locator(".as-person")).to_have_count(3)
            expect(plan.get_by_role("button", name="核对跟进任务（0）")).to_be_disabled()
            for name in ["客户甲", "客户乙"]:
                plan.get_by_label("选择 "+name).check()
            if shots: page.screenshot(path=shots / "profile-plan.png")
            click("核对跟进任务（2）", plan)
            expect(dialog).to_contain_text("审核助手跟进建议")
            expect(dialog).not_to_contain_text("客户丙")
            dialog.get_by_label("任务名称").fill("合成资料回访")
            dialog.get_by_label("负责人").fill("本机负责人")
            click("预览任务", dialog)
            click("确认新增 2 项任务", dialog)
            expect(tasks.locator("tbody tr")).to_have_count(2)
            expect(tasks.locator("tbody")).to_contain_text("合成资料回访")
            find("[data-tab=assistant]").click()
        else:
            assistant = open_module("assistant")
            click("查看跟进建议", assistant)
        expect(plan).to_contain_text("已创建 2 项")
        expect(plan.get_by_label("选择 客户丙")).to_be_enabled()
        plan.get_by_role("button", name="查看原任务").first.click()
        expect(tasks.locator("tbody tr")).to_have_count(1)
        expect(tasks.locator("tbody")).to_contain_text("合成资料回访")
        if first:
            click("完成", tasks)
            dialog.get_by_label("实际跟进结果", exact=True).fill("已核对原始问答")
            click("完成任务", dialog)
        expect(tasks.locator("tbody")).to_contain_text("已完成")
        tasks.get_by_role("button", name="助手建议 #").click()
        expect(plan).to_contain_text("已完成")
        expect(plan).to_contain_text("已核对原始问答")
        expect(plan).to_contain_text("已创建 2 项")
        expect(plan.get_by_role("checkbox", name="选择 客户甲")).to_have_count(0)
        assert not errors, errors
    except Exception:
        print(errors, find("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        browser_context = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
        check(browser_context, home, True)
        check(browser_context, home, False)
        browser.close()
        print("Pending history, group registration, evidence and reviewed follow-up tasks passed.")
