"""A conflicting draft survives navigation, immediate lock and process restart in the same SQLCipher database."""
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots
from roster_ui import group_chat_ui


def click(page, label):
    page.get_by_role("button", name=label, exact=True).click()


def open_window(context, home, create=False):
    p, proc, errors = connect(context, home)
    p.set_default_timeout(18000)
    p.evaluate("""() => {
      const send=window.dispatch
      window.dispatch=async req=>{
        if (req.session) window.key=req.session
        const reply=await send(req)
        if(req.action==='workspace.draft'&&reply.result&&!reply.result.draftConflict)window.saved=req.args.text
        return reply
      }
      window.local=async(action,args)=>{
        const r=await send({action,args,session:window.key,id:100048})
        if(r.error)throw Error(r.error)
        return r.result
      }
    }""")
    for field in ["password","confirm"] if create else ["password"]:
        p.locator(".entry input[name="+field+"]").fill("local-copies-only")
    click(p, "创建并进入" if create else "解锁并进入")
    expect(p.locator(".demo-label")).to_have_text("本机加密")
    if create:
        for n,phone in [("甲","0980003361"),("乙","0980003362")]:
            group_chat_ui(p, "独立会话"+n, phone)
            expect(p.locator(".identity h2")).to_have_text("独立会话"+n)
    else:
        p.locator('[data-tab="chat"]').click()
    switch(p, "甲")
    return p, proc, errors


def switch(p, person):
    p.locator(".person").filter(has_text="独立会话"+person).click()
    expect(p.locator(".identity h2")).to_have_text("独立会话"+person)
    expect(draft(p)).to_be_enabled()


def draft(p):
    return p.locator(".compose>textarea")


def save(p, text):
    draft(p).fill(text)
    p.wait_for_function("value=>window.saved===value",arg=text)


def close_window(instance):
    page, process, errors = instance
    page.close()
    process.stdin.close()
    process.wait(10)
    assert not errors, errors


def exercise(context, home):
    first = open_window(context, home, True)
    second = open_window(context, home)
    a, b = first[0], second[0]
    try:
        save(a, "原始文字")
        draft(b).fill("并发修改")
        expect(b.locator(".chat-write")).to_contain_text("尚未保存")
        draft(b).fill("切人前最后一次修改")
        switch(b, "乙")
        expect(b.locator(".chat-recover")).to_have_count(0)
        expect(draft(b)).to_have_value("")
        switch(b, "甲")
        expect(draft(b)).to_have_value("原始文字")
        click(b, "找回草稿副本 · 1")
        expect(b.get_by_label("冲突草稿文字")).to_have_value("切人前最后一次修改")
        expect(b.get_by_role("button",name="恢复到空白草稿")).to_be_disabled()
        b.keyboard.press("Escape")
        save(a, "第二份共享文字")
        draft(b).fill("再次冲突")
        expect(b.locator(".chat-write")).to_contain_text("尚未保存")
        # Deliberately lock before the 350 ms debounce has expired.
        draft(b).fill("锁屏前最后文字\n内容仍在")
        b.keyboard.press("Control+l")
        expect(b.locator(".entry input[name=password]")).to_be_visible()
        expect(b.locator("body")).not_to_contain_text("锁屏前最后文字")
        close_window(second)
        second = None
        expect(draft(a)).to_have_value("第二份共享文字")
        save(a, "")
        second = open_window(context, home)
        b = second[0]
        click(b, "助理通讯录")
        click(b, "冲突副本")
        expect(b.locator(".chat-book-list article")).to_have_count(2)
        b.keyboard.press("Escape")
        click(b, "找回草稿副本 · 2")
        rows=b.locator("dialog .as-form>section")
        expect(rows.first.locator("textarea")).to_have_value("锁屏前最后文字\n内容仍在")
        assert b.locator("dialog[open]").evaluate("e=>e.scrollWidth<=e.clientWidth+1")
        if shots:
            b.screenshot(path=shots/"conflict-copies.png")
        save(a, "恢复前其他窗口又写入")
        click(rows.first, "恢复到空白草稿")
        expect(b.locator('dialog [role=alert]')).to_contain_text("副本仍保留")
        expect(draft(a)).to_have_value("恢复前其他窗口又写入")
        save(a, "")
        click(rows.last, "删除副本")
        click(rows.last, "确认删除副本")
        expect(rows).to_have_count(1)
        click(rows, "恢复到空白草稿")
        expect(draft(b)).to_have_value("锁屏前最后文字\n内容仍在")
        expect(b.locator(".chat-recover")).to_have_count(0)
        switch(b, "乙")
        switch(b, "甲")
        expect(draft(b)).to_have_value("锁屏前最后文字\n内容仍在")
        # A room uses its independent role/account/generation and never creates CRM records.
        b.evaluate("""async()=>{
          await local('maintenance.account',{role:'support',operation:'bind',scope:'all',code:'S1',binding:'测试客服'})
          window.room={role:'support',account:'S1',...await local('assistant.room',{role:'support',account:'S1',op:'create',name:'客服演练群'})}
        }""")
        b.keyboard.press("Alt+2")
        b.locator(".person").filter(has_text="客服演练群").click()
        expect(draft(b)).to_be_enabled()
        b.evaluate("()=>local('assistant.room',{...room,op:'draft',text:'先前群稿'})")
        draft(b).fill("另一份群稿")
        expect(b.locator(".chat-write")).to_contain_text("尚未保存")
        draft(b).fill("切账号前群稿")
        b.keyboard.press("Alt+1")
        expect(b.locator(".chat-recover")).to_have_count(0)
        b.keyboard.press("Alt+2")
        b.get_by_label("最近会话筛选").select_option("draft")
        click(b, "刷新记录")
        b.locator(".person").filter(has_text="客服演练群").click()
        expect(draft(b)).to_have_value("先前群稿")
        click(b, "找回草稿副本 · 1")
        expect(b.get_by_label("冲突草稿文字")).to_have_value("切账号前群稿")
    except Exception:
        print(b.locator("body").inner_text()[-900:] if not b.is_closed() else "Closed")
        raise
    finally:
        if second:
            close_window(second)
        close_window(first)


with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
    expect.set_options(timeout=15000)
    browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
    exercise(browser.new_context(offline=True,viewport={"width":1440,"height":900}), home)
    browser.close()
    print("Isolated conflict copies, last edits before navigation/lock, restart, restore race and room scope passed")
