"""Local address book, anchored history, attachment search and ambiguous write recovery."""
import shutil
import tempfile

from roster_ui import group_chat_ui
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def check(context, root, create):
    page, process, errors = connect(context, root)
    page.set_default_timeout(15000)
    chat = page.locator('[data-screen="chat"]')
    dialog = page.locator("dialog[open]").last
    rows = dialog.locator(".chat-book-list article")
    query = dialog.get_by_label("查找通讯录")
    seats = dialog.get_by_label("通讯录助理")
    composer = chat.locator(".compose textarea")

    def click(label, inside=chat):
        inside.get_by_role("button", name=label, exact=True).click()

    def capture(name):
        if shots:
            page.mouse.move(1, 1)
            page.evaluate("document.fonts.ready")
            page.screenshot(path=shots / (name + ".png"))

    def records(query):
        return page.evaluate("query=>local('workspace.directory',{view:'messages',query})", query)["total"]

    try:
        # Only suppress a requested reply after the actual encrypted write succeeds.
        page.evaluate("""() => {
          const send=window.dispatch
          window.dispatch=async req=>{
            if(req.session)window.key=req.session
            const reply=await send(req)
            if(req.action==='workspace.record' && reply.result?.id && window.dropReply){
              window.dropReply=false
              return {id:req.id,error:'测试返回中断'}
            }
            return reply
          }
          window.local=async(action,args)=>{
            const reply=await send({session:window.key,id:100002,action,args})
            if(reply.error)throw Error(reply.error)
            return reply.result
          }
        }""")
        password = "only-local-directory-123"
        page.locator("input[name=password]").fill(password)
        if create:
            page.locator("input[name=confirm]").fill(password)
        click("创建并进入" if create else "解锁并进入", page)
        expect(page.locator(".demo-label")).to_have_text("本机加密")
        if create:
            for seat, name, phone in [("A", "合成客户甲", "096 7654 321"), ("B", "合成客户乙", "096 7654 322")]:
                group_chat_ui(page, name, phone, account=seat)
            page.evaluate("""async () => {
              const {threadId,customerId:id,version}=(await local('workspace.directory',{account:'A'})).rows[0]
              const photo='data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=='
              await local('customers.save',{id,version,photo,phone:'096 7654 321'})
              window.thread=threadId
              for(let i=0;i<145;i++){
                if(i===28)await local('assistant.file',{threadId,filename:'核对清单.txt',data:btoa('local item 42'),outgoing:true})
                await local('workspace.record',{threadId,text:i===26?'合成定位点':'演练第 '+i+' 条',outgoing:false})
              }
              await local('workspace.draft',{threadId,text:'助理甲的独立草稿'})
            }""")
            click("助理通讯录")
            click("新建会话", dialog)
            seats.select_option("B")
            query.fill("096-7654-321")
            expect(rows).to_have_count(1)
            click("建立会话", rows)
            expect(chat.locator(".identity h2")).to_have_text("合成客户甲")
            expect(chat.locator(".sender")).to_have_text("助理 B")
            expect(composer).to_have_value("")
            expect(chat.locator(".person .chat-thumbnail img")).to_have_count(2)
            click("查看客户头像")
            expect(dialog.locator("img")).to_have_attribute("src","data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==")
            page.keyboard.press("Escape")
            click("助理通讯录")
            dialog.locator(".chat-invite summary").click()
            page.evaluate("Object.defineProperty(navigator,'clipboard',{value:null})")
            click("复制邀请文案", dialog)
            expect(dialog).to_contain_text("请手动复制")
            assert dialog.get_by_label("邀请文案").evaluate("e=>e.selectionEnd-e.selectionStart===e.value.length")
            dialog.locator(".chat-invite summary").click()
            dialog.get_by_label("多助理同客").check()
            expect(rows).to_have_count(2)
            expect(rows.first).to_contain_text("原号 096 7654 321")
            capture("chat-contacts")
            seats.select_option("B")
            expect(rows).to_have_count(1)
            expect(rows).to_contain_text("助理 B")
            click("消息", dialog)
            query.fill("合成定位点")
            expect(dialog).to_contain_text("没有匹配的记录")
            seats.select_option("A")
            expect(rows).to_have_count(1)
            click("定位原文", rows)
            expect(chat.locator(".sender")).to_have_text("助理 A")
            expect(chat.locator(".chat-anchor")).to_contain_text("合成定位点")
            expect(chat.locator(".chat-anchor")).to_be_in_viewport()
            expect(chat.locator(".messages")).to_contain_text("演练第 25 条")
            expect(chat.locator(".messages")).to_contain_text("演练第 27 条")
            expect(composer).to_have_value("助理甲的独立草稿")
            assert page.evaluate("async()=> (await local('workspace.snapshot',{threadId:window.thread})).contacts[0].unread")
            capture("chat-anchor")
            click("助理通讯录")
            click("附件", dialog)
            query.fill("清单")
            expect(rows).to_have_count(1)
            click("定位原文", rows)
            click("查看附件", chat.locator(".chat-anchor"))
            expect(dialog).to_contain_text("local item 42")
            page.keyboard.press("Escape")
            click("当前为历史上下文 · 返回最新消息")
            expect(chat.locator(".messages")).to_contain_text("演练第 144 条")
            expect(chat.locator(".chat-anchor")).to_have_count(0)
            click("助理通讯录")
            click("待处理草稿", dialog)
            expect(rows).to_have_count(1)
            expect(rows).to_contain_text("助理甲的独立草稿")
            click("核对草稿", rows)
            for outgoing, content in [(False, "未收到确认的来信"), (True, "未收到确认的回复")]:
                if not outgoing:
                    click("记录来信")
                composer.fill(content)
                page.evaluate("window.dropReply=true")
                click("记录回复" if outgoing else "保存来信")
                expect(chat.locator(".chat-write")).to_contain_text("测试返回中断")
                expect(composer).to_have_value(content)
                assert records(content)==1
                if outgoing:
                    click("重试保存")
                else:
                    # Reopen after an ambiguous write. Retry the original incoming operation only.
                    current = chat.locator('.person[aria-current]')
                    title = current.get_attribute("title")
                    chat.locator(".person:not([aria-current])").first.click()
                    expect(composer).not_to_have_value(content)
                    chat.get_by_title(title, exact=True).click()
                    expect(composer).to_have_value(content)
                    click("保存来信")
                expect(chat.locator(".chat-write")).to_have_count(0)
                expect(composer).to_have_value("" if outgoing else "助理甲的独立草稿")
                assert records(content)==1
        else:
            page.locator('[data-tab="chat"]').click()
            click("助理通讯录")
            click("消息", dialog)
            query.fill("演练第")
            expect(rows).to_have_count(40)
            click("下一页", dialog)
            expect(dialog).to_contain_text("41 – 80 / 144")
            query.fill("未收到确认")
            expect(rows).to_have_count(2)
            click("待处理草稿", dialog)
            expect(dialog).to_contain_text("暂无待处理的草稿")
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(10)


with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
    ctx = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
    check(ctx, home, True)
    check(ctx, home, False)
    browser.close()
    print("Local directory, account-safe history, file lookup, lost replies and encrypted restart passed")
