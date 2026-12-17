"""Synthetic legacy group headers only. Exercise the encrypted desktop bridge offline."""
import json
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace
from desktop import connect, shots


def check(context, home):
    with workspace(home, create=True) as seed:
        seed("maintenance.account", operation="bind", role="monitor", code="", binding="测试专用", scope="all")
    page, proc, errors = connect(context, home)
    page.set_default_timeout(20000)
    groups = page.locator(".grp:visible")
    dialog = page.locator("dialog[open]").last

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    def open_import():
        click("导入群表", groups)
        click("旧版群目录")
        expect(dialog).to_contain_text("测试专用")
        dialog.get_by_label("原目录观察时间").fill("2026-03-05T10:00")

    def save():
        commit = dialog.get_by_role("button", name="确认写入 1 行", exact=True)
        expect(commit).to_be_disabled()
        dialog.get_by_label("我已核实资料来自专用监控号").check()
        commit.click()
        expect(dialog).to_have_count(0)

    first, second = "123450001@g.us", "123450002@g.us"
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        open_import()
        raw = dialog.get_by_label("旧群目录", exact=True)
        raw.fill(json.dumps(dict(op="observe", title="测试班", jid=first)))
        click("预览")
        expect(dialog.get_by_role("alert")).to_contain_text("准确群名")
        dialog.get_by_label("指定群名").fill("测试班")
        click("预览")
        expect(dialog).to_contain_text("WS-Nexus 单群 · 可写入 1 条")
        save()
        expect(groups.locator(".grp-links")).to_contain_text(first)

        open_import()
        rows = [dict(groupJid=key, name="测试班") for key in [first, second, second, "", "12345678@c.us"]]
        dialog.get_by_label("选择旧目录 JSON").set_input_files(dict(
            name="测试群.json", mimeType="application/json", buffer=json.dumps(rows).encode()))
        click("预览")
        expect(dialog).to_contain_text("知客目录 · 可写入 1 条，跳过 4 条")
        expect(dialog).to_contain_text("重复的群编号")
        expect(dialog).to_contain_text("缺失或无效的群编号")
        if shots:
            page.screenshot(path=shots / "group-catalog.png")
        click("复制核验统计")
        expect(dialog.get_by_role("status")).to_be_visible()
        stats = dialog.get_by_label("核验统计", exact=True)
        if stats.count():
            assert first not in stats.input_value() and "测试班" not in stats.input_value()
        with page.expect_download() as download:
            click("导出完整预览")
        assert "缺失或无效的群编号" in download.value.path().read_text(encoding="utf-8-sig")
        save()
        expect(groups.locator(".grp-links button")).to_have_count(2)
        open_import()
        raw.fill(json.dumps(dict(result="catalog", groups=[dict(id=second, title="更名班")])))
        dialog.get_by_label("指定群编号").fill(second)
        dialog.get_by_label("原目录观察时间").fill("2026-03-06T10:00")
        click("预览")
        expect(dialog).to_contain_text("原群名 · 测试班")
        save()
        expect(groups.locator(".grp-main")).to_contain_text("更名班")
        click("导入群表", groups)
        header = "accountId,groupJid,groupName,memberJid,memberPhone,displayName,role,status,isExcluded,manualLocked"
        dialog.get_by_label("群组资料").fill("\n".join([
            header, f"测试专用,{second},更名班,12025550101@c.us,+12025550101,合成群主,superadmin,active,false,false",
            f"测试专用,{second},更名班,12025550102@c.us,+12025550103,冲突,member,active,false,false",
            f"测试专用,{second},更名班,12025550104@c.us,+12025550104,原先排除,member,active,true,false",
            f"测试专用,{second},更名班,12025550105@c.us,+12025550105,已退出,member,left,false,false",
            "测试专用,123456789@c.us,无效群,12025550107@c.us,+12025550107,错误编号,member,active,false,false",
            f"其他,{second},更名班,12025550106@c.us,+12025550106,不同账号,member,active,false,false"]))
        click("预览")
        expect(dialog).to_contain_text("跳过 5")
        expect(dialog).to_contain_text("群编号缺失或格式不符")
        expect(dialog).to_contain_text("成员编号与号码不符")
        expect(dialog).to_contain_text("来源账号与已授权")
        expect(dialog).to_contain_text("原表标注为已排除")
        save()
        expect(groups.locator(".grp-main tbody")).to_contain_text("合成群主")
        assert not errors, errors
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)
    with workspace(home) as after:
        directory = after("groups.coverage", generation=1)["rows"]
        assert {g["externalId"]: g["name"] for g in directory} == {first: "测试班", second: "更名班"}
        assert sum(g["members"] for g in directory) == 1 and not any(g["pending"] for g in directory)
        active = next(g for g in directory if g["externalId"] == second)
        people = after("groups.list", groupId=active["id"], tab="members", generation=1)
        assert people["total"] == 1 and people["rows"][0]["role"] == "owner"


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home)
        browser.close()
    print("WS-Nexus and Zhike directory checks, scope, diagnostics, replay and restart passed.")
