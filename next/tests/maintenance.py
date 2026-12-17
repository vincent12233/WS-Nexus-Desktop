"""Exercise local receipt history in the isolated desktop demo, with no external requests."""
import csv
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def check(context, tmp):
    page, process, errors = connect(context, tmp)
    page.set_default_timeout(15000)
    expect.set_options(timeout=15000)

    def click(label):
        page.get_by_role("button", name=label, exact=True).click()

    try:
        # Preserve the real transport and capture only the token for this in-memory demo.
        page.evaluate("""() => {
            const send=window.chrome.webview.postMessage
            window.chrome.webview.postMessage=req=>{
              if(req.session) window.sessionId=req.session
              if(req.action==='desk.version') window.readyMounted=!!document.querySelector('.shell .stage')
              send(req)
            }
        }""")
        click("打开示例工作区")
        page.wait_for_function("() => window.readyMounted")
        click("更多模块")
        page.locator('[data-launch="automation"]').click()
        click("本地接收")
        page.get_by_label("接收账号", exact=True).select_option("A")
        page.get_by_label("手动选择 JSON").set_input_files(
            {"name": "error.json", "mimeType": "application/json", "buffer": b"["})
        expect(page.get_by_role("alert")).to_contain_text("已回滚")

        page.evaluate("""async () => {
          const {result}=await window.dispatch({id:30000,session:window.sessionId,action:'workspace.snapshot',args:{}})
          const {id,phone,version,account}=result.contacts[0]
          for(let n=1;n<=507;n++){
            const args={id,phone,account,version:version+n-1,name:'日志样例'+n}
            const reply=await window.dispatch({id:30000+n,session:window.sessionId,action:'workspace.save',args})
            if(reply.error)throw Error(reply.error)
          }
        }""")
        page.keyboard.press("Control+b")
        click("操作记录")
        mode=page.get_by_label("记录类别",exact=True)
        mode.select_option("audit")
        page.get_by_label("日志动作").fill("日志样例")
        expect(page.locator(".mt .pagination")).to_contain_text("/ 507")
        with page.expect_download() as history:
            click("导出筛选结果")
        with history.value.path().open(encoding="utf-8-sig") as f:
            rows=list(csv.DictReader(f))
        assert len(rows)==507 and len({r["记录编号"] for r in rows})==507
        assert all(r["记录类别"]=="操作历史" and "日志样例" in r["操作"] for r in rows)
        mode.select_option("snapshot")
        expect(page.get_by_text("未找到符合条件的操作记录")).to_be_visible()
        page.get_by_label("日志动作").fill("")
        page.get_by_label("日志来源").select_option("batch")
        page.get_by_label("日志结果").select_option("失败")
        page.get_by_label("日志账号").select_option(":A")
        page.get_by_label("日志动作").fill("接收")
        page.get_by_label("关联类型").select_option("batchId")
        page.get_by_label("关联编号").fill("999")
        expect(page.get_by_text("未找到符合条件的操作记录")).to_be_visible()
        page.get_by_label("关联编号").fill("1")
        row = page.locator(".mt tbody tr")
        expect(row).to_have_count(1)
        expect(row).to_contain_text("error.json")
        expect(row).to_contain_text("失败")
        with page.expect_download() as download:
            click("导出本页")
        text = download.value.path().read_text(encoding="utf-8-sig")
        assert "error.json" in text and "失败" in text and "运行状态快照" in text
        click("详情")
        expect(page.get_by_role("dialog")).to_contain_text("尝试 1 次")
        if shots:
            page.screenshot(path=shots / "receipt-log.png")
        click("查看接收批次")
        expect(page.get_by_label("批次账号")).to_have_value("A")
        expect(page.locator(".automation tbody tr")).to_contain_text("error.json")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1280, "height": 800}), tmp)
        browser.close()
        print("Local receipt, result and source filters, CSV and batch drill-down passed")
