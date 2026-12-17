"""Run the desktop autofill authorization UI without any model connection."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_chat
from desktop import connect, shots


def check(context, home, call):
    group_chat(call, name="模拟客户", account="A", phone="+12025550122")
    call("assistant.authorize", account="A", archive=True, model=True)
    call("maintenance.account", operation="bind", code="B", role="assistant", binding="模拟 B", scope="all")
    call("assistant.authorize", account="B", archive=True, model=False)
    page, process, errors = connect(context, home, secure=True)
    page.set_default_timeout(20000)
    expect.set_options(timeout=20000)
    screen = page.locator("[data-screen=enrich]")
    dialog = page.locator("dialog[open]").last
    key = dialog.get_by_label("TeamoRouter 密钥")
    preview = dialog.get_by_role("button", name="预览授权范围")
    start = dialog.get_by_role("button", name="授权并启动")
    consent = dialog.get_by_label("我同意本次")
    write = dialog.get_by_label("允许按核实")
    secret = "sk-teamo-synthetic-ui"

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    def capture(name):
        for width in (390, 1280):
            page.set_viewport_size(dict(width=width, height=844))
            assert dialog.evaluate("d=>d.scrollWidth<=d.clientWidth+1")
            if shots:
                page.screenshot(path=shots / f"auto-{name}-{width}.png")

    try:
        page.evaluate("""() => {
            const dispatch=window.dispatch
            window.mock={job:null,starts:[],previews:[],ops:[]}
            window.dispatch=async request=>{
                if(request.action!=='model.auto'||mock.real)return dispatch(request)
                const {id,args}=request
                if(args.op==='preview'){
                    const token='test'+mock.previews.push(args)
                    mock.plan={...args,token,host:'api.teamorouter.com',messages:22,threads:7}
                    return {id,result:mock.plan}
                }
                if(args.op==='start'){
                    mock.starts.push(args)
                    if(mock.stale)return {id,error:'授权已失效，请重新预览。'}
                    mock.job={...mock.plan,id:'j1',phase:'scanning',requests:0,scanned:0,filled:0,confirmed:0}
                }else if(args.op==='pause'||args.op==='stop'){
                    mock.ops.push(args)
                    mock.job=args.op==='stop'?null:{...mock.job,phase:'paused'}
                }else if(args.op!=='status')throw Error('Unknown operation')
                return {id,result:{job:structuredClone(mock.job)}}
            }
        }""")
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=enrich]").click()
        click("多语言补档", screen)
        account = dialog.get_by_label("补档助理")
        account.select_option("B")
        expect(preview).to_have_count(0)
        click("去助理授权")
        expect(dialog.get_by_label("授权账号")).to_have_value("B")
        click("关闭")
        click("多语言补档", screen)
        account.select_option("A")
        limit = dialog.get_by_label("调用上限")
        expect(limit).to_have_value("5")
        expect(dialog.get_by_label("处理方式")).to_have_value("review")
        expect(preview).to_be_disabled()
        dialog.get_by_label("TeamoRouter 模型名称").fill("provider/model")
        for bad in ("0", "1.5", "101"):
            limit.fill(bad)
            expect(preview).to_be_disabled()
        limit.fill("3")
        dialog.get_by_label("私聊范围").select_option("both")
        dialog.get_by_label("处理方式").select_option("fill")
        capture("setup")
        preview.click()
        expect(dialog).to_contain_text("7 个会话、22 条来信")
        expect(dialog).to_contain_text("api.teamorouter.com")
        assert page.evaluate("mock.previews[0]") == dict(op="preview", generation=0, account="A", model="provider/model",
                                                          limit=3, history=True, watch=True, fill=True)
        capture("confirm")
        expect(start).to_be_disabled()
        key.fill(secret)
        consent.check()
        expect(start).to_be_disabled()
        write.check()
        expect(start).to_be_enabled()
        click("修改范围")
        expect(limit).to_have_value("3")
        preview.click()
        expect(key).to_have_value("")
        expect(consent).not_to_be_checked()
        expect(write).not_to_be_checked()
        assert not page.evaluate("mock.starts.length")
        key.fill(secret)
        consent.check()
        write.check()
        start.click()
        expect(dialog).to_contain_text("正在筛选问答")
        assert page.evaluate("mock.starts") == [dict(op="start", token="test2", secret=secret, confirm=True, confirmFill=True)]
        page.evaluate("Object.assign(mock.job,{phase:'watching',requests:2,scanned:12,confirmed:3,filled:2,lastBatch:25})")
        expect(dialog).to_contain_text("已调用 2 / 3")
        expect(dialog).to_contain_text("最近补档批次 #25")
        capture("progress")
        click("查看待核对")
        expect(screen.get_by_label("筛选助理")).to_have_value("A")
        click("多语言补档", screen)
        click("查看审核历史")
        expect(screen.get_by_role("button", name="补档批次")).to_be_visible()
        click("多语言补档", screen)
        click("暂停任务")
        expect(dialog).to_contain_text("已暂停")
        click("重新设置")
        dialog.get_by_label("私聊范围").select_option("watch")
        preview.click()
        expect(key).to_have_value("")
        expect(write).to_have_count(0)
        expect(dialog).not_to_contain_text("7 个会话")
        key.fill(secret)
        consent.check()
        page.evaluate("mock.stale=true")
        start.click()
        expect(dialog.get_by_role("alert")).to_contain_text("授权已失效")
        expect(key).to_have_count(0)
        page.evaluate("mock.stale=false")
        preview.click()
        expect(key).to_have_value("")
        key.fill(secret)
        consent.check()
        start.click()
        expect(dialog).to_contain_text("正在筛选问答")
        assert page.evaluate("mock.starts.at(-1).confirmFill") is False
        click("停止任务")
        expect(preview).to_be_visible()
        assert page.evaluate("mock.ops") == [dict(op="pause", id="j1"), dict(op="stop", id="j1")]
        assert not page.evaluate("s=>document.body.innerText.includes(s)||JSON.stringify(localStorage).includes(s)", secret)
        dialog.get_by_label("TeamoRouter 模型名称").fill("provider/model")
        preview.click()
        key.fill(secret)
        consent.check()
        page.keyboard.press("Control+l")
        expect(page.locator("input[name=password]")).to_be_visible()
        expect(key).to_have_count(0)
        assert page.evaluate("mock.starts.length") == 3

        # Use the real encrypted desktop channel for an empty watch. This workspace
        # receives no messages, so it can never supply a candidate for HTTP dispatch.
        page.evaluate("mock.real=true")

        def reopen():
            page.locator("input[name=password]").fill(PASSWORD)
            click("解锁并进入", page)
            click("更多模块", page)
            page.locator("[data-launch=enrich]").click()
            click("多语言补档", screen)
            expect(account).to_be_visible()

        def watch():
            account.select_option("A")
            dialog.get_by_label("TeamoRouter 模型名称").fill("test")
            dialog.get_by_label("私聊范围").select_option("watch")
            preview.click()
            expect(key).to_have_value("")
            key.fill(secret)
            consent.check()
            start.click()
            expect(dialog).to_contain_text("等待新来信")
            expect(dialog).to_contain_text("已调用 0 / 5")

        reopen()
        watch()
        click("暂停任务")
        expect(dialog).to_contain_text("已暂停")
        click("重新设置")
        watch()
        page.keyboard.press("Control+l")
        reopen()
        assert call("assistant.facts")["total"] == 0
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-900:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as peer, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport=dict(width=1280, height=844)), home, peer)
        browser.close()
        print("Offline autofill scope, consent, key isolation, task progress and review links passed.")
