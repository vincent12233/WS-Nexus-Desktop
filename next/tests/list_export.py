"""Keep cross-page group and customer exports consistent during live edits."""
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright
from ledger_export import click, read, window


def check(ctx, home):
    with window(ctx, home) as page, window(ctx, home, False) as other:
        crm=page.locator('[data-screen=customers]')
        group=page.locator('[data-screen=groups]')
        dialog=page.locator('dialog[open]').last
        downloads=[]
        page.on("download", lambda f: downloads.append(f))

        # Hold the first real page after SQLite commits its read. Keep the total and all customer ids unchanged.
        page.evaluate("""async () => {
          const {id}=await local('groups.save',{name:'初始群名称',externalId:'batch-room'})
          const rows=Array.from({length:1001},(_,i)=>({name:'样本'+i,phone:'096001'+String(i).padStart(4,'0')}))
          await local('groups.roster',{groupId:id,batch:'本机名单',stamp:'2025-01-02 12:00:00',rows})
          await local('groups.event',{groupId:id,source:'e1',kind:'leave',phone:rows[0].phone,stamp:'2025-01-03 12:00:00'})
          const send=window.dispatch
          window.dispatch=async req=>{
            const reply=await send(req)
            if(window.action===req.action && req.args.limit>=500 && !req.args.offset) {
              window.action=null
              await new Promise(resolve=>window.release=resolve)
            }
            return reply
          }
        }""")
        page.locator('[data-page="customers"]').click()
        crm.get_by_label("查找客户").fill("样本")
        expect(crm.locator("tbody tr")).to_have_count(50)

        def interrupt(action, scope, label):
            page.evaluate("action=>{window.release=null;window.action=action}", action)
            click(scope,label)
            page.wait_for_function("() => !!window.release")

        def finish(scope, label, alert):
            before=len(downloads)
            page.evaluate("() => window.release()")
            expect(alert).to_contain_text("读取期间资料已变化")
            assert len(downloads)==before
            with page.expect_download() as saved:
                click(scope,label)
            return read(saved.value.path().read_text(encoding="utf-8-sig"))

        for mode, writer, city, size in [("current",other,"筛选复核",1001),("all",page,"全量复核",1002)]:
            click(crm,"文件")
            dialog.get_by_label("导出范围").select_option(mode)
            dialog.get_by_label("文件类型").select_option("csv")
            interrupt('customers.list',dialog,'保存文件')
            writer.evaluate("""async city=>{
              const {rows:[r]}=await local('customers.list',{q:'样本1000'})
              await local('customers.save',{id:r.id,version:r.version,city})
            }""",city)
            records=finish(dialog,'保存文件',dialog.get_by_role('alert'))
            assert len(records)==len({r['手机号'] for r in records})==size
            assert next(r['城市'] for r in records if r['姓名']=='样本1000')==city
            expect(page.locator("dialog[open]")).to_have_count(0)

        page.locator('nav [data-page=groups]').click()
        expect(group.locator(".grp-main tbody tr")).to_have_count(50)
        interrupt('groups.list',group,'导出筛选结果')
        other.evaluate("""() => local('groups.save',{
          id:1,version:1,name:'已更新群名称',externalId:'batch-room'})""")
        rows=finish(group,'导出筛选结果',page.locator('.notice'))
        assert len(rows)==len({r['号码'] for r in rows})==1001
        assert {r['群名称'] for r in rows}=={'已更新群名称'}

        click(group,'进退动态')
        interrupt('groups.list',group,'确认筛选内全部提醒')
        other.evaluate("""() => local('groups.event',{
          groupId:1,source:'e2',kind:'leave',phone:'0960010001',stamp:'2025-01-03 12:00:00'})""")
        page.evaluate("() => window.release()")
        expect(page.locator('.notice')).to_contain_text("读取期间资料已变化")
        count="() => local('groups.list',{groupId:1,tab:'events',status:'notice'}).then(r=>r.total)"
        assert page.evaluate(count)==2
        click(group,'确认筛选内全部提醒')
        expect(group.get_by_role("button",name="确认筛选内全部提醒")).to_have_count(0)
        assert page.evaluate(count)==0
        print('Interrupted filtered, full and group exports; 1001/1002/1001 unique records; changed alert set protected and retried')


if __name__=='__main__':
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        expect.set_options(timeout=20000)
        browser=pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True,viewport={"width":1440,"height":900}),home)
        browser.close()
