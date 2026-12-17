"""Mock only the Windows connector. Review and commit synthetic groups in a disposable encrypted store."""
import json
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots

STAMP = "2026-03-05 10:12:32"
FIRST, SECOND = "123450001@g.us", "123450002@g.us"


def check(context, home):
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", role="monitor", code="", binding="专用测试号", scope="all")
        original = call("groups.save", generation=1, name="原有群", alias="本机别名", channel="原渠道", watched=False)
    context.clock.install()
    page, proc, errors = connect(context, home)
    page.set_default_timeout(20000)
    groups = page.locator(".grp:visible")
    dialog = page.locator("dialog[open]").last
    bridge = dialog.get_by_role("group", name="Chrome 单群连接")
    raw = dialog.get_by_label("旧群目录", exact=True)
    title = dialog.get_by_label("指定群名", exact=True)
    consent = bridge.get_by_label("我同意向已安装的旧版")
    start = bridge.get_by_role("button", name="获取群编号")
    preview = dialog.get_by_role("button", name="预览", exact=True)

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    def open_catalog():
        click("导入群表", groups)
        click("旧版群目录")

    def begin(mode):
        page.evaluate("mode => mock.mode = mode", mode)
        expect(start).to_be_disabled()
        consent.check()
        start.click()

    def accept(name, jid, count):
        begin(jid)
        expect(raw).to_have_value(json.dumps(dict(op="observe", title=name, jid=jid), ensure_ascii=False, separators=(",", ":")))
        expect(title).to_have_value(name)
        expect(dialog.get_by_label("指定群编号")).to_have_value(jid)
        expect(dialog.get_by_label("原目录观察时间")).to_have_value(STAMP.replace(" ", "T"))
        assert page.evaluate("mock.imports.length") == count * 2
        preview.click()
        expect(dialog).to_contain_text("WS-Nexus 单群 · 可写入 1 条")
        commit = dialog.get_by_role("button", name="确认写入 1 行")
        expect(commit).to_be_disabled()
        dialog.get_by_label("我已核实资料来自专用监控号").check()
        commit.click()
        expect(dialog).to_have_count(0)
        expect(groups.locator(".grp-main")).to_contain_text(jid)

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        page.evaluate("""stamp => {
            const dispatch=window.dispatch
            window.mock={available:false,info:0,starts:[],stops:[],imports:[]}
            window.dispatch=async request=>{
                const {action,args,id}=request
                if(['groups.importPreview','groups.import'].includes(action))mock.imports.push(action)
                if(!action.startsWith('catalogBridge.'))return dispatch(request)
                if(action==='catalogBridge.info') { mock.info++; return {id,result:{available:mock.available}} }
                if(action==='catalogBridge.start'){
                    const ticket=String(mock.starts.push(args))
                    mock.ticket=ticket
                    if(mock.mode==='late')await new Promise(done=>mock.release=done)
                    return {id,result:{ticket}}
                }
                if(action==='catalogBridge.stop'){mock.stops.push(args.ticket);return {id,result:{}}}
                if(action!=='catalogBridge.poll'||args.ticket!==mock.ticket)throw Error('unexpected request')
                if(mock.mode==='error')return {id,error:'监控号授权已变化，请重新连接。'}
                const title=mock.starts.at(-1).title
                return {id,result:{title,stamp,status:'正在等待合成编号',jid:mock.mode}}
            }
        }""", STAMP)
        open_catalog()
        page.wait_for_function("mock.info===1")
        expect(bridge).to_have_count(0)
        click("群表与名册")
        click("旧版群目录")
        page.keyboard.press("Escape")
        page.evaluate("mock.available=true")
        open_catalog()
        expect(bridge).to_be_visible()
        assert page.evaluate("mock.info") == 2
        expect(start).to_be_disabled()
        raw.fill("[]")
        title.fill("改名前")
        consent.check()
        title.fill("新群")
        expect(consent).not_to_be_checked()
        expect(bridge).to_contain_text("60 秒")
        for width in (390, 1280):
            page.set_viewport_size(dict(width=width, height=800))
            bridge.scroll_into_view_if_needed()
            assert dialog.evaluate("d => d.scrollWidth <= d.clientWidth")
            if shots:
                page.screenshot(path=shots / f"catalog-bridge-{width}.png")
        begin("")
        expect(preview).to_be_disabled()
        expect(bridge.get_by_role("status")).to_contain_text("正在等待合成编号")
        click("取消连接")
        expect(raw).to_have_value("[]")
        expect(preview).to_be_enabled()
        begin("")
        expect(bridge.get_by_text("取消连接")).to_be_visible()
        context.clock.fast_forward(61000)
        expect(bridge.get_by_role("status")).to_contain_text("60 秒内未收到")
        begin("")
        click("群表与名册")
        click("旧版群目录")
        expect(raw).to_have_value("[]")
        assert page.evaluate("mock.info") == 2
        begin("error")
        expect(dialog.get_by_role("alert")).to_contain_text("授权已变化")
        expect(raw).to_have_value("[]")
        begin("late")
        page.wait_for_function("!!mock.release")
        page.keyboard.press("Escape")
        expect(dialog).to_have_count(0)
        page.evaluate("() => {mock.release();delete mock.release}")
        page.wait_for_function("mock.stops.length===4")
        assert page.evaluate("mock.stops") == ["1", "2", "3", "5"]
        open_catalog()
        title.fill("新群")
        accept("新群", FIRST, 0)
        groups.locator(".grp-links button").filter(has_text="本机别名").click()
        click("从旧目录核实编号", groups)
        expect(title).to_have_value("原有群")
        expect(title).not_to_be_editable()
        accept("原有群", SECOND, 1)
        trace = page.evaluate("mock")
        assert trace["imports"] == ["groups.importPreview", "groups.import"] * 2
        assert trace["starts"] == [dict(generation=1, monitorRevision=1, feedVersion=0, title=name, confirm=True)
                                   for name in ["新群"] * 6 + ["原有群"]]
        page.keyboard.press("Control+l")
        click("打开示例工作区", page)
        page.locator("nav [data-page=groups]").click()
        open_catalog()
        expect(bridge).to_have_count(0)
        assert page.evaluate("mock.info") == trace["info"]
        assert not errors, errors
    except Exception:
        if shots:
            page.screenshot(path=shots / "catalog-bridge-failed.png")
        print(errors, page.locator("body").inner_text()[-800:])
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)

    with workspace(home) as call:
        rows = {r["externalId"]: r for r in call("groups.coverage", generation=1)["rows"]}
        assert set(rows) == {FIRST, SECOND}
        assert rows[FIRST]["name"] == "新群" and rows[SECOND]["id"] == original["id"]
        assert rows[SECOND]["alias"] == "本机别名" and rows[SECOND]["channel"] == "原渠道" and not rows[SECOND]["watched"]
        assert all(r["observed"] == STAMP and not r["members"] for r in rows.values())


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"))
        check(browser.new_context(offline=True, viewport=dict(width=1280, height=800)), home)
        browser.close()
    print("Synthetic Chrome catalog consent, cancellation, manual review and single-group binding passed.")
