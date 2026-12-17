"""Check private archive coverage and evidence against a disposable SQLCipher workspace."""
import json
import shutil
import tempfile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots
from capture import PASSWORD, workspace, group_chat


def check(context, home):
    phone = "0962000010"
    with workspace(home, create=True) as call:
        group_chat(call, "归档客户", phone)
    page, process, errors = connect(context, home)
    page.set_default_timeout(14000)
    expect.set_options(timeout=14000)
    find = page.locator
    dialog = find("dialog[open]")
    coverage = find(".as-coverage")
    enrich = find("[data-screen=enrich]")

    def click(name, within=page):
        within.get_by_role("button", name=name, exact=True).click()

    def open_module(key):
        click("更多模块")
        find("[data-launch="+key+"]").click()

    try:
        find("input[name=password]").fill(PASSWORD)
        click("解锁并进入")
        open_module("enrich")
        click("助理授权", enrich)
        dialog.get_by_label("授权账号").select_option("A")
        dialog.get_by_label("允许导入一对一聊天记录").check()
        click("保存设置", dialog)
        expect(dialog).to_have_count(0)
        open_module("automation")
        click("本地接收")
        page.get_by_label("接收账号", exact=True).select_option("A")
        rows = [dict(id=str(i), at="2026-01-01 09:00", phone=phone if i < 51 else f"097{i:07}",
                     direction="in", body="测试原文"+str(i), archived=i < 51) for i in range(101)]
        rows += [dict(id="q", at="2026-01-02 10:15", phone=phone, direction="out", body="How old are you?"),
                 dict(id="a", at="2026-01-02 10:16", phone=phone, direction="in", body="35")]
        page.get_by_label("手动选择 JSON").set_input_files(
            dict(name="history.json", mimeType="application/json", buffer=json.dumps(rows+[rows[-1]]).encode()))
        expect(find(".notice")).to_contain_text("已处理 53 条，待核对 50 条，跳过 1 条")
        find("[data-tab=enrich]").click()
        click("检查私聊问答", enrich)
        expect(enrich.locator("tbody")).to_contain_text("归档客户")
        click("归档核对", enrich)
        coverage.get_by_label("归档助理").select_option("A")
        expect(coverage).to_contain_text("跳过 1")
        expect(coverage.locator(".as-counts strong")).to_have_text(["51", "103", "50", "0"])
        expect(coverage.locator("tbody tr")).to_have_count(50)
        click("下一页", coverage)
        expect(coverage.locator("tbody tr")).to_have_count(1)
        expect(coverage).to_contain_text("尚未找到同号客户")
        expect(coverage.locator("option[value=archive]")).to_have_count(0)
        coverage.get_by_label("归档范围").select_option("review")
        row = coverage.locator("tbody tr")
        expect(row).to_contain_text("归档客户")
        expect(row).to_contain_text("2026-01-01 09:00")
        expect(row).to_contain_text("2026-01-02 10:16")
        if shots:
            page.screenshot(path=shots / "archive-coverage.png")
        click("原文", row)
        expect(dialog).to_contain_text("How old are you?")
        click("下一页", dialog)
        expect(dialog.locator(".as-evidence")).to_have_count(3)
        expect(dialog).to_contain_text("测试原文0")
        expect(dialog.get_by_label("仅已归档来源")).to_have_count(0)
        expect(dialog).to_contain_text("符合 53 条")
        search = dialog.get_by_label("查找原文或消息编号")
        search.fill("测试原文50")
        expect(dialog).to_contain_text("符合 1 条")
        expect(dialog).to_contain_text("测试原文50")
        direction = dialog.get_by_label("消息方向")
        direction.select_option("out")
        expect(dialog).to_contain_text("没有匹配的记录")
        click("清除条件", dialog)
        expect(dialog).to_contain_text("符合 53 条")
        direction.select_option("out")
        search.fill("HOW OLD")
        expect(dialog.locator(".as-evidence")).to_have_count(1)
        expect(dialog).to_contain_text("How old are you?")
        click("关闭", dialog)
        click("待核对", row)
        click("核对", enrich)
        expect(dialog).to_contain_text("How old are you?")
        click("采纳并更新", dialog)
        expect(dialog).to_have_count(0)
        click("归档核对", enrich)
        row = coverage.locator("tbody tr").filter(has_text="归档客户")
        expect(row).to_contain_text("已采纳 1")
        click("查看接收批次", coverage)
        expect(page.get_by_label("批次账号")).to_have_value("A")
        expect(find(".automation tbody")).to_contain_text("history.json")
        find("[data-tab=enrich]").click()
        click("打开会话", row)
        expect(find(".identity h2")).to_have_text("归档客户")
        assert not errors, errors
    except Exception:
        print(errors, find("body").inner_text()[:900])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home)
        browser.close()
        print("Archive coverage, paging, review and receipt navigation passed.")
