"""Desktop bulk controls against synthetic WAHA groups with identical titles."""
import json
import shutil
from http.server import ThreadingHTTPServer
from tempfile import TemporaryDirectory
from threading import Event, Thread
from urllib.parse import unquote

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace
from desktop import connect
from group_sync import Mock, SELF, FIRST, SECOND


class Groups(Mock):
    protocol_version = "HTTP/1.1"

    def respond(self, data):
        body = json.dumps(data).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path.endswith("/messages-admin-only"):
            self.respond(dict(adminsOnly=self.server.policy[unquote(self.path)]))
        else:
            super().do_GET()

    def do_PUT(self):
        path = unquote(self.path)
        assert path in [f"/api/watch/groups/{jid}/settings/security/messages-admin-only" for jid in [FIRST, SECOND]]
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.server.policy[path] = body["adminsOnly"]
        self.server.actions.append((path.split("/")[4], body["adminsOnly"]))
        self.respond({})

    def do_POST(self):
        assert self.path == "/api/sendText"
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        jid, text = body["chatId"], body["text"]
        assert body["session"] == "watch" and jid in [FIRST, SECOND]
        self.server.actions.append((jid, text))
        if text == "停止" and jid == FIRST:
            self.server.started.set()
            self.server.release.wait(10)
        code = {"未知": 503, "无权限": 403, "限流": 429, "拒绝": 400}.get(text)
        if code and jid == FIRST and self.server.actions.count((jid, text)) == 1:
            self.send_error(code)
            return
        self.respond(dict(id="true_"+jid+"_ONE", fromMe=True, to=jid,
                          body=text, timestamp=1730000000, ackName="SERVER"))


