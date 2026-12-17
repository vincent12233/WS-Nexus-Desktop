"""Only generated directory and membership data. Uses .NET over the offline desktop pipe."""
from io import BytesIO
from base64 import b64decode
import shutil
import tempfile
from zipfile import ZipFile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots
from chat_cards import flat_png


def fill_template(template):
    data = BytesIO()
    values = [["群标识","群名称","建档渠道"],["room-1","同名测试","门店"],["room-2","同名测试","其他"],["","同名测试","未知"]]
    payload = "".join(f'<row r="{i}">' + "".join(f'<c t="inlineStr"><is><t>{s}</t></is></c>' for s in row)
                      + '</row>' for i, row in enumerate(values, 1))
    with ZipFile(template) as before, ZipFile(data,"w") as after:
        for filename in before.namelist():
            xml = before.read(filename)
            if filename.endswith('sheet1.xml'):
                xml = xml.split(b'<sheetData>')[0]+b'<sheetData>'+payload.encode()+b'</sheetData></worksheet>'
            after.writestr(filename, xml)
    return {"name":"群目录.xlsx","buffer":data.getvalue(),"mimeType":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"}


def check(ctx, home):
    page, proc, errors = connect(ctx, home)
    page.set_default_timeout(15000)
    modal=page.locator('dialog[open]').last
    group=page.locator('.grp:visible')
    members=group.locator('.module-table:visible tbody tr')
    def click(name, scope=page):
        scope.get_by_role('button',name=name,exact=True).click()
    def preview():
        click('预览',modal)
        expect(modal.locator('.grp-report')).to_be_visible(timeout=15000)
    try:
        page.locator('input[name=password]').fill('offline-roster-123')
        page.locator('input[name=confirm]').fill('offline-roster-123')
        click('创建并进入')
        page.locator('nav [data-page=groups]').click()
        click('导入群表',group)
        with page.expect_download() as download:
            click('群目录模板',modal)
        modal.locator('input[type=file]').set_input_files(fill_template(download.value.path()))
        preview()
        expect(modal).to_contain_text('群组变更 2')
        if shots: page.screenshot(path=shots / "group-preview.png")
        expect(modal).to_contain_text('缺少稳定群标识')
        expect(group.locator('.grp-links button')).to_have_count(0)
        modal.get_by_role('button',name='确认写入').click()
        expect(group.locator('.grp-links button')).to_have_count(2)
        group.locator('.grp-links button').filter(has_text='room-1').click()
        expect(group.locator('.grp-main')).to_contain_text('room-1')
        click('录入名册',group)
        modal.get_by_label('群组资料').fill("姓名,手机号,成员标识,角色\n甲,0998888777,A,管理员\n乙,,B,成员\n丙,,C,成员\n甲,0998888777,A,管理员")
        preview()
        expect(modal).to_contain_text('待核对 2')
        expect(modal).to_contain_text('重复的名册')
        modal.get_by_role('button',name='确认写入').click()
        expect(members).to_have_count(2)
        group.get_by_label('全选本页').check()
        click('批量核实身份',group)
        modal.locator('input').nth(0).fill('0982222222')
        modal.locator('input').nth(1).fill('0983333333')
        preview()
        modal.get_by_role('button',name='确认写入').click()
        expect(members).to_have_count(3)
        click('甲',group)
        expect(modal).to_contain_text('门店')
        click('时间线',modal)
        expect(modal).to_contain_text('初始名册')
        click('返回来源',modal)
        expect(members).to_have_count(3)
        group.get_by_label('选择甲').check()
        click('排除所选号码',group)
        expect(modal.locator('textarea')).to_have_value('0998888777')
        click('预览',modal)
        expect(modal).to_contain_text('可处理 1')
        modal.get_by_role('button',name='确认写入').click()
        expect(page.locator('dialog[open]')).to_have_count(0)
        click('录入名册',group)
        modal.get_by_label('群组资料').fill('姓名\t号码\n"甲,别名"\t0998888777')
        preview()
        expect(modal).to_contain_text('已排除')
        expect(modal).to_contain_text('新建档案 0')
        click('确认写入 1 行',modal)
        expect(modal).to_have_count(0)
        expect(members).to_have_count(3)
        expect(group.locator('.grp-main tbody')).not_to_contain_text('甲,别名')
        click('人工登记',group)
        modal.locator('input[name=phone]').fill('0998888666')
        modal.locator('input[name=name]').fill('小夏')
        photo=flat_png()
        modal.locator('input[name=photo]').set_input_files(
            dict(name='avatar.png',mimeType='image/png',buffer=b64decode(photo.split(',')[1])))
        click('保存',modal)
        expect(modal).to_have_count(0)
        click('群组设置',group)
        modal.get_by_label('建档渠道').fill('试听课')
        click('保存',modal)
        expect(group.locator('.grp-main')).to_contain_text('试听课')
        click('成员名册',group)
        click('小夏',group)
        expect(modal.locator('.crm-grid')).to_contain_text('试听课')
        expect(modal.locator('.crm-person img')).to_have_attribute('src',photo)
        assert not errors,errors
        print("Offline groups: Excel directory, same names, membership, identity, history, exclusions and partial list passed")
    except Exception:
        print(page.locator('body').inner_text()[-900:], errors)
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser=pw.chromium.launch(executable_path=shutil.which('chromium'))
        check(browser.new_context(offline=True, viewport={'width':1440,'height':900}), home)
        browser.close()
