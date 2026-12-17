"""Verify saved layout, alert routing and idle lock in a private local workspace."""
import shutil
import tempfile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def check(context, root, create):
    page, process, errors = connect(context, root)
    page.set_default_timeout(15000)
    find = page.locator
    dialog = find('dialog[open]')

    def click(label):
        page.get_by_role("button", name=label, exact=True).click()

    try:
        secret = 'example-12345'
        find("input[name=password]").fill(secret)
        if create:
            find("input[name=confirm]").fill(secret)
            click("创建并进入")
            click("工作区设置")
            page.get_by_label("工作区名称").fill("本机验收")
            page.get_by_label("管理员称呼").fill("体验员")
            page.get_by_label("启动页面").select_option("analytics")
            page.get_by_label("无操作后自动锁定").select_option("5")
            page.get_by_label("在本机显示消息、群组和跟进通知").check()
            # Generate a local avatar via the test page's own user interface.
            avatar = dialog.locator('h2').first.screenshot()
            page.get_by_label('管理员头像').set_input_files(dict(name='local.png',mimeType='image/png',buffer=avatar))
            expect(find('.desk-photo img')).to_be_visible()
            click("外观与布局")
            click("展开侧栏")
            dialog.get_by_label("样式").select_option("chroma")
            click("布局预设")
            page.get_by_placeholder("预设名称").fill("开会")
            click("保存当前布局")
            click("保存设置")
            expect(find(".shell.layout-left.tone-chroma")).to_be_visible()
            click("提醒中心")
            click("15 分钟后提醒")
            expect(dialog).to_contain_text("跟进提醒暂停至")
            page.keyboard.press("Escape")
            page.keyboard.press("Control+l")
        else:
            click("解锁并进入")
            expect(find('.shell.layout-left.tone-chroma')).to_be_visible()
            expect(find('.workspace-name')).to_have_text('本机验收')
            expect(find('.profile img')).to_be_visible()
            expect(find('.screen:visible')).to_have_attribute("data-screen","analytics")
            click("提醒中心")
            click("恢复提醒")
            expect(dialog).to_contain_text("15 分钟后提醒")
            page.keyboard.press("Escape")
            page.evaluate("window.dispatchEvent(new CustomEvent('nexus-activate',{detail:{dueDay:'today'}}))")
            expect(find('.screen:visible')).to_have_attribute("data-screen","tasks")
            click("工作区设置")
            click('移除头像')
            click("外观与布局")
            click("恢复默认布局")
            click("布局预设")
            click("使用")
            click("保存设置")
            expect(find(".profile img")).to_have_count(0)
            expect(find(".shell.layout-left.tone-chroma")).to_be_visible()
            page.evaluate("""()=>{
              const now=Date.now.bind(Date)
              Date.now=()=>now()+301000
              window.dispatchEvent(new Event('focus'))
            }""")
        expect(find('.entry input[name=password]')).to_be_visible(timeout=16000)
        expect(find('.profile')).to_have_count(0)
        assert not errors, errors
    except Exception:
        if shots:
            page.screenshot(path=shots/'settings-failed.png')
        print(errors,find('body').inner_text()[-490:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


with tempfile.TemporaryDirectory() as tmp, sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
    context = browser.new_context(offline=True, color_scheme="light", viewport={"width":1440,"height":900})
    check(context,tmp,True)
    check(context,tmp,False)
    browser.close()
    print("Profile, preset, launch route, notification deferral, restart and idle lock passed")
