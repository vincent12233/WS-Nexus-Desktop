"""Exercise the private HTTP trial with two independent tabs and disposable inputs."""
import shutil
import sys
from pathlib import Path
from roster_ui import group_chat_ui
from playwright.sync_api import sync_playwright, expect

origin = sys.argv[1].rstrip('/')
shots = Path(sys.argv[2]) if len(sys.argv)>2 else None
if shots:
    shots.mkdir(parents=True, exist_ok=True)
expect.set_options(timeout=16000)


def click(page, label):
    page.get_by_role("button",name=label,exact=True).click()


def show(page, name):
    if shots:
        page.mouse.move(1,1)
        page.screenshot(path=shots/(name+".png"))


def exercise(context):
    errors=[]
    a,b = context.new_page(),context.new_page()
    for page in (a,b):
        page.on('pageerror',lambda problem:errors.append(str(problem)))
        page.on('response', lambda r: errors.append((r.url,r.status)) if r.status>=400 else None)
        page.goto(origin+'/try')
        expect(page.locator('.trial-notice')).to_be_visible()
        expect(page.locator("input[type=password]")).to_have_count(0)
    show(a,"trial-entry")
    click(a,"打开示例工作区")
    expect(a.locator(".metrics strong")).to_have_text(["7","1","36"])
    show(a,"trial-home")
    a.locator(".metrics button").first.click()
    expect(a.locator('.reports tbody tr')).to_have_count(7)
    a.keyboard.press("Alt+ArrowLeft")
    a.locator(".metrics button").nth(1).click()
    expect(a.locator('.mt tbody tr')).to_have_count(1)
    expect(a.locator('.mt tbody')).to_contain_text("Neha")
    a.keyboard.press("Alt+ArrowLeft")
    a.locator(".inbox .review").first.click()
    click(a, "确认更新")
    expect(a.locator('.details dl')).to_contain_text("孟买")
    a.locator("[data-tab=home]").click()
    expect(a.locator(".metrics strong").nth(1)).to_have_text("2")
    a.locator(".metrics button").nth(1).click()
    expect(a.locator(".mt tbody tr")).to_have_count(2)
    expect(a.locator(".mt tbody")).to_contain_text("Riya")
    show(a,"trial-actions")
    click(b,"从空白工作区开始")
    expect(b.locator(".metrics strong")).to_have_text(["0","0","0"])
    group_chat_ui(b, "示例小林", "0960003321", channel="来源渠道")
    expect(b.locator(".identity h2")).to_have_text("示例小林")
    expect(b.get_by_role("button", name="添加草稿附件")).to_have_count(0)
    expect(b.get_by_role("button", name="插入常用语或附件")).to_be_enabled()
    click(b,"记录来信")
    b.locator(".compose textarea").fill("下周二方便回访")
    click(b,"保存来信")
    expect(b.locator(".messages")).to_contain_text("下周二方便回访")
    b.locator("[data-tab=phone]").click()
    expect(b.locator(".number-migrate")).to_have_count(0)
    click(b,"批量导入")
    expect(b.locator(".source textarea")).to_have_value("")
    b.locator(".source textarea").fill("多开手机1\n001   0960003321   助理\n002   0960003321   助理")
    expect(b.locator(".flag")).to_have_text(["新增","重复"])
    b.locator(".preview footer button").click()
    expect(b.locator(".ledger tbody tr")).to_have_count(1)
    b.locator("[data-tab=home]").click()
    expect(b.locator(".metrics strong")).to_have_text(["1","0","1"])
    b.locator(".metrics button").first.click()
    expect(b.locator(".reports tbody tr")).to_have_count(1)
    expect(b.locator(".reports tbody")).to_contain_text("示例小林")
    with b.expect_download() as download:
        click(b,"导出全部结果")
    assert download.value.path().read_bytes().startswith(b"PK")
    b.locator("[data-tab=phone]").click()
    click(b,"撤销导入")
    click(b,"确认撤销")
    expect(b.locator(".ledger tbody tr")).to_have_count(0)
    b.locator("[data-tab=chat]").click()
    expect(b.locator(".messages")).to_contain_text("下周二方便回访")
    b.locator('[data-page=customers]').click()
    customers=b.locator('[data-screen=customers]')
    expect(customers.locator(".crm-name")).to_have_count(1)
    customers.get_by_label("选择本页").check()
    click(customers,"安排跟进")
    dialog=b.locator("dialog[open]")
    dialog.get_by_label("任务名称",exact=True).fill("确认下周安排")
    click(dialog,"预览任务")
    click(dialog,"确认新增 1 项任务")
    tasks=b.locator("[data-screen=tasks]")
    row=tasks.locator(".module-table tbody tr").filter(has_text="示例小林")
    expect(row).to_have_count(1)
    click(row,"回访")
    dialog.get_by_label("实际跟进结果",exact=True).fill("下周再联系")
    click(dialog,"明天")
    click(dialog,"登记并改期")
    click(tasks,"七天内")
    expect(row).to_contain_text("下周再联系")
    show(b,"trial-visit")
    b.locator('[data-tab=home]').click()
    agenda=b.locator(".agenda-days button")
    expect(agenda.nth(1).locator("strong")).to_have_text("0")
    expect(agenda.nth(2).locator("strong")).to_have_text("1")
    expect(b.locator(".desk-visit")).to_contain_text("近七日回访 1")
    agenda.nth(2).click()
    expect(row).to_contain_text("下周再联系")
    click(b,"退出试用")
    click(b,"从空白工作区开始")
    expect(b.locator(".metrics strong")).to_have_text(["0","0","0"])
    click(b,"退出试用")
    a.locator('[data-tab=home]').click()
    expect(a.locator(".metrics strong")).to_have_text(["7","2","36"])
    click(a,"更多模块")
    a.locator('[data-launch=enrich]').click()
    click(a,"导入私聊")
    section=a.locator('[data-screen=enrich]')
    expect(section.locator('input[type=file]')).to_have_count(0)
    click(a,"载入示例私聊")
    expect(section).to_contain_text("文字 2 条")
    section.get_by_label("文件中哪位是客户").select_option("+12025550101")
    click(a,"开启私聊归档")
    a.get_by_label("允许导入一对一聊天记录").check()
    click(a,"保存设置")
    click(a,"预览归档")
    expect(section).to_contain_text("3 saal")
    section.get_by_label("我已确认这是助理").check()
    show(a,"trial-chat-export")
    click(a,"保存 2 条")
    click(a,"查看此助理的归档")
    expect(section.get_by_label("归档助理")).to_have_value("A")
    expect(section.locator(".as-counts strong").nth(1)).to_have_text("2")
    click(a,"退出试用")
    assert not errors,errors

    def send(action,token=None,**args):
        response=context.request.post(origin+"/trial/command",headers={"X-Nexus-Trial":"1"},
            data={"id":1,"session":token,"action":action,"args":args})
        assert response.status==200,response.status
        return response.json()
    token=send('session.demo',empty=True)['result']['session']
    for action in ('session.create','session.unlock','session.status','session.recovery','legacy.chunk','legacy.inspect','legacy.scope','legacy.page','legacy.roster','legacy.conversations','legacy.chatPreview','legacy.chatApply','catalogBridge.info','catalogBridge.start','catalogBridge.poll','catalogBridge.stop','legacy.cancel','update.check','update.download','update.poll','update.stop','maintenance.verifyBackup','maintenance.directory','maintenance.export','automation.feed','device.probe','device.info','device.poll','device.code','device.check','device.start','device.stop','model.preview','model.providers','model.discover','model.start','model.poll','model.stop'):
        assert "error" in send(action,token,folder="/tmp",authorize=True,account="",generation=0)
    for action in ('seat.directory','seat.refresh','seat.watch','seat.unwatch','seat.prepare','seat.send','seat.poll','seat.resolve',
                   'groupSync.start','groupSync.list','send.start','device.list'):
        assert '需要桌面版' in send(action,token).get('error',''), action
    assert "error" in send('workspace.snapshot',"invalid-session")
    assert "result" in send('session.lock',token)
    assert "error" in send('workspace.snapshot',token)
    print("Browser trial verified: real KPI rows, visit rescheduling, local messages, undo, Excel, isolation, lock, no desktop directory access.")


with sync_playwright() as pw:
    browser=pw.chromium.launch(executable_path=shutil.which('chromium'))
    ctx=browser.new_context(viewport={'width':1440,'height':900},color_scheme='light')
    try:
        exercise(ctx)
    except Exception:
        for page in ctx.pages:
            print(page.locator('body').inner_text()[-450:])
        raise
    finally:
        browser.close()
