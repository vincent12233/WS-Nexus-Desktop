"""Approve, cancel and restore a local assistant layout through the normal workspace settings."""
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright

from desktop import connect, shots


def check(context, home, create):
    page, process, errors = connect(context, home)
    page.set_default_timeout(12000)
    find = page.locator
    dialog = find("dialog[open]")
    assistant = find("[data-screen=assistant]")
    proposal = assistant.get_by_role("region", name="工作台布局建议")
    notices = find(".sidebar [data-page=notices]")

    def click(label, root=page):
        root.get_by_role("button", name=label, exact=True).click()

    try:
        key = "synthetic-layout-only"
        find("input[name=password]").fill(key)
        if create:
            find("input[name=confirm]").fill(key)
            click("创建并进入")
            click("工作区设置")
            dialog.get_by_label("工作区名称").fill("合成工作区")
            dialog.get_by_label("无操作后自动锁定").select_option("15")
            dialog.get_by_label("在本机显示消息、群组和跟进通知").check()
            click("自定义首页", dialog)
            dialog.get_by_role("checkbox", name="客户趋势").uncheck()
            click("布局预设", dialog)
            dialog.get_by_placeholder("预设名称").fill("助手调整前")
            click("保存当前布局", dialog)
            click("保存设置", dialog)
            find(".notice").click()
            click("更多模块")
            click("固定数据中心", dialog)
            expect(find(".sidebar [data-page=maintenance]")).to_have_count(1)
            dialog.locator("[data-launch=assistant]").click()
            click("自动化管理", assistant)

            click("私聊跟进", proposal)
            expect(proposal).to_contain_text("数据中心、跟进中心、智能补档、助手与翻译")
            expect(proposal).to_contain_text("近期跟进 → 工作摘要 → 账号同步")
            click("取消建议", proposal)
            expect(proposal).not_to_contain_text("送到工作区设置")
            click("业务复核", proposal)
            expect(proposal).to_contain_text("数据中心、业务管理、数据分析、跟进中心")
            expect(proposal).to_contain_text("工作摘要 → 近期跟进 → 账号同步")
            click("群组核对", proposal)
            expect(proposal).to_contain_text("数据中心、群组监控、群组提醒、自动化中心")
            expect(proposal).to_contain_text("最近动态 → 待核对")
            expect(proposal).not_to_contain_text("客户趋势")
            expect(notices).to_have_count(0)
            page.set_viewport_size({"width": 390, "height": 844})
            assert proposal.evaluate("e => e.scrollWidth <= e.clientWidth + 1")
            page.set_viewport_size({"width": 1440, "height": 900})
            if shots:
                page.screenshot(path=shots / "layout-preview.png")
            click("送到工作区设置", proposal)
            expect(dialog).to_contain_text("尚未生效")
            expect(dialog).not_to_contain_text("工作区设置已保存")
            expect(dialog).to_contain_text("助手调整前 2")
            if shots:
                page.screenshot(path=shots / "layout-draft.png")
            click("取消", dialog)
            expect(notices).to_have_count(0)
            click("送到工作区设置", proposal)
            click("保存设置", dialog)
            expect(notices).to_have_count(1)
            find("[data-tab=home]").click()
        else:
            click("解锁并进入")
        expect(find(".workspace-name")).to_have_text("合成工作区")
        expect(find(".sidebar [data-page=maintenance]")).to_have_count(1)
        expect(notices).to_have_count(1)
        expect(find(".overview .trend")).to_be_hidden()
        expect(find(".overview .events")).to_have_css("order", "4")
        expect(find(".desk-summary")).to_have_css("order", "1")
        if not create:
            click("工作区设置")
            expect(dialog.get_by_label("无操作后自动锁定")).to_have_value("15")
            expect(dialog.get_by_label("在本机显示消息、群组和跟进通知")).to_be_checked()
            click("布局预设", dialog)
            expect(dialog.locator(".desk-sort")).to_have_count(2)
            click("使用", dialog.locator(".desk-sort").filter(has_text="助手调整前 2"))
            click("保存设置", dialog)
            expect(notices).to_have_count(0)
            expect(find(".sidebar [data-page=maintenance]")).to_have_count(1)
            expect(find(".overview .events")).to_have_css("order", "5")
            expect(find(".desk-summary")).to_have_css("order", "3")
            expect(find(".overview .trend")).to_be_hidden()
        assert not errors, errors
    except Exception:
        print(errors, find("body").inner_text()[-1100:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as folder, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        context = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
        check(context, folder, True)
        check(context, folder, False)
        browser.close()
    print("Local assistant layout, cancellation, workspace restart and preset restoration passed.")
