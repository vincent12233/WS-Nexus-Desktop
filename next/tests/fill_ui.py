"""Review synthetic private-message evidence, stale approvals and whole-batch undo offline."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots
from fill import apply, exchange, profile, seed, selected


def check(context, home, peer):
    people = seed(peer)
    ready = people["ready"]
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    screen = page.locator("[data-screen=enrich]")
    dialog = page.locator("dialog[open]")
    candidates = dialog.locator(".fill-candidate")

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    def fits(width):
        page.set_viewport_size(dict(width=width, height=844))
        assert dialog.evaluate("el=>[el,...el.querySelectorAll('.fill-list')].every(d=>d.scrollWidth<=d.clientWidth+1)")

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=enrich]").click()
        expect(screen.locator("tbody tr")).to_have_count(6)
        screen.get_by_label("筛选助理").select_option("A")
        screen.get_by_label("资料项", exact=True).select_option("city")
        expect(screen.locator("tbody tr")).to_have_count(2)
        click("批量补空", screen)
        expect(candidates).to_have_count(2)
        expect(candidates.filter(has_text="Delhi")).to_contain_text("冲突")
        expect(dialog).not_to_contain_text("Pune")
        expect(dialog).to_contain_text("新德里 → Mumbai")
        expect(dialog.get_by_role("button", name="确认补入 0 项")).to_be_disabled()
        click("取消")
        screen.get_by_label("筛选助理").select_option("")
        screen.get_by_label("资料项", exact=True).select_option("")
        expect(screen.locator("tbody tr")).to_have_count(6)
        click("批量补空", screen)
        expect(dialog).to_contain_text("可补 2 项 · 跳过 4 项")
        expect(dialog.locator("input:disabled")).to_have_count(4)
        expect(candidates.filter(has_text="教师")).to_contain_text("锁定")
        expect(candidates.filter(has_text="Pune")).to_contain_text("助理 B")
        expect(candidates.filter(has_text="3 saal")).to_contain_text("How long have you been investing?")
        expect(candidates.filter(has_text="35岁")).to_contain_text("您今年几岁？")
        dialog.get_by_role("checkbox", name="待补甲 · 年龄 · 助理 A").check()
        expect(dialog.get_by_role("button", name="确认补入 1 项")).to_be_enabled()
        fits(390)
        fits(1280)
        if shots:
            page.screenshot(path=shots/"fill-review.png")
        # Simulate another open workspace revising the same customer during review.
        peer("customers.save", id=ready["id"], version=ready["version"], name="待补甲更新")
        click("确认补入 1 项")
        expect(dialog.get_by_role("alert")).to_contain_text("重新预览")
        assert not profile(peer, ready)["age"]
        assert not peer("assistant.fill", op="history")["rows"]
        click("重新核对")
        expect(dialog).to_contain_text("待补甲更新")
        expect(dialog.locator("input:checked")).to_have_count(0)
        click("全选可补项")
        expect(dialog.locator("input:checked")).to_have_count(2)
        click("确认补入 2 项")
        expect(dialog).to_contain_text("1 位客户 · 已补入 2 项")
        click("完成")
        expect(screen.locator("tbody tr")).to_have_count(4)
        row = profile(peer, ready)
        assert (row["age"], row["years"]) == ("35", "3 年")
        click("审核历史", screen)
        expect(screen.locator("tbody tr")).to_have_count(2)
        click("查看", screen.locator("tbody tr").first)
        expect(dialog).to_contain_text("补档批次")
        expect(dialog.get_by_role("button", name="撤销核对")).to_have_count(0)
        click("关闭")
        click("补档批次", screen)
        click("整批撤销")
        expect(dialog).to_contain_text("待补甲更新")
        expect(dialog).to_contain_text("投资年限")
        fits(390)
        if shots:
            page.screenshot(path=shots/"fill-undo.png")
        click("确认撤销 2 项")
        expect(dialog).to_contain_text("已撤销 2 项")
        click("完成")
        click("补档批次", screen)
        expect(dialog).to_contain_text("已撤销")
        click("关闭")
        page.set_viewport_size(dict(width=1280, height=844))
        row = profile(peer, ready)
        assert not row["age"] and not row["years"] and row["name"] == "待补甲更新"
        # Populate a complete history page without changing the restored profile.
        age, = peer("assistant.facts", field="age")["rows"]
        for _ in range(19):
            batch = apply(peer, selected(peer, [age["id"]]))
            peer("assistant.fill", op="undo", batch=batch["batch"], confirm=True)
        # Leave only the restored age on page two, behind 50 newer locked answers.
        for _ in range(50):
            exchange(peer, people["locked"]["threadId"], "您今年几岁？", "39岁")
        assert peer("assistant.analyze")["added"] == 50
        screen.locator(".module-tabs button").first.click()
        screen.get_by_label("资料项", exact=True).select_option("age")
        expect(screen.locator(".module-pager")).to_contain_text("1 – 50 / 51")
        click("下一页", screen)
        expect(screen.locator("tbody tr")).to_have_count(1)
        click("批量补空", screen)
        expect(candidates).to_have_count(1)
        dialog.get_by_role("checkbox").check()
        click("确认补入 1 项")
        expect(dialog).to_contain_text("已补入 1 项")
        click("完成")
        expect(screen.locator("tbody tr")).to_have_count(50)
        expect(screen.locator(".module-pager")).to_have_count(0)
        click("审核历史", screen)
        click("补档批次", screen)
        expect(dialog.locator(".module-pager")).to_contain_text("1 – 20 / 21")
        click("下一页")
        expect(dialog.locator(".module-pager")).to_contain_text("21 – 21 / 21")
        expect(dialog.locator(".fill-batch")).to_have_count(1)
        expect(dialog.locator(".fill-batch")).to_contain_text("已撤销")
        click("上一页")
        click("整批撤销")
        click("取消")
        expect(dialog.locator(".module-pager")).to_contain_text("1 – 20 / 21")
        click("关闭")
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1400:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as peer, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport=dict(width=1280, height=844)), home, peer)
        browser.close()
        print("Offline filtered filing, stale review, undo and pagination passed.")
