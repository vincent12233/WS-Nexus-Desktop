"""Two independent desktop processes edit the same encrypted conversation."""
import shutil
import tempfile
from playwright.sync_api import expect, sync_playwright
from desktop import connect
from roster_ui import group_chat_ui


def click(page,name):
    page.get_by_role("button",name=name,exact=True).click()
def open_window(ctx,home,create=False):
    p,proc,errs=connect(ctx,home)
    d=p.locator
    secret="synthetic-1122"
    d(".entry input[name=password]").fill(secret)
    if create:d("input[name=confirm]").fill(secret)
    click(p,"创建并进入" if create else "解锁并进入")
    expect(d(".demo-label")).to_have_text("本机加密")
    if create:
        group_chat_ui(p,"客户甲","0980023456")
    else:d(".tabs button").nth(1).click()
    expect(d(".identity h2")).to_have_text("客户甲")
    expect(d(".compose textarea")).to_be_enabled()
    p.evaluate("""() => {
      const send = window.dispatch
      window.dispatch = async req => {
        const reply = await send(req)
        if (req.action === 'workspace.draft' && reply.result && !reply.result.draftConflict)
          window.savedText = req.args.text
        return reply
      }
    }""")
    return (p,proc,errs)
def switch_chat(p):
    p.locator('.tabs button').nth(0).click()
    p.locator('.tabs button').nth(1).click()
    expect(p.locator(".compose textarea")).to_be_enabled()
def draft(p):return p.locator(".compose textarea")
def save(page, text):
    draft(page).fill(text)
    page.wait_for_function("text => window.savedText === text",arg=text)

with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
    browser=pw.chromium.launch(executable_path=shutil.which("chromium"))
    ctx=browser.new_context(offline=True,viewport={"width":1440,"height":900})
    x=open_window(ctx,home,True)
    y=open_window(ctx,home)
    a,b=x[0],y[0]
    try:
        save(a,'甲稿\n123  ')
        draft(b).fill('乙稿')
        # Resolve the automatic save before clicking. A detected conflict opens the comparison itself.
        expect(b.locator(".chat-write")).to_contain_text("尚未保存")
        click(b,"记录回复")
        expect(draft(b)).to_have_value('乙稿')
        expect(b.locator(".message")).to_have_count(0)
        expect(b.locator("dialog textarea").first).to_have_value("甲稿\n123  ")
        expect(b.locator("dialog textarea").last).to_have_value("乙稿")
        save(a,'甲稿又变了')
        click(b,"用本窗口草稿覆盖")
        expect(b.locator(".chat-write")).to_contain_text("尚未保存")
        click(b,"核对草稿")
        expect(b.locator("dialog textarea").first).to_have_value("甲稿又变了")
        click(b,"采用已保存的草稿")
        expect(draft(b)).to_have_value("甲稿又变了")
        save(a,"真正提交的草稿")
        click(b,"记录回复")
        expect(b.locator(".chat-write")).to_contain_text("尚未保存")
        click(b,"核对草稿")
        expect(b.locator("dialog textarea").first).to_have_value("真正提交的草稿")
        click(b,"用本窗口草稿覆盖")
        expect(b.locator(".chat-write")).to_have_count(0)
        b.wait_for_function("() => window.savedText === '甲稿又变了'")
        switch_chat(a)
        expect(draft(a)).to_have_value("甲稿又变了")
        click(a,"记录回复")
        expect(a.locator(".message")).to_have_count(1)
        click(b,"记录回复")
        expect(b.locator(".chat-write")).to_contain_text("尚未保存")
        click(b,"核对草稿")
        expect(b.locator("dialog textarea").first).to_have_value("")
        click(b,"采用已保存的草稿")
        switch_chat(b)
        expect(b.locator(".message")).to_have_count(1)
        expect(draft(b)).to_have_value("")
        assert not x[2] and not y[2], (x[2],y[2])
        print("Two simultaneous windows: cross-save, conflict review, second-writer collision and duplicate outgoing passed")
    finally:
        for p,proc,_ in [x,y]:
            p.close()
            proc.stdin.close()
            proc.wait(10)
        browser.close()