def check(ctx, home, server):
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", role="monitor", scope="all", code="",
             binding="模拟监控号", transport="waha")
        for key in [FIRST, SECOND]:
            call("groups.save", generation=1, name="同名", externalId=key)
        rows = call("groups.batchTargets", generation=1)
        call("groups.watch", generation=1, targets=rows, watched=False, expect_error="确认")
        call("groups.watch", generation=1, confirm=True, watched=False,
             targets=[rows[0], {**rows[1], "version": 99}], expect_error="未修改")
        assert call("groups.batchTargets", generation=1) == rows

    page, proc, errors = connect(ctx, home)
    page.set_default_timeout(15000)
    dialog = page.locator("dialog[open]")
    groups = page.locator(".grp:visible")

    def click(name, root=dialog):
        root.get_by_role("button", name=name, exact=True).click()

    def submit(name, text=""):
        click("批量操作", groups)
        click(name)
        if text:
            dialog.get_by_label("消息内容").fill(text)
        click("全选筛选结果 (2)")
        click("核对所选群 (2)")
        expect(dialog).to_contain_text(FIRST)
        expect(dialog).to_contain_text(SECOND)
        click("确认"+name+" (2)")

    def batch(name, text="", succeeded=2):
        submit(name, text)
        expect(dialog).to_contain_text(f"操作结束 · 成功 {succeeded}")
        click("完成")

    def only(key):
        expect(targets).to_contain_text(key)
        expect(targets).not_to_contain_text(SECOND if key == FIRST else FIRST)

    targets = dialog.locator(".grp-targets")
    retry = dialog.get_by_role("button", name="重新核对")
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        batch("暂停监测")
        for key in (FIRST, SECOND):
            expect(groups.locator(".grp-links")).to_contain_text(key)
        click("批量操作", groups)
        click("恢复监测")
        search = dialog.get_by_label("筛选可操作群")
        search.fill(FIRST)
        click("全选筛选结果 (1)")
        search.fill(SECOND)
        expect(dialog).to_contain_text("筛选外 1 个")
        click("仅看已选")
        only(FIRST)
        click("仅看已选")
        expect(search).to_have_value(SECOND)
        search.clear()
        click("全选筛选结果 (2)")
        search.fill(FIRST)
        click("取消勾选 (1)")
        click("核对所选群 (1)")
        only(SECOND)
        click("返回选择")
        click("取消")
        batch("恢复监测")
        assert not server.actions
        click("同步群组", groups)
        dialog.get_by_label("本机端口").fill(str(server.server_port))
        dialog.get_by_label("会话名称").fill("watch")
        dialog.locator("input[name=secret]").fill("synthetic")
        dialog.get_by_label("允许本次连接批量").check()
        dialog.get_by_label("我同意核对").check()
        click("核对身份")
        dialog.get_by_label("我同意在工作区").check()
        dialog.get_by_label("我已核实").check()
        click("开始同步")
        expect(dialog).to_contain_text("等待下一轮")
        click("离开并继续同步")
        expect(groups.locator(".module-subtitle")).to_contain_text("后台同步")
        batch("批量关群")
        expect(groups.locator(".grp-main")).to_contain_text("仅管理员可发言")
        batch("批量开群")
        expect(groups.locator(".grp-main")).to_contain_text("全员可发言")
        batch("批量群发", "你好")
        submit("批量群发", "拒绝")
        expect(dialog).to_contain_text("操作结束 · 成功 1")
        click("成功 1")
        only(SECOND)
        expect(retry).to_have_count(0)
        click("失败 1")
        only(FIRST)
        click("重新核对 (1)")
        only(FIRST)
        assert server.actions[-2:] == [(FIRST, "拒绝"), (SECOND, "拒绝")]
        click("返回结果")
        click("重新核对 (1)")
        click("确认批量群发 (1)")
        expect(dialog).to_contain_text("操作结束 · 成功 2")
        expect(retry).to_have_count(0)
        click("完成")

        submit("批量群发", "停止")
        expect(dialog).to_contain_text("正在提交")
        assert server.started.wait(3)
        click("停止后续操作")
        server.release.set()
        expect(dialog).to_contain_text("已停止 · 成功 1")
        click("未执行 1")
        only(SECOND)
        click("重新核对 (1)")
        only(SECOND)
        assert server.actions[-1] == (FIRST, "停止")
        click("确认批量群发 (1)")
        expect(dialog).to_contain_text("操作结束 · 成功 2")
        click("完成")

        for text in ["无权限", "限流"]:
            submit("批量群发", text)
            expect(dialog).to_contain_text("操作结束 · 成功 0 / 2")
            expect(targets).to_contain_text("WAHA 拒绝访问" if text == "无权限" else "429")
            click("失败 1")
            only(FIRST)
            click("未执行 1")
            only(SECOND)
            click("完成")
        submit("批量群发", "未知")
        page.set_viewport_size({"width": 390, "height": 640})
        click("待核对 1")
        only(FIRST)
        expect(retry).to_have_count(0)
        assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
        click("全部 2")
        click("重新核对 (1)")
        only(SECOND)
        assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
        click("确认批量群发 (1)")
        expect(dialog).to_contain_text("操作结束 · 成功 1")
        expect(retry).to_have_count(0)
        click("待核对 1")
        only(FIRST)
        click("完成")
        page.set_viewport_size({"width": 1440, "height": 900})
        # The platform accepts the first write but the desktop loses the reply.
        page.evaluate("""() => {
            const dispatch=window.dispatch
            window.dispatch=async request=>{
                const reply=await dispatch(request)
                if(request.action==='groupSync.actionPoll' && reply.result?.pending===false){
                    window.dispatch=dispatch
                    return {id:request.id,error:'模拟应答丢失'}
                }
                return reply
            }
        }""")
        submit("批量群发", "丢失")
        click("待核对 1")
        only(FIRST)
        expect(retry).to_have_count(0)
        click("全部 2")
        click("重新核对 (1)")
        only(SECOND)
        click("返回结果")
        click("完成")
        page.keyboard.press("Control+l")
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        expect(groups.locator(".module-subtitle")).to_contain_text("后台同步")
        click("批量操作", groups)
        click("批量群发")
        expect(dialog).to_contain_text("已有连接需先停止")
        page.set_viewport_size({"width": 390, "height": 800})
        assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
        click("同步群组")
        click("停止同步")
        expect(dialog).to_contain_text("已停止")
        assert server.actions == [(key, operation) for operation in (True, False, "你好", "拒绝")
                                  for key in (FIRST, SECOND)]+[(FIRST, "拒绝"), (FIRST, "停止"), (SECOND, "停止"),
                                  (FIRST, "无权限"), (FIRST, "限流"), (FIRST, "未知"), (SECOND, "未知"),
                                  (FIRST, "丢失")]
        assert not errors and not server.bad, (errors, server.bad)
    except Exception:
        print("Batch actions", server.actions, "errors", errors, "view", page.locator("body").inner_text()[-700:])
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=15000)
    with ThreadingHTTPServer(("127.0.0.1", 0), Groups) as server, TemporaryDirectory() as home, sync_playwright() as pw:
        server.me = SELF
        server.started, server.release = Event(), Event()
        server.requests, server.bad, server.policy, server.actions = [], [], {}, []
        server.repeat = False
        server.directory = [dict(id=key, subject="同名") for key in (FIRST, SECOND)]
        Thread(target=server.serve_forever, daemon=True).start()
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        try:
            check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home, server)
        finally:
            browser.close()
            server.shutdown()
    print("PASS local monitor scope, verified group posting permissions, broadcast and uncertain result")
