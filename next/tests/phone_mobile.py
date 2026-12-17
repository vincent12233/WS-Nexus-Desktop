"""Android viewport, offline file round trip and encrypted desktop handoff. All records are synthetic."""
import os
import shutil
from pathlib import Path
from tempfile import TemporaryDirectory
from playwright.sync_api import expect, sync_playwright
from desktop import connect, root, shots

password = 'synthetic-only-26'


def click(panel, text):
    panel.get_by_role("button", name=text, exact=True).click()


def mobile(browser, folder):
    ctx = browser.new_context(viewport={"width": 390, "height": 844}, is_mobile=True, has_touch=True)
    p = ctx.new_page()
    p.set_default_timeout(18000)
    errors = []
    p.on("pageerror", lambda e: errors.append(str(e)))
    url = os.environ.get("NEXUS_PHONE_URL")
    if not url:
        url = "https://ws-nexus.invalid/phone"
        p.route(url, lambda route: route.fulfill(path=root / "ui/dist/WS-Nexus-Mobile.html",content_type="text/html; charset=utf-8"))
    p.goto(url)
    assert p.evaluate('!!crypto.subtle')
    assert "connect-src" not in p.locator('meta[http-equiv="Content-Security-Policy"]').get_attribute('content')
    p.on("request", lambda q: errors.append(q.method))
    ctx.set_offline(True)
    pick = p.locator('input[type=file]')
    field = p.get_by_label('手机文件密码')

    def capture(name):
        for width in (320, 360, 412, 390):
            p.set_viewport_size({"width": width, "height": 844})
            assert p.evaluate('document.documentElement.scrollWidth<=innerWidth+1'), (name, width)
        p.evaluate('window.scrollTo(0,0)')
        if shots:
            p.screenshot(path=shots / (name+'.png'))

    def save(name, hidden):
        p.locator('[name=password]').fill(password)
        p.locator('[name=again]').fill(password)
        p.get_by_role("checkbox").check()
        target = Path(folder) / (name+".wsphone")
        with p.expect_download() as download:
            click(p, "下载加密文件")
        download.value.save_as(target)
        assert target.read_bytes().startswith(b"WSN1") and hidden.encode() not in target.read_bytes()
        click(p, "清空本页")
        return target

    capture("phone-start")
    click(p, "使用虚构示例")
    p.get_by_label("哪位是客户").select_option(label="+12025550101")
    click(p, "预览私聊")
    expect(p.locator(".message")).to_have_count(3)
    click(p, "客户来信")
    expect(p.locator(".message")).to_have_count(1)
    click(p, "助理回复")
    expect(p.locator(".message")).to_have_count(2)
    click(p, "全部文字")
    capture("phone-chat")
    chat = save("conversation", "+12025550101")
    pick.set_input_files(chat)
    field.fill("wrong-secret-26")
    click(p, "解锁文件")
    expect(p.get_by_role("alert")).to_contain_text("密码不正确")
    expect(p.locator(".message")).to_have_count(0)
    field.fill(password)
    click(p, "解锁文件")
    expect(p.get_by_label("客户号码")).to_have_value("+12025550101")
    click(p, "预览私聊")
    p.get_by_label("查找记录").fill("周三")
    expect(p.locator(".message")).to_have_count(1)
    click(p, "清空本页")
    click(p, "独立号码")
    click(p, "使用虚构示例")
    states=p.locator(".states b")
    expect(states).to_have_text(["4","1","0","0","2","1"])
    p.locator(".record").nth(2).click()
    p.get_by_role("dialog").get_by_label("手机号码").fill("0980007890")
    click(p,"保存修改")
    expect(states).to_have_text(["4","3","0","0","0","1"])
    click(p,"追加号码")
    p.get_by_label("粘贴新号码").fill("多开手机1\n001   0980001234   助理\n005   0999999999   客服")
    click(p,"追加并核对")
    expect(states).to_have_text(["6","4","0","1","0","1"])
    p.locator(".states button").filter(has_text="重复").click()
    click(p,"保留首条，移除 1 条完全重复记录")
    expect(states).to_have_text(["5","4","0","0","0","1"])
    click(p,"撤销上一步")
    expect(states).to_have_text(["6","4","0","1","0","1"])
    revised=save("revised","0999999999")
    pick.set_input_files(revised)
    field.fill(password)
    click(p,"解锁文件")
    expect(states).to_have_text(["6","4","0","1","0","1"])
    expect(p.locator(".record").nth(2)).to_contain_text("0980007890")
    click(p, "清空本页")
    card = "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:示例\r\nTEL:0960001234\r\nTEL:0960001234\r\nEND:VCARD"
    pick.set_input_files(dict(name="demo.vcf", mimeType="text/vcard", buffer=card.encode()))
    expect(states).to_have_text(["2","1","0","1","0","0"])
    capture("phone-numbers")
    nums = save("phones","0960001234")
    pick.set_input_files(nums)
    field.fill(password)
    click(p, "解锁文件")
    expect(p.locator(".record")).to_have_count(2)
    assert not errors, errors
    ctx.close()
    return chat, nums


