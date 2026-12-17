"""Offline interface review and measurements using fabricated data on the actual desktop bridge."""
import shutil
import tempfile
from time import perf_counter

from playwright.sync_api import sync_playwright, expect
from desktop import connect, shots


def exercise(context, tmp):
    page, process, errors = connect(context, tmp)
    page.set_default_timeout(10000)
    find = page.locator

    def click(label, within=page):
        within.get_by_role("button", name=label, exact=True).click()

    def shot(name):
        page.mouse.move(1, 1)
        page.evaluate("document.fonts.ready")
        page.wait_for_timeout(200)
        assert not errors, errors
        assert not find(".screen:visible [role=alert],.notice").count(), find('body').inner_text()[-300:]
        if shots:
            page.screenshot(path=shots / (name + ".png"))

    def open_module(key):
        click("更多模块")
        button=find("[data-launch="+key+"]")
        expect(button).to_be_visible()
        button.click()
        section=find("[data-screen="+key+"]")
        expect(section).to_be_visible()
        return section

    try:
        expect(find(".entry button.primary")).to_be_visible()
        page.evaluate("""()=>{
          window.q={pending:0,peak:0,count:0}
          const dispatch=window.dispatch
          window.dispatch=async request=>{
            const q=window.q
            q.count+=1
            q.peak=Math.max(q.peak,++q.pending)
            try { return await dispatch(request) }
            finally { q.pending-- }
          }
        }""")
        start=perf_counter()
        click("打开示例工作区")
        expect(find(".inbox .review")).to_have_count(3)
        print("Launch to overview %.0fms" % ((perf_counter()-start)*1000),flush=True)
        click("更多模块")
        expect(find(".desk-grid")).to_have_count(3)
        shot("01-launcher")
        find("[data-launch=analytics]").click()
        section=find("[data-screen=analytics]")
        expect(section.locator(".week-grid button")).to_have_count(8)
        shot("02-report")
        click("入金汇总",section)
        table=section.locator("tbody")
        expect(table).to_contain_text("USD")
        shot("03-currency")
        table.get_by_role("button",name="USD",exact=True).click()
        expect(table.locator("tr")).to_have_count(2)
        shot("04-transactions")
        table.locator('.link').first.click()
        dialog=find("dialog[open]")
        expect(dialog.get_by_role("button",name="返回来源",exact=True)).to_be_visible()
        shot("05-customer")
        click("返回来源",dialog)
        expect(table.locator("tr")).to_have_count(2)
        expect(section.get_by_role("button",name="返回入金汇总")).to_be_visible()
        click("返回入金汇总",section)
        click("切换至深色")
        expect(find(".shell.dark")).to_be_visible()
        for key in ["home","chat","phone","customers","business","groups","tasks","governance","assistant","automation","accounts","maintenance","enrich","review","analytics"]:
            tab=find('[data-tab='+key+']')
            if tab.count(): tab.click()
            else: open_module(key)
            expect(find(".screen:visible")).to_have_attribute("data-screen",key)
            page.wait_for_timeout(220)
            shot("dark-"+key)
        page.keyboard.press("Control+k")
        search=page.get_by_label("搜索模块或客户")
        expect(search).to_be_focused()
        samples=[]
        for i in range(20):
            samples.append(search.evaluate("""async (e,i)=>{
              const begin=performance.now()
              e.value='Riya'+i
              e.dispatchEvent(new Event('input',{bubbles:true}))
              await new Promise(requestAnimationFrame)
              await new Promise(requestAnimationFrame)
              return performance.now()-begin
            }""",i))
        search.fill("Riya")
        expect(find(".desk-hits .row").first).to_be_visible()
        page.keyboard.press("Escape")
        print('20 input to second frame median %.1fms P95 %.1fms' % (sorted(samples)[10], sorted(samples)[18]),flush=True)
        page.get_by_label("切换至浅色",exact=True).click()
        expect(find(".shell.dark")).to_have_count(0)
        for width,height,theme in [(1440,900,"indigo"),(1152,720,"indigo"),(960,600,"berry"),(720,480,"berry"),(390,844,"berry")]:
            if theme=="berry" and not find('.shell.berry').count():
                find('.palette').click()
                expect(find(".shell.berry")).to_be_visible()
            page.set_viewport_size(dict(width=width,height=height))
            for tab in find(".desk-tab [data-tab]").all():
                key=tab.get_attribute("data-tab")
                tab.click()
                expect(find(".screen:visible")).to_have_attribute("data-screen",key)
                page.wait_for_timeout(80)
                over=page.evaluate("""()=>{
                    const els=document.querySelectorAll('.shell,main,.bar,.screen:not([hidden])')
                    return [...els].filter(e=>e.scrollWidth>e.clientWidth+2).map(e=>[e.className,e.scrollWidth,e.clientWidth])
                }""")
                if over:
                    shot("overflow-%s-%s" % (width,key))
                    raise AssertionError((key,width,over))
                if width==960 and key in ["groups","tasks","customers","business","analytics"]:
                    shot("berry-"+key)
                if width==720 and key in ["customers","business","tasks","review","analytics"]:
                    shot("zoom-"+key)
                assert not errors, errors
            print("checked",width,height,theme,flush=True)
        menu=page.get_by_role("button",name="切换侧栏")
        for target in [None,"工作区设置","更多模块"]:
            menu.click()
            expect(find(".sidebar :focus")).to_have_count(1)
            expect(find("main[inert]")).to_have_count(1)
            if target:
                click(target)
                expect(dialog).to_be_visible()
                if target=="工作区设置":
                    assert dialog.locator(".desk-lock button").evaluate("b=>b.scrollWidth<=b.clientWidth")
            page.keyboard.press("Escape")
            expect(menu).to_be_focused()
        page.wait_for_function("q.pending===0")
        print("Bridge",page.evaluate("window.q"))
        assert not errors,errors
    except Exception:
        if shots:page.screenshot(path=shots/"error-view.png")
        print(errors)
        print(find("body").inner_text()[-400:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


with tempfile.TemporaryDirectory() as tmp, sync_playwright() as pw:
    browser=pw.chromium.launch(executable_path=shutil.which("chromium"))
    context=browser.new_context(offline=True,color_scheme="light",viewport={"width":1440,"height":900})
    exercise(context,tmp)
    browser.close()
