"""Move ledger CSV between disposable encrypted databases and interrupt a paged export."""
import csv
import io
import json
import shutil
import tempfile
from contextlib import contextmanager

from playwright.sync_api import expect, sync_playwright
from desktop import connect


def click(scope, name):
    scope.get_by_role("button", name=name, exact=True).click()


def ledger(page):
    return page.locator('[data-screen="business"]')


@contextmanager
def window(ctx, home, create=True):
    p, proc, errors = connect(ctx, home)
    p.set_default_timeout(15000)
    try:
        p.evaluate("""() => {
          const send=window.dispatch
          window.dispatch=async req=>{
            if(req.session)window.key=req.session
            const reply=await send(req)
            if(window.hold && req.args?.export && !req.args.offset) {
              window.hold=false
              await new Promise(resolve=>window.resumeExport=resolve)
            }
            return reply
          }
          window.local=async(action,args)=>{
            const r=await send({session:window.key,id:100003,action,args})
            if(r.error)throw Error(r.error)
            return r.result
          }
        }""")
        password = "offline-export-only"
        p.locator("input[name=password]").fill(password)
        if create:
            p.locator("input[name=confirm]").fill(password)
        click(p, "创建并进入" if create else "解锁并进入")
        p.wait_for_function("() => !!window.key")
        if create:
            p.evaluate("""async () => {
              const rows=[{name:'合成甲',phone:'0987654321'}]
              const {revision}=await local('customers.preview',{rows})
              await local('customers.apply',{rows,revision})
            }""")
        yield p
        assert not errors, errors
    finally:
        p.close()
        proc.stdin.close()
        proc.wait(10)


def open_ledger(p):
    click(p, "更多模块")
    p.locator("[data-launch=business]").click()
    expect(ledger(p)).to_be_visible()


def download(p):
    with p.expect_download() as info:
        click(ledger(p), "导出结果")
    return info.value.path().read_text(encoding="utf-8-sig")


def upload(p, table, expected, apply):
    dialog=p.locator("dialog[open]").last
    click(ledger(p), "导入")
    dialog.locator("input[type=file]").set_input_files(dict(
        name="业务导出.csv",buffer=table.encode("utf-8-sig"),mimeType="text/csv"))
    click(dialog, "预览")
    expect(dialog).to_contain_text(expected)
    if apply:
        click(dialog, "只导入有效记录")
    else:
        click(dialog, "返回编辑")
        click(dialog, "取消")
    expect(p.locator("dialog[open]")).to_have_count(0)


def read(text):
    return list(csv.DictReader(io.StringIO(text)))


def check(ctx, source, target):
    with window(ctx, source) as a:
        a.evaluate("""async () => {
          const event={customer:1,day:'2025-10-03'}
          const {id}=await local('business.save',{...event,kind:'开户',title:'原开户'})
          await local('business.save',{...event,kind:'入金',related:id,amount:'12.34',currency:'USD'})
        }""")
        open_ledger(a)
        click(ledger(a), "开户")
        opening=download(a)
        click(ledger(a), "入金")
        deposit=download(a)
        payment=read(deposit)[0]
        assert payment["关联开户单号"]=="1"
        assert payment["关联开户业务编号"]==read(opening)[0]["业务编号"]

    with window(ctx, target) as b:
        # Same customer, same numeric id, but a different opening at this destination.
        batch=b.evaluate("""async () => {
          const rows=[{phone:'0987654321',kind:'开户',title:'本地另一单',day:'2025-10-03'}]
          const {signature}=await local('business.preview',{rows})
          return (await local('business.apply',{rows,signature})).batch
        }""")
        open_ledger(b)
        upload(b, deposit, "请先导入开户表", False)
        upload(b, deposit.replace(payment["关联开户业务编号"],""), "仅供本机核对", False)
        b.evaluate("batch => local('business.undo',{batch})", batch)
        upload(b, opening, "原开户", True)
        upload(b, deposit, "本机开户单 #2", True)
        row=b.evaluate("() => local('business.entries',{kind:'入金'})")["rows"][0]
        assert json.loads(row["details"])["related"]=="2"
        assert row["amount_minor"]==1234 and row["confirmed_minor"] is None and row["status"]=="待核实"
        b.evaluate("""async () => {
          const rows=Array.from({length:501},(_,i)=>({phone:'0987654321',kind:'跟票',
             title:'测试'+i,day:'2025-10-03'}))
          const {signature}=await local('business.preview',{rows})
          await local('business.apply',{rows,signature})
          window.hold=true
        }""")
        with window(ctx, target, False) as c:
            click(ledger(b), "跟票")
            downloaded=[]
            b.on("download", lambda file: downloaded.append(file))
            click(ledger(b), "导出结果")
            b.wait_for_function("() => !!window.resumeExport")
            c.evaluate("""() => local('business.save',{
                customer:1,kind:'跟票',title:'另一窗口',day:'2025-10-04'})""")
            b.evaluate("() => window.resumeExport()")
            expect(b.locator(".notice")).to_contain_text("导出期间资料已变化")
            assert not downloaded
            rows=read(download(b))
            assert len(rows)==len({r["业务编号"] for r in rows})==502
            assert rows[0]["名称"]=="另一窗口"
        print("Linked CSV migration, local-id collision, pending deposit, interrupted 501-row export and 502 unique rows passed")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as source, tempfile.TemporaryDirectory() as target, sync_playwright() as pw:
        browser=pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True,viewport={"width":1440,"height":900}), source, target)
        browser.close()