def desktop(browser, folder, chat, nums):
    ctx = browser.new_context(viewport={"width":1440,"height":900}, offline=True)
    page, process, errors = connect(ctx, folder, secure=True)
    page.set_default_timeout(18000)
    panel = page.locator("[data-screen=enrich]")
    try:
        for key in ("password","confirm"):
            page.locator("input[name="+key+"]").fill(password)
        click(page,"创建并进入")
        click(page,"更多模块")
        page.locator("[data-launch=enrich]").click()
        click(panel,"导入私聊")
        click(panel,"登记普通助理")
        click(page,"新增账号")
        dialog=page.locator("dialog[open]")
        dialog.get_by_label("独立账号编号").fill("A")
        dialog.get_by_label("绑定名称").fill("虚构助理")
        dialog.get_by_label("授权接收范围").select_option("all")
        click(dialog,"登记本机绑定")
        click(page,"导入此助理私聊")
        expect(panel.get_by_label("原助理账号")).to_have_value("A")
        click(panel,"WhatsApp 私聊 TXT")
        click(panel,"开启私聊归档")
        dialog.get_by_label("允许导入一对一聊天记录").check()
        click(dialog,"保存设置")
        panel.get_by_label("选择 WhatsApp TXT 文件").set_input_files(chat)
        panel.get_by_label("手机文件密码").fill(password)
        click(panel,"解锁文件")
        expect(panel.get_by_label("对方号码")).to_have_value("+12025550101")
        click(panel,"预览归档")
        panel.get_by_label("我已确认这是助理").check()
        click(panel,"保存 3 条")
        expect(page.locator(".notice")).to_contain_text("待关联 3 条")
        page.locator("[data-tab=phone]").click()
        ledger=page.locator(".registry")
        click(ledger,"批量导入")
        ledger.locator(".source textarea").fill("0960001234")
        ledger.locator(".source input[type=file]").set_input_files(nums)
        dialog.get_by_label("手机文件密码").fill(password)
        click(dialog,"解锁文件")
        click(dialog,"追加并核对")
        expect(ledger.locator(".source textarea")).to_have_value("手机位置\t编号\t手机号码\t所属角色\t接码渠道\t备注\n\t\t0960001234\t\t\t\n\t\t0960001234\t\t\t示例\n\t\t0960001234\t\t\t示例")
        click(ledger,"确认导入 1 条")
        expect(ledger).to_contain_text("0960001234")
        assert not errors,errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)
        ctx.close()


if __name__ == '__main__':
    expect.set_options(timeout=18000)
    with TemporaryDirectory() as folder, sync_playwright() as pw:
        b=pw.chromium.launch(executable_path=shutil.which("chromium"))
        chat, nums=mobile(b,folder)
        print("Mobile: no requests, isolated numbers, wrong password and encrypted reopen passed.")
        desktop(b,folder,chat,nums)
        print("Desktop: both mobile files opened and saved separately into SQLCipher.")
        b.close()
