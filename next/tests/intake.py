"""Disposable SQLCipher workspaces, real desktop bridge and two independent customer windows."""
from io import BytesIO
from pathlib import Path
import shutil
import tempfile
from zipfile import ZipFile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def click(scope, name):
    scope.get_by_role("button", name=name, exact=True).click()


def workbook(template):
    # Round-trip the local workbook format, including a duplicate on the second upload page.
    data = BytesIO()
    rows = [["姓名", "手机号", "登记地"], *[["客户"+str(i), f"098{i:08}", "城市"+str(i)] for i in range(1001)],
            ["同一号码", "09800000000", "第二次"]]
    body = "".join(f'<row r="{i}">' + "".join(f'<c t="inlineStr"><is><t>{v}</t></is></c>' for v in row)
                   + "</row>" for i, row in enumerate(rows, 1))
    with ZipFile(template) as source, ZipFile(data, "w") as target:
        for name in source.namelist():
            value = source.read(name)
            if name.endswith("worksheets/sheet1.xml"):
                value = value.split(b"<sheetData>")[0]+b"<sheetData>"+body.encode()+b"</sheetData></worksheet>"
            target.writestr(name, value)
    return dict(name="名单.xlsx", mimeType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                buffer=data.getvalue())


def test(ctx, home):
    windows = []

    def start(create=False):
        page, proc, errors = connect(ctx, home)
        windows.append((page, proc, errors))
        page.set_default_timeout(15000)
        password = "test-intake-only"
        page.locator("input[name=password]").fill(password)
        if create:
            page.locator("input[name=confirm]").fill(password)
        click(page, "创建并进入" if create else "解锁并进入")
        expect(page.locator(".demo-label")).to_have_text("本机加密")
        page.keyboard.press("Control+i")
        expect(page.get_by_label("原始资料")).to_be_visible()
        return page

    def close():
        while windows:
            page, proc, errors = windows.pop()
            page.close()
            proc.stdin.close()
            proc.wait(timeout=10)
            assert not errors, errors

    def modal(p):
        return p.locator("dialog[open]").last

    try:
        a, b = start(True), start()
        text = "姓名,号码\n测试资料,0991234511"
        a.get_by_label("原始资料").fill(text)
        click(modal(a), "保存草稿")
        expect(modal(a)).to_contain_text("草稿已保存")
        b.get_by_label("原始资料").fill("其他资料,0991000111")
        click(modal(b), "保存草稿")
        expect(modal(b)).to_contain_text("其他窗口已更新")
        click(modal(b), "读取草稿")
        expect(b.get_by_label("原始资料")).to_have_value(text)
        with a.expect_download() as result:
            click(modal(a), "下载模板")
        modal(a).locator("input[type=file]").set_input_files(workbook(result.value.path()))
        mapping = "details summary"
        expect(modal(a).locator(mapping).last).to_contain_text("1002 行")
        modal(a).locator("details[open] select").last.select_option("city")
        modal(a).locator(mapping).first.click()
        modal(a).locator("input[name=channel]").fill("测试渠道")
        modal(a).locator("input[name=assistant]").fill("B")
        click(modal(a), "更新草稿")
        expect(modal(a)).to_contain_text("草稿已保存")
        close()
        assert all(b"09800000000" not in path.read_bytes() for path in Path(home).rglob("workspace.db*") if path.is_file())
        a, b = start(), start()
        click(modal(a), "读取草稿")
        expect(modal(a).locator(mapping).last).to_contain_text("1002 行")
        expect(modal(a).locator("details[open] select").last).to_have_value("city")
        expect(modal(a).locator("input[name=channel]")).to_have_value("测试渠道")
        expect(modal(a).locator("input[name=assistant]")).to_have_value("B")
        if shots:
            a.screenshot(path=shots / "import-draft.png")
        click(modal(a), "预览导入")
        expect(modal(a)).to_contain_text("1001 条", timeout=20000)
        expect(modal(a).locator("tbody tr")).to_have_count(50)
        b.get_by_label("原始资料").fill("姓名,号码\n同时建档,09800000000")
        click(modal(b), "识别资料")
        click(modal(b), "预览导入")
        click(modal(b), "确认写入 1 条")
        expect(b.locator("dialog[open]")).to_have_count(0)
        click(modal(a), "确认写入 1001 条")
        expect(modal(a)).to_contain_text("资料已变动",timeout=15000)
        click(modal(a), "返回修改")
        click(modal(a), "预览导入")
        expect(modal(a).locator("tbody tr").first).to_contain_text("补齐")
        click(modal(a), "确认写入 1001 条")
        expect(a.locator("dialog[open]")).to_have_count(0,timeout=15000)
        a.get_by_label("查找客户").fill("09800000000")
        expect(a.locator(".crm-name")).to_have_count(1)
        expect(a.locator(".crm-name strong")).to_have_text("同时建档")
        a.keyboard.press("Control+o")
        expect(modal(a)).to_contain_text("当前筛选 · 1 人")
        modal(a).locator("select").last.select_option("csv")
        with a.expect_download() as result:
            click(modal(a), "保存文件")
        lines = result.value.path().read_text("utf-8-sig").splitlines()
        assert len(lines)==2 and all(x in lines[1] for x in ("同时建档","城市0","测试渠道"))
        click(a, "资料治理")
        click(a, "批次")
        click(a, "重复号码")
        expect(a.locator(".crm:visible tbody")).to_contain_text("同时建档")
        print("Encrypted intake, cross-window collision, file range and duplicate ownership passed")
    finally:
        close()


def profile(ctx, home):
    page, proc, errors = connect(ctx, home)
    page.set_default_timeout(12000)
    try:
        click(page, "打开示例工作区")
        page.locator("nav button[data-page=chat]").click()
        links=page.locator(".chat-summary")
        expect(links).to_contain_text("最近群关系")
        expect(links).to_contain_text("业务记录")
        expect(links).to_contain_text("跟进任务")
        name=page.locator(".identity h2").inner_text()
        click(links, "客户中心")
        card=page.locator(".crm-card")
        expect(card).to_contain_text(name)
        expect(card).to_contain_text("话题建议")
        if shots:
            page.screenshot(path=shots / "profile.png")
        click(card, "查看对话证据")
        expect(card.locator(".crm-history")).to_contain_text("Mumbai")
        click(card, "资料")
        click(card, "编辑资料")
        form=page.locator(".crm-form")
        form.locator("input[name=color]").fill("紫色")
        form.locator("select[name=locked]").select_option("1")
        form.locator("input[name=city]").fill("手工测试城市")
        click(form, "保存档案")
        expect(card).to_contain_text("手工测试城市")
        expect(card).to_contain_text("紫色")
        click(card, "会话")
        expect(card).to_contain_text("条记录")
        click(page.locator("dialog[open]"),"返回来源")
        expect(page.locator(".identity h2")).to_have_text(name)
        expect(page.locator(".details")).to_contain_text("手工测试城市")
        click(page, "所有客户")
        click(page.locator(".crm:visible"), "文件")
        expect(page.locator("dialog[open]")).to_contain_text("全部有效客户")
        assert not errors,errors
        print("Conversation, customer profile, evidence, manual edit and shared file entry passed")
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        ctx = browser.new_context(offline=True, viewport={"width":1440, "height":900})
        profile(ctx, home)
        test(ctx, home)
        browser.close()
