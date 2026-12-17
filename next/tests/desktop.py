"""Linux smoke test of the desktop UI + actual .NET pipe and SQLCipher. Uses disposable data only."""
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

from roster_ui import group_chat_ui
from playwright.sync_api import expect, sync_playwright

root = Path(__file__).resolve().parents[1]
html = (root / "ui/dist/WS-Nexus.html").read_text(encoding="utf-8")
bridge = root / "Bridge/bin/Release/net10.0/Nexus.Bridge.dll"
shots = Path(sys.argv[1]) if len(sys.argv) > 1 and not sys.argv[1].startswith("-") else None
if shots:
    shots.mkdir(parents=True, exist_ok=True)

def connect(context, tmp, secure=False):
    page = context.new_page()
    if secure:
        # Windows serves the embedded document on this synthetic secure origin.
        page.route("https://ws-nexus.invalid/", lambda route: route.fulfill(body="<html></html>", content_type="text/html"))
        page.goto("https://ws-nexus.invalid/")
    page.set_default_timeout(6000)
    errors = []
    page.on("pageerror", lambda e: errors.append(str(e)))
    page.on("request", lambda r: errors.append(r.url[:80]))
    page.on("console", lambda m: errors.append(m.text) if m.type in ("warning","error") else None)
    env = {**os.environ, "HOME": tmp, "XDG_DATA_HOME": tmp}
    process = subprocess.Popen(["dotnet", str(bridge)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               env=env, cwd=tmp, encoding="utf8")
    def dispatch(request):
        print(request, file=process.stdin, flush=True)
        return process.stdout.readline()
    # Like the host, send one JSON string per request across the pipe, even for 10,000 rows.
    page.expose_function("bridgeLine", dispatch)
    page.evaluate("""() => {
      window.dispatch = request => window.bridgeLine(JSON.stringify(request)).then(JSON.parse)
      let reply
      window.chrome.webview = {
        addEventListener: (name, receive) => {reply=receive},
        postMessage: request => window.dispatch(request).then(data => reply({data}))
      }
    }""")
    page.set_content(html)
    return page, process, errors

def check(context, tmp, first):
    page, process, errors = connect(context, tmp)
    find = page.locator
    def click(name):
        page.get_by_role("button", name=name, exact=True).click()
    def tab(index):
        find(".tabs button").nth(index).click()
    def snap(name):
        if shots:
            page.mouse.move(1,1)
            page.evaluate("document.fonts.ready")
            page.wait_for_timeout(200)
            page.screenshot(path=shots / (name + ".png"))
    try:
        expect(find(".entry input[name=password]")).to_be_visible()
        if first:
            snap("entry")
            click("打开示例工作区")
            expect(find(".inbox .review")).to_have_count(3)
            expect(find(".metrics strong")).to_have_text(["7","1","36"])
            for palette in ("indigo","berry"):
                for mode in ("light","dark"):
                    for i, view in enumerate(("home","chat","phone")):
                        tab(i)
                        if i==1:
                            expect(find(".messages")).to_contain_text("Mumbai")
                        if i==2:
                            expect(find(".flag")).to_have_count(6)
                        snap(f"{palette}-{mode}-{view}")
                    find(".bar button[aria-label*=色]").click()
                find(".palette").click()
            tab(0)
            page.get_by_label("趋势时段").select_option("7")
            expect(find(".chart-hits button")).to_have_count(7)
            find(".inbox .review").first.click()
            find(".source-link").click()
            expect(find(".evidence")).to_be_focused()
            click("确认更新")
            expect(find(".details dl")).to_contain_text("孟买")
            click("撤销核对")
            expect(find(".details dl")).to_contain_text("新德里")
            click("工作区设置")
            click("退出示例工作区")
            find("input[name=confirm]").fill("synth-ABCD1234")
        else:
            find("input[name=password]").fill("wrong-pass")
            click("解锁并进入")
            expect(find("[role=alert]")).to_be_visible()
        find("input[name=password]").fill("synth-ABCD1234")
        click("创建并进入" if first else "解锁并进入")
        expect(find(".demo-label")).to_have_text("本机加密")
        if first:
            expect(find(".metrics strong")).to_have_text(["0","0","0"])
            snap("empty")
            group_chat_ui(page, "林女士", "0980001234", account="B", channel="体验群", city="广州")
            expect(find(".identity h2")).to_have_text("林女士")
            expect(find(".sender")).to_have_text("助理 B")
            click("记录来信")
            find(".compose textarea").fill("我现在住在上海。")
            click("保存来信")
            click("标记资料")
            page.get_by_label("建议值").fill("上海")
            click("加入核对")
            click("确认更新")
            expect(find(".details dl")).to_contain_text("上海")
            find(".compose textarea").fill("保留这份草稿")
            tab(2)
            click("批量导入")
            expect(find(".source textarea")).to_have_value("")
            find(".source textarea").fill("多开手机1\n001   0980001234   助理\n002   0980001234   助理")
            expect(find(".flag")).to_have_text(["新增","重复"])
            find(".preview footer button").click()
            expect(find(".ledger tbody tr")).to_have_count(1)
            tab(0)
            expect(find(".metrics strong").first).to_have_text("1")
            find(".palette").click()
            click("工作区设置")
            click("锁定工作区")
            expect(find(".entry input[name=password]")).to_be_visible()
        else:
            expect(find(".shell.berry")).to_be_visible()
            tab(1)
            expect(find(".compose textarea")).to_have_value("保留这份草稿")
            expect(find(".details dl")).to_contain_text("上海")
            click("查看主档")
            expect(find(".crm-person")).to_contain_text("林女士")
            expect(find(".crm-person")).to_contain_text("0980001234")
            click("会话")
            page.get_by_label("所属会话", exact=True).select_option("A")
            click("打开本地会话")
            expect(find(".sender")).to_have_text("助理 A")
            expect(find(".compose textarea")).to_have_value("")
            find(".compose textarea").fill("助理 A 的草稿")
            find(".person").filter(has_text="助理 B").click()
            expect(find(".compose textarea")).to_have_value("保留这份草稿")
            expect(find(".messages")).to_contain_text("我现在住在上海。")
            tab(2)
            find(".registry .subnav").get_by_role("button", name="全部号码").click()
            expect(find(".ledger tbody")).to_contain_text("0980001234")
            click("撤销导入")
            click("确认撤销")
            expect(find(".registry .subnav span")).to_have_text("0")
            tab(1)
            expect(find(".details dl")).to_contain_text("上海")
        assert not errors, errors
        assert (Path(tmp) / "WSNexus-Next/workspace.db").exists()
    except Exception:
        snap("failure")
        print("Errors", errors)
        print(page.locator("body").inner_text()[-400:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)

if not sys.platform.startswith("linux"):
    raise SystemExit("This test isolates Linux HOME and XDG_DATA_HOME. Use the platform-specific checks elsewhere.")
if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=shutil.which("chromium"))
        context = browser.new_context(offline=True, color_scheme="light", viewport={"width":1440,"height":900})
        check(context,tmp,True)
        check(context,tmp,False)
        browser.close()
        print("Desktop UI, independent registry, encrypted restart and draft retention passed")
