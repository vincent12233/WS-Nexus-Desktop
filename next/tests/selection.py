"""W117 / W121. Real desktop pipe, disposable SQLCipher workspace, synthetic clipboard."""
import csv
import shutil
import tempfile
import xml.etree.ElementTree as ET
import zipfile

from playwright.sync_api import expect, sync_playwright

from desktop import connect, shots


def check(context, tmp):
    page, process, errors = connect(context, tmp)
    page.set_default_timeout(15000)
    crm = page.locator('[data-screen="customers"]')
    dialog = page.locator('dialog[open]').last
    bar = crm.locator(".crm-selection")
    rows = crm.locator("tbody tr")
    all_page = crm.get_by_label("选择本页", exact=True)

    def click(name, scope=crm):
        scope.get_by_role("button", name=name, exact=True).click()

    def capture(name):
        if shots:
            page.mouse.move(1, 1)
            page.evaluate("document.fonts.ready")
            page.screenshot(path=shots / (name + ".png"))

    def clipboard(index):
        page.wait_for_function("n => window.copies.length===n", arg=index)
        return page.evaluate("() => window.copies.at(-1)").splitlines()

    try:
        # Keep the synthetic data inside this browser and its isolated .NET process.
        # Intercept clipboard writes to verify the payload without touching the host clipboard.
        page.evaluate("""() => {
          const send=window.chrome.webview.postMessage
          window.chrome.webview.postMessage=req=>{
            if(req.session) window.testSession=req.session
            send(req)
          }
          window.crm=async(action,args)=>{
            const r=await window.dispatch({session:window.testSession,id:100001,action:'customers.'+action,args})
            if(r.error) throw Error(r.error)
            return r.result
          }
          window.copies=[]
          Object.defineProperty(navigator,'clipboard',{value:{writeText:async text=>{
            if(window.deny)throw new DOMException('Denied','NotAllowedError')
            window.copies.push(text)
          }}})
        }""")
        for name in ("password", "confirm"):
            page.locator(f".entry input[name={name}]").fill("test-synthetic-nexus-123")
        click("创建并进入", page)
        page.wait_for_function("() => !!window.testSession")
        page.evaluate("""async () => {
          const rows=Array.from({length:53},(_,i)=>{
            const n=String(i+1).padStart(2,'0')
            return {name:'演练客户 '+n,phone:'098 76543'+n,city:'杭州',channel:'线下',note:'内部备注 '+n}
          })
          const {revision}=await crm('preview',{rows})
          await crm('apply',{rows,revision})
        }""")
        page.locator('[data-page="customers"]').click()
        expect(rows).to_have_count(50)
        all_page.check()
        expect(bar).to_contain_text("已选 50 人")
        click("下一页")
        expect(rows).to_have_count(3)
        rows.last.get_by_role("checkbox").check()
        expect(bar).to_contain_text("已选 51 人")
        expect(all_page).to_have_js_property("indeterminate", True)
        click("复制号码", bar)
        numbers = clipboard(1)
        assert numbers == ["标准号码"] + [f"09876543{i:02}" for i in [*range(53, 3, -1), 1]]
        click("上一页")
        expect(rows).to_have_count(50)
        all_page.uncheck()
        expect(bar).to_contain_text("已选 1 人")
        rows.first.get_by_role("checkbox").check()
        expect(bar).to_contain_text("已选 2 人")
        bar.get_by_label("附表头").uncheck()
        click("复制选中行", bar)
        visible = [line.split("\t") for line in clipboard(2)]
        assert [r[:2] for r in visible] == [["演练客户 53", "098 7654353"], ["演练客户 01", "098 7654301"]]
        assert "内部备注" not in str(visible)
        click("姓名")
        expect(rows.first).to_contain_text("演练客户 01")
        sorted_header = crm.locator("th[aria-sort]")
        expect(sorted_header).to_have_attribute("aria-sort", "ascending")
        click("姓名")
        expect(rows.first).to_contain_text("演练客户 53")
        expect(sorted_header).to_have_attribute("aria-sort", "descending")
        click("恢复默认排序，当前按姓名 · 降序")
        expect(sorted_header).to_have_count(0)
        expect(crm.get_by_role("button", name="筛选与视图")).to_be_focused()
        click("筛选与视图")
        dialog.locator("[name=city]").fill("杭州")
        dialog.locator("[name=channel]").fill("其他")
        click("应用筛选", dialog)
        expect(rows).to_have_count(0)
        expect(bar).to_contain_text("页外 2 人")
        click("移除筛选 来源渠道 其他")
        expect(rows).to_have_count(50)
        expect(crm.get_by_role("button", name="移除筛选 城市 杭州")).to_be_focused()
        page.keyboard.press("Enter")
        expect(crm.locator(".crm-criteria")).to_have_count(0)
        expect(bar).to_contain_text("已选 2 人")
        click("姓名")
        expect(rows.first).to_contain_text("演练客户 01")
        crm.get_by_label("查找客户").fill("演练客户 53")
        expect(rows).to_have_count(1)
        expect(bar).to_contain_text("本页 1 人")
        expect(bar).to_contain_text("页外 1 人")
        click("复制号码", bar)
        assert clipboard(3) == ["0987654301", "0987654353"]
        capture("selection")

        # The selected scope includes the hidden page, regardless of the search.
        click("导出勾选", bar)
        expect(dialog.get_by_label("导出范围")).to_have_value("selected")
        capture("selection-export")
        with page.expect_download() as xlsx:
            click("保存文件", dialog)
        with zipfile.ZipFile(xlsx.value.path()) as book:
            root = ET.fromstring(book.read("xl/worksheets/sheet1.xml"))
            records = [["".join(cell.itertext()) for cell in row] for row in root.findall(".//{*}row")]
        assert "备注" not in records[0] and records[1:] == list(reversed(visible)), records
        click("文件")
        dialog.get_by_label("导出列").select_option("full")
        dialog.get_by_label("文件类型").select_option("csv")
        with page.expect_download() as csv_file:
            click("保存文件", dialog)
        with csv_file.value.path().open(encoding="utf-8-sig", newline="") as stream:
            exported = list(csv.DictReader(stream))
        assert [r["备注"] for r in exported] == ["内部备注 01", "内部备注 53"]

        page.evaluate("() => {window.deny=true}")
        bar.get_by_label("附表头").check()
        click("复制选中行", bar)
        text = dialog.get_by_label("待复制内容")
        expect(text).to_be_visible()
        assert text.input_value().splitlines() == ["\t".join(r) for r in records]
        capture("selection-fallback")
        click("关闭窗口", dialog)
        page.evaluate("""async () => {
          window.deny=false
          const {rows:[person]}=await crm('list',{q:'演练客户 01'})
          await crm('save',{id:person.id,version:person.version,city:'广州'})
        }""")
        click("复制号码", bar)
        expect(crm.get_by_role("alert")).to_contain_text("重新勾选")
        assert page.evaluate("window.copies.length") == 3
        click("导出勾选", bar)
        click("保存文件", dialog)
        expect(dialog.get_by_role("alert")).to_contain_text("重新勾选")
        click("关闭", dialog)
        click("清空勾选", bar)
        expect(bar).to_have_count(0)
        expect(all_page).not_to_be_checked()
        page.evaluate("() => {window.deny=false}")
        expect(all_page).to_be_enabled()
        all_page.focus()
        page.keyboard.press("Control+a")
        expect(bar).to_contain_text("已选 1 人")
        all_page.focus()
        page.keyboard.press("Control+c")
        assert clipboard(4) == ["\t".join(records[0]), "\t".join(records[2])]
        click("清空勾选", bar)
        expect(all_page).to_be_enabled()
        page.evaluate("() => {window.deny=true}")
        rows.first.locator(".crm-name").click()
        dialog.get_by_title("复制号码", exact=True).click()
        expect(dialog.get_by_label("待复制内容")).to_have_value("098 7654353")
        click("关闭窗口", dialog)
        click("关闭", dialog)
        # A saved layout must also replace the visible cells of the same page.
        click("显示列和宽度")
        dialog.get_by_label("手机号", exact=True).uncheck()
        width = dialog.get_by_label("姓名宽度")
        width.fill("210")
        width.press("Tab")
        click("保存列设置", dialog)
        name = rows.first.locator(".crm-name")
        expect(name.locator("..")).to_have_css("max-width", "210px")
        expect(rows.first).not_to_contain_text("098 7654353")
        click("显示列和宽度")
        click("恢复默认", dialog)
        click("保存列设置", dialog)
        expect(rows.first).to_contain_text("098 7654353")
        expect(name.locator("..")).to_have_css("max-width", "168px")
        assert not errors, errors
    except Exception:
        print("UI errors", errors)
        print(page.locator("body").inner_text()[-1000:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=shutil.which("chromium"))
        try:
            check(browser.new_context(offline=True, viewport={"width":1440, "height":900}), tmp)
        finally:
            browser.close()
    print("Cross-page selection, clipboard, export and stale revision protection passed")
