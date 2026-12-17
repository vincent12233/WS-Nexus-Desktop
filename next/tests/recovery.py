"""Offline receiving, batch retry, and reconciliation using the desktop bridge."""
import json
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def exercise(ctx, tmp):
    page, process, errors = connect(ctx, tmp)
    page.set_default_timeout(12000)
    find = page.locator

    def click(name):
        page.get_by_role('button', name=name, exact=True).click()

    def snap(name):
        if shots:
            page.mouse.move(1, 1)
            page.wait_for_timeout(150)
            page.screenshot(path=shots / (name + '.png'))

    def choose(field, content):
        page.get_by_label(field).set_input_files({
            'name': '本地记录.json', 'mimeType': 'application/json', 'buffer': content,
        })

    try:
        # A shortcut dispatched as soon as the workspace appears must reach its handler.
        page.evaluate("""() => {
          const observer=new MutationObserver(()=>{
            if (!document.querySelector('.overview')) return
            observer.disconnect()
            document.body.dispatchEvent(new KeyboardEvent('keydown',{key:'k',ctrlKey:true,bubbles:true}))
          })
          observer.observe(document.body,{childList:true,subtree:true})
        }""")
        click('打开示例工作区')
        expect(find('.overview')).to_be_visible()
        search = page.get_by_label('搜索模块或客户')
        expect(search).to_be_visible()
        page.keyboard.press('Escape')
        expect(search).to_have_count(0)
        page.keyboard.press('Control+k')
        search.fill('Riya')
        expect(find('.desk-hits button').first).to_be_visible()
        search.fill('自动化中心')
        expect(find('.desk-hits button')).to_have_count(0)
        search.press('ArrowDown')
        expect(find('[data-launch=automation]')).to_be_focused()
        page.keyboard.press('Enter')
        click('本地接收')
        page.get_by_label('接收账号').select_option(label='监控号')
        expect(page.get_by_label('手动选择 JSON')).to_be_enabled()
        choose('手动选择 JSON', b'[bad')
        expect(find('.screen:visible [role=alert]')).to_contain_text('回滚')
        click('查看批次')
        click('重新选择文件')
        expect(find('dialog')).to_contain_text('监控号')
        expect(page.get_by_role('button', name='确认重试')).to_be_disabled()
        choose('选择修正后的文件', b'[]')
        click('确认重试')
        expect(find('.screen:visible [role=alert]')).to_contain_text('回滚')
        expect(find('.screen:visible tbody tr')).to_have_count(1)
        expect(find('.screen:visible tbody tr')).to_contain_text('尝试 2 次 · 本批未写入')
        click('重新选择文件')
        source = {'group': 'demo-1', 'type': '进群', 'member': 'demo-contact-7', 'name': '样例成员'}
        rows = [{**source, 'id': str(i), 'at': '2026-01-09 09:0' + str(i)} for i in (1, 2)]
        choose('选择修正后的文件', json.dumps(rows).encode())
        snap('retry')
        click('确认重试')
        expect(find('.screen:visible tbody')).to_contain_text('已恢复')
        expect(find('.screen:visible tbody')).to_contain_text('已处理')
        click('更多模块')
        find('[data-launch=analytics]').click()
        click('群组入金明细')
        find('.report-people button').filter(has_text='待核对成员').click()
        expect(find('.reports tbody tr')).to_have_count(1)
        expect(find('.reports tbody')).to_contain_text('demo-contact-7')
        snap('pending-identities')
        with page.expect_download() as saved:
            click('导出全部结果')
        assert saved.value.path().read_bytes().startswith(b'PK')
        click('前往核对')
        expect(find('.grp-main tbody')).to_contain_text('样例成员')
        page.keyboard.press('Alt+ArrowLeft')
        expect(find('.reports tbody')).to_contain_text('demo-contact-7')
        click('返回群组入金明细')
        expect(find('.report-people')).to_contain_text('待核对成员')
        assert not errors, errors
        print('Batch retry, member identity report, export and return navigation passed.')
    except Exception:
        print(errors, find('body').inner_text()[-800:])
        snap('recovery-error')
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


with tempfile.TemporaryDirectory() as tmp, sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=shutil.which('chromium'))
    exercise(browser.new_context(offline=True, color_scheme='light', viewport={'width': 1440, 'height': 900}), tmp)
    browser.close()
