"""Offline range selection, private evidence and manual translations on a disposable SQLCipher database."""
import shutil
import tempfile
from io import BytesIO
from zipfile import ZipFile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots
from roster_ui import group_chat_ui


def workbook():
    data = BytesIO()
    base = "http://schemas.openxmlformats.org/"
    rel = base + "officeDocument/2006/relationships"
    sheet = base + "spreadsheetml/2006/main"
    with ZipFile(data, "w") as z:
        z.writestr("xl/workbook.xml", f'<workbook xmlns="{sheet}" xmlns:r="{rel}"><sheets>'
                   '<sheet name="甲表" sheetId="1" r:id="r1"/><sheet name="乙表" sheetId="2" r:id="r2"/>'
                   '</sheets></workbook>')
        z.writestr("xl/_rels/workbook.xml.rels", f'<Relationships xmlns="{base}package/2006/relationships">' +
                   "".join(f'<Relationship Id="r{i}" Type="{rel}/worksheet" Target="worksheets/sheet{i}.xml"/>'
                           for i in (1, 2)) + '</Relationships>')
        for i in (1, 2):
            z.writestr(f"xl/worksheets/sheet{i}.xml", f'<worksheet xmlns="{sheet}"><sheetData>' +
                       "".join(f'<row r="{r}"><c t="inlineStr"><is><t>合成行{i}{r}</t></is></c></row>'
                               for r in (1, 2, 3)) + '</sheetData></worksheet>')
    return dict(name="范围.xlsx", mimeType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                buffer=data.getvalue())


def check(context, home):
    page, process, errors = connect(context, home)
    page.set_default_timeout(12000)
    find = page.locator
    dialog = find("dialog[open]")

    def click(name, within=page):
        within.get_by_role("button", name=name, exact=True).click()

    def module(key):
        click("更多模块")
        find("[data-launch="+key+"]").click()
        return find("[data-screen="+key+"]")

    try:
        find("input[name=password]").fill("synthetic-only")
        find("input[name=confirm]").fill("synthetic-only")
        click("创建并进入")
        group_chat_ui(page, "合成客户", "+12025550112", city="新德里")
        click("记录来信")
        page.get_by_label("客户来信").fill("I moved to Mumbai last month.")
        click("保存来信")
        expect(find(".message")).to_contain_text("Mumbai")
        enrich = module("enrich")
        click("检查私聊问答", enrich)
        expect(enrich.locator("tbody")).to_contain_text("有冲突")
        click("核对", enrich)
        expect(dialog).to_contain_text("客户原文 #")
        expect(dialog.get_by_role("button", name="采纳并更新")).to_be_disabled()
        dialog.get_by_role("checkbox").check()
        click("采纳并更新", dialog)
        click("审核历史", enrich)
        click("查看", enrich)
        expect(dialog).to_contain_text("新德里 → Mumbai")
        click("撤销核对", dialog)
        assistant = module("assistant")
        click("资料缺口", assistant)
        click("生成本机简报", assistant)
        expect(assistant.locator(".as-history")).to_contain_text("待补 职业")
        click("翻译", assistant)
        click("检查空白译文", assistant)
        dialog.locator("textarea").fill("我上个月搬到了孟买。")
        click("写入本机译文", dialog)
        expect(dialog).to_contain_text("没有待填写")
        page.keyboard.press("Escape")
        click("通用问答", assistant)
        assistant.get_by_placeholder("按服务商名称填写").fill("local-check")
        assistant.get_by_label("助手输入").fill("合成核对")
        files = assistant.get_by_label("选择分析附件")
        text = dict(name="说明.txt", mimeType="text/plain", buffer=b"exclude\ninclude")
        files.set_input_files([text] * 11)
        expect(assistant.get_by_role("alert")).to_contain_text("10 份")
        files.set_input_files([text, workbook(), dict(name="移除.txt", mimeType="text/plain", buffer=b"removed")])
        docs = assistant.locator(".as-document")
        expect(docs).to_have_count(3)
        click("移除附件", docs.last)
        expect(assistant.get_by_role("status")).to_contain_text("已选 0/2")
        docs.first.get_by_role("checkbox").check()
        docs.first.get_by_label("起始行").fill("2")
        docs.first.locator("summary").click()
        expect(docs.first.locator(".as-preview")).to_have_text("include")
        docs.last.get_by_role("checkbox").last.check()
        docs.last.get_by_label("起始行").last.fill("4")
        expect(assistant.get_by_role("alert")).to_contain_text("起止行")
        docs.last.get_by_label("起始行").last.fill("2")
        docs.last.get_by_label("结束行").last.fill("2")
        if shots:
            page.screenshot(path=shots / "documents.png")
        click("外发预览", assistant)
        expect(dialog).to_contain_text("合成行22")
        for excluded in ["exclude", "removed", "甲表", "合成行21", "合成行23"]:
            expect(dialog).not_to_contain_text(excluded)
        click("确认保存待处理请求", dialog)
        expect(docs).to_have_count(0)
        expect(assistant.locator(".as-history")).to_contain_text("待接入")
        click("取消请求", assistant)
        expect(assistant.locator(".as-history")).to_contain_text("已取消")
        assert not errors, errors
    except Exception:
        print(errors, find("body").inner_text()[-1000:])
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
        print("Offline assistant ranges, review and translation passed.")
