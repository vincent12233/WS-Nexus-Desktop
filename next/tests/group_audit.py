"""Offline group evidence, explicit membership changes and designated-message metadata."""
import csv
import shutil
import tempfile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def check(context, home, first):
    page, proc, errors = connect(context, home)
    page.set_default_timeout(20000)
    group = page.locator(".grp:visible")
    modal = page.locator("dialog[open]").last
    table = group.locator(".grp-main tbody")
    rows = table.locator("tr")

    def click(name, scope=group):
        scope.get_by_role("button", name=name, exact=True).click()

    def download(name, scope):
        with page.expect_download() as file:
            click(name, scope)
        with file.value.path().open(encoding="utf-8-sig") as stream:
            return list(csv.DictReader(stream))

    def snap(name):
        if shots:
            page.mouse.move(1, 1)
            page.screenshot(path=shots / ("group-" + name + ".png"))

    def roster(text):
        click("录入名册")
        modal.get_by_label("群组资料").fill(text)
        modal.locator('[type=datetime-local]').fill("2026-02-03T09:00")
        click("预览", modal)
        expect(modal.locator(".grp-report")).to_be_visible()
        modal.get_by_role("button",name="确认写入 ").click()
        expect(modal).to_have_count(0)

    try:
        password = "local-only-monitor"
        page.locator('input[name=password]').fill(password)
        if first:
            page.locator('input[name=confirm]').fill(password)
        click("创建并进入" if first else "解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        if first:
            click("导入群表")
            modal.get_by_label("群组资料").fill("群标识,群名称,建档渠道\nroom-A,公开课,转介\nroom-B,公开课,活动\n,未核实,")
            click("预览", modal)
            expect(modal).to_contain_text("群组变更 2")
            problems = download("导出完整预览", modal)
            assert problems[2]["处理结果"] == "跳过" and problems[2]["来源行"] == "4"
            modal.get_by_role("button",name="确认写入 ").click()
            group.locator(".grp-links button").filter(has_text="room-A").click()
            expect(group.locator(".grp-main")).to_contain_text("room-A")
            roster("姓名,手机号,成员标识,角色\n小林,0930010001,A,管理员\n小钟,0930010002,B,成员\n待认领,,C,成员")
            expect(table).to_contain_text("缺少可靠号码")
            click("群组覆盖核对")
            expect(modal.get_by_role("button", name="同名群 2")).to_be_visible()
            expect(modal.get_by_role("button", name="未见名册 1")).to_be_visible()
            snap("coverage")
            click("身份待核对 1", modal)
            report = download("导出核对报告", modal)
            assert len(report) == 1 and report[0]["群标识"] == "room-A" and report[0]["本地在群"] == "2"
            click("定位", modal)
            click("核实身份", table)
            modal.get_by_label("已核实的号码").fill("0930010003")
            click("确认关联", modal)
            click("成员名册")
            expect(rows).to_have_count(3)
            click("指定全体成员阅读")
            modal.get_by_label("来源消息编号").fill("m-1024")
            modal.get_by_label("追踪名称").fill("集合提醒")
            modal.locator("[type=datetime-local]").fill("2026-02-04T10:00")
            modal.locator("[name=own]").check()
            click("预览目标", modal)
            expect(modal).to_contain_text("核实目标 3 人")
            snap("targets")
            click("确认追踪", modal)
            expect(group.locator(".grp-receipt")).to_contain_text("无回执 3")
            click("登记回执", rows.filter(has_text="小林"))
            modal.locator("[type=datetime-local]").fill("2026-02-04T10:45")
            click("保存", modal)
            expect(group.locator(".grp-receipt")).to_contain_text("确认已读 1")
            expect(group.locator(".grp-receipt")).to_contain_text("明确未读 未知")
            snap("receipts")
            exported = download("导出筛选结果", group)
            assert len(exported) == 3 and all(r["群标识"] == "room-A" and r["消息编号"] == "m-1024" for r in exported)
            assert [r["回执"] for r in exported] == ["已读", "未知", "未知"]
            click("返回列表")
            expect(rows).to_have_count(1)
            tracked = rows.filter(has_text="m-1024")
            click("停止", tracked)
            expect(tracked).to_contain_text("继续")
        else:
            click("指定阅读")
            click("回执明细", table)
            expect(group.locator(".grp-receipt")).to_contain_text("无回执 2")
            expect(rows.filter(has_text="小钟").get_by_role("button", name="登记回执")).to_be_disabled()
            click("成员名册")
            click("退群", rows.filter(has_text="小钟"))
            modal.locator("[type=datetime-local]").fill("2026-02-05T08:00")
            modal.get_by_label("来源事件编号").fill("leave-1")
            click("保存", modal)
            expect(table).to_contain_text("退群")
            roster("姓名,手机号,成员标识,角色\n小林,0930010001,A,成员")
            expect(rows).to_have_count(3)
            expect(rows.filter(has_text="小钟")).to_contain_text("已退群")
            expect(rows.filter(has_text="待认领")).to_contain_text("在群")
            snap("partial")

            # More than one display page and one 500-row export request.
            roster("姓名,手机号,成员标识,角色\n" + "\n".join(
                f'"批次,学员{i}",092002{i:04},member-{i},成员' for i in range(501)))
            click("进退动态")
            group.get_by_placeholder("查找当前列表").fill("批次,学员")
            expect(rows).to_have_count(50)
            expect(rows.first).to_contain_text("批次,学员")
            events = download("导出筛选结果", group)
            assert len(events) == 501 and all(e["群标识"] == "room-A" for e in events)
            assert {e["姓名"] for e in events} == {f"批次,学员{i}" for i in range(501)}
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1300:])
        snap("error")
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        context = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
        check(context, home, True)
        check(context, home, False)
        browser.close()
        print("Offline coverage, verification, designated receipts, restart and membership checks passed")
