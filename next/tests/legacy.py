"""Offline re-import of generated WS and Zhike exports using the desktop bridge."""
import csv
from io import BytesIO, StringIO
from zipfile import ZipFile
import shutil
import tempfile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots

WS = "客户,原始号码,标准号码,职业,所在城市,年龄,是否股民 / 投资年限,备注,渠道,页面,助理,进群状态,客户阶段,热聊,VIP,群编号"
PERSON = "模拟甲,'+1 (202) 555-0101,'+12025550101,示例,演示城,33,是 · 5 年,客户备注,转介,首页,A,已入群,持续跟进,是,否,A03"
ZH = ("客户姓名,原始号码,标准号码,渠道,页面分类,跟进助理,进群状态,客户阶段,资质评级,热聊,VIP编号,是否股民,群编号,跟票,入金,入金金额,登记时间,最后跟进,下次跟进日期,备注\n"
      "模拟乙,'+91 0000000001,0000000001,单导,页面B,B,已入群,持续跟进,A,true,V001,是,B01,是,是,1089.20,2025-09-01,2025-10-01,,旧资料")


def ws(fields, values):
    return WS+",台账,业务编号,登记日期,业务内容,状态,"+fields+"\n"+PERSON+","+values


def workbook(source, text):
    data=BytesIO()
    rows=csv.reader(StringIO(text.replace("'+","+")))
    body=''.join(f'<row r="{i}">'+''.join(f'<c t="inlineStr"><is><t>{v}</t></is></c>' for v in row)+'</row>'
                 for i,row in enumerate(rows,1))
    with ZipFile(source) as template, ZipFile(data,'w') as result:
        for name in template.namelist():
            content=template.read(name)
            if name.endswith('sheet1.xml'):
                content=content.split(b'<sheetData>')[0]+b'<sheetData>'+body.encode()+b'</sheetData></worksheet>'
            result.writestr(name,content)
    return dict(name='开户.xlsx',buffer=data.getvalue(),mimeType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet')


def check(ctx, home):
    page, proc, errors = connect(ctx, home)
    page.set_default_timeout(25000)
    expect.set_options(timeout=15000)
    modal = page.locator('dialog[open]').last
    ledger = page.locator('[data-screen="business"]')

    def click(name, scope=modal):
        scope.get_by_role('button', name=name, exact=True).click()

    def profile(table, error=None):
        page.keyboard.press('Control+i')
        if error:
            with page.expect_download() as info:
                click('下载模板')
        if table==ZH:
            modal.locator('input[type=file]').set_input_files(dict(
                name='客户中心筛选结果.csv',buffer=table.encode('utf-8-sig'),mimeType='text/csv'))
            expect(modal).to_contain_text('不生成业务单')
        else:
            modal.get_by_label('原始资料').fill(table)
            click('识别资料')
        if shots and table==ZH: page.screenshot(path=shots/'legacy-customer.png')
        click('预览导入')
        if error:
            expect(modal).to_contain_text(error)
            click('关闭')
        else:
            expect(modal.locator('tbody tr')).to_contain_text('新增')
            click('确认写入 1 条')
        expect(page.locator('dialog[open]')).to_have_count(0)
        if error:
            return info.value.path()

    def preview(table, expected, count=1, issues=0, activity='', upload=None):
        click('导入', ledger)
        if upload:
            modal.locator('input[type=file]').set_input_files(upload)
            expect(modal).to_contain_text('工作表')
        else:
            modal.locator('textarea').fill(table)
        if activity:
            modal.get_by_label('报名活动名称').fill(activity)
        click('预览')
        expect(modal).to_contain_text(expected)
        if shots and '原表核实金额' in expected: page.screenshot(path=shots/'legacy-deposit.png')
        if count is None:
            click('取消')
        else:
            expect(modal).to_contain_text(f'可导入 {count} 条 · 异常 {issues} 条')
            if count:
                click('只导入有效记录')
            else:
                click('返回编辑')
                click('取消')
        expect(page.locator('dialog[open]')).to_have_count(0)

    try:
        page.locator('input[name=password]').fill('offline-legacy-123')
        page.locator('input[name=confirm]').fill('offline-legacy-123')
        click('创建并进入', page)
        expect(page.locator('.demo-label')).to_have_text('本机加密')
        template=profile(WS+'\n'+PERSON.replace('12025550101','12025550102'),'原始号码与标准号码不一致')
        profile(WS+'\n'+PERSON)
        profile(ZH)
        click('更多模块',page)
        page.locator('[data-launch=business]').click()
        preview(ZH,'汇总金额不能登记为入金',None)
        deposit=ws("币种,申报金额,已核实金额,凭证文件名,关联开户,外部流水号,核实说明,差异原因,撤销原因",
                   "入金,D-1,2025-12-05,原入金,已核实,USD,121.23,120.00,模拟.png,O-1,X-1,旧核实,手续费,")
        preview(deposit,'请先导入开户表',0,1)
        opening=ws("资料状态,待补项目,办理结果说明,取消原因","开户,O-1,2025-12-04,模拟平台,已开户,齐全,,模拟,")
        preview(opening,'模拟平台',upload=workbook(template,opening))
        preview(deposit,'原表核实金额 USD 120.00')
        preview(deposit,'业务编号重复',0,1)
        preview(ws("标的代码,申报数量,单位,数量更正原因,业务备注","跟票,T-1,2025-12-01,产品甲、乙,跟进中,Q07,1.50,份,,业务备注"),'业务备注')
        preview(ws("报名渠道,回表日期,审核备注,取消原因","报名,R-1,2025-12-01,测试班,已确认,活动,2025-12-02,收到,"),'已确认')
        preview("客户,号码,买入日期,卖出日期,产品/代码,方向,助理,来源渠道,群编号,状态,备注\n"
                "模拟乙,'+91 0000000001,2025-11-04,2025-11-05,AB12,买卖,B,测试,B01,已确认,测试",'AB12',2)
        registrations=("报名时间,客户,号码,来源,负责人,状态,备注\n"
                       "2025-11-07,模拟乙,'+91 0000000001,本地,B,已报名,演示\n"
                       "2025-11-06,模拟乙,'+91 0000000001,本地,B,客户自述,演示")
        preview(registrations,'没有活动名称',None)
        preview(registrations,'不能建立报名单',1,1,'活动乙')
        preview("客户,号码,入金日期,入金金额,币种,助理,来源渠道,群编号,状态,备注\n"
                "模拟乙,'+91 0000000001,2025-12-01,1089.2,INR,B,测试,B01,已确认,测试",'待核实')
        click('入金',ledger)
        expect(ledger.locator('tbody tr')).to_have_count(2)
        expect(ledger.locator('.bz-summary')).not_to_contain_text('已核实')
        with page.expect_download() as info:
            click('导出结果',ledger)
        with info.value.path().open(encoding='utf-8-sig',newline='') as f:
            deposits=list(csv.DictReader(f))
        original=next(r for r in deposits if r['业务编号']=='D-1')
        assert original['关联开户单号'] and original['申报金额']=='121.23' and not original['核实金额']
        assert not original['凭证索引'] and '模拟.png' in original['备注']
        assert not errors, errors
        print('Synthetic WS + Zhike profiles, linkage, conflicts, replays, all four ledgers and pending amounts passed')
    except Exception:
        print(page.locator('body').inner_text()[-1200:],errors)
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)


if __name__=='__main__':
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser=pw.chromium.launch(executable_path=shutil.which('chromium'))
        check(browser.new_context(offline=True,viewport={'width':1440,'height':900}),home)
        browser.close()
