"""Synthetic WAHA group metadata on loopback. Never use a live session."""
import json
import shutil
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from tempfile import TemporaryDirectory
from threading import Event, Thread
from time import monotonic, sleep
from urllib.parse import parse_qs, unquote, urlsplit

from playwright.sync_api import expect, sync_playwright
import device
from capture import PASSWORD, workspace
from desktop import connect

SELF = "+12025550125"
FIRST, SECOND = "12345601@g.us", "12345602@g.us"
GRANT = dict(generation=1, monitorRevision=1, feedVersion=0)
PIXEL = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
MEMBER = dict(id="12025550126@c.us", role="admin", pushname="测试昵称", profilePictureURL=PIXEL)
OPAQUE = dict(id="123456789001@lid", role="participant")


class Mock(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        server = self.server
        url = urlsplit(self.path)
        path = unquote(url.path)
        server.requests.append(path)
        if self.headers.get("X-Api-Key") != "synthetic":
            server.bad.append(path)
            self.send_error(401)
            return
        if path in ("/api/sessions/watch", "/api/sessions/assistant"):
            data = dict(name=path.split("/")[-1], status="WORKING", me=dict(id=server.me[1:]+"@c.us"))
        elif path == "/api/watch/groups":
            if getattr(server, "temporary", False):
                server.temporary = False
                self.send_error(503)
                return
            query = parse_qs(url.query)
            assert query["exclude"] == ["participants"]
            offset = int(query["offset"][0])
            if server.repeat:
                offset = 0
            # A service may silently cap page size. Never assume a short page ends the list.
            data = server.directory[offset:offset+1]
        elif path in (f"/api/watch/groups/{key}/participants/v2" for key in [FIRST, SECOND]):
            if server.block:
                server.started.set()
                server.release.wait(10)
            if server.switch:
                server.me = "+12025550199"
            data = server.rosters[path.split("/")[4]]
        else:
            server.bad.append(path)
            self.send_error(404)
            return
        body = json.dumps(data).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        try:
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass


def poll(call, ticket, until=None, prefix="groupSync"):
    deadline = monotonic()+15
    while monotonic() < deadline:
        if until and until.is_set():
            return
        result = call(prefix+".poll", ticket=ticket)
        if result["phase"] in ("ready", "done", "offline", "waiting"):
            return result
        sleep(.02)
    raise AssertionError("group synchronization timed out")


def rejected(operation, reason):
    try:
        operation()
    except AssertionError as exc:
        assert reason in str(exc), exc
    else:
        raise AssertionError("accepted an operation requiring "+reason)


def wait_background(call, expected):
    deadline = monotonic()+35
    while monotonic() < deadline:
        state = call("groupSync.list")
        if expected(state):
            return state
        sleep(.25)
    raise AssertionError(state)


def check(home, server):
    config = dict(source="watch", port=server.server_port, secret="synthetic")
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", role="monitor", scope="all", code="",
             binding="测试专用", transport="waha")

        def probe():
            result = call("groupSync.probe", consent=True, **config, **GRANT)
            ticket = result["ticket"]
            ready = poll(call, ticket)
            assert ready["phase"] == "ready" and ready["phone"] == SELF, ready
            return ticket

        def sync(members=True, interval=0):
            ticket = probe()
            call("groupSync.start", ticket=ticket, phone=SELF, confirm=True,
                 members=members, confirmMembers=members, interval=interval)
            if server.block:
                poll(call, ticket, server.started)
                assert server.started.is_set()
                return ticket
            return poll(call, ticket)

        def groups():
            return {r["externalId"]: r for r in call("groups.coverage", generation=1)["rows"]}

        def batches():
            return call("automation.batches", account="", generation=1, channel="waha")["total"]

        call("groupSync.probe", expect_error="同意", **config, **GRANT)
        assert not server.requests
        call("groupSync.start", ticket=probe(), phone=SELF, members=True, confirm=True, expect_error="名册")
        assert set(server.requests) == {"/api/sessions/watch"}
        assert not groups() and not call("groupSync.info", **GRANT)["phone"]
        result = sync(members=False)
        assert result["changed"] == 2 and set(groups()) == {FIRST, SECOND}, result
        assert not any("participants" in path for path in server.requests)
        assert call("groupSync.info", **GRANT)["phone"] == SELF
        assert batches() == 1
        call("maintenance.account", operation="bind", role="assistant", scope="all", code="A",
             binding="测试助理", transport="waha")
        call("assistant.authorize", account="A", archive=True)
        revision = next(a["revision"] for a in call("maintenance.accounts")["rows"] if a["code"] == "A")
        normal = dict(account="A", generation=1, revision=revision, consent=True, **config)
        call("device.probe", **normal, expect_error="其他")
        normal["source"] = "assistant"
        ticket = call("device.probe", **normal)["ticket"]
        rejected(lambda: poll(call, ticket, prefix="device"), "身份已属于")

        # The monitor must link earlier private history without a manual profile or workspace.start.
        phone = "+12025550126"
        with device.server() as chat:
            chat.chats = [dict(id=device.jid(phone), archived=True)]
            chat.messages = {device.jid(phone): [
                device.message(phone, "ANSWER", "3 saal", stamp=1730000001),
                device.message(phone, "ASK", "How long have you been investing?", True)]}
            assert device.sync(call, chat, device.grant(call))["pending"] == 2
        assert call("workspace.snapshot")["customerCount"] == 0
        result = sync()
        assert result["created"] == 1 and result["pending"] == 1 and result["received"] == 2, result
        assert groups()[FIRST]["members"] == groups()[SECOND]["members"] == 1
        assert groups()[FIRST]["pending"] == 1 and batches() == 3
        contact, = call("customers.list", q=phone)["rows"]
        assert contact["name"] == MEMBER["pushname"] and call("customers.detail", id=contact["id"])["photo"] == PIXEL
        thread, = call("workspace.snapshot")["contacts"]
        assert thread["id"] == contact["id"] and call("assistant.pending")["total"] == 0
        call("assistant.analyze")
        fact, = call("assistant.facts", threadId=thread["threadId"])["rows"]
        assert fact["customerId"] == contact["id"] and fact["suggestion"] == "3 年" and not fact["years"]
        totals = call("automation.batches", account="", generation=1, channel="waha")["totals"]
        assert totals["skipped"] == result["skipped"] == 2
        server.rosters[FIRST].reverse()
        result = sync(interval=15)
        assert result["phase"] == "waiting" and result["unchanged"] == 2 and batches() == 3, result
        call("groupSync.stop", ticket=result["ticket"])
        call("groupSync.poll", ticket=result["ticket"], expect_error="结束")

        # A partial list never establishes a departure. A missing group remains in the catalog.
        server.rosters[FIRST] = [dict(id="12025550128@s.whatsapp.net", role="superadmin")]
        server.directory.pop()
        server.directory[0]["subject"] = "改名班"
        sleep(1.01)
        result = sync()
        assert result["created"] == 1 and result["changed"] == 1 and result["checkedGroups"] == 1, result
        before = groups()
        assert before[FIRST]["name"] == "改名班" and before[FIRST]["members"] == 2
        assert before[SECOND]["members"] == 1
        server.repeat = True
        server.directory[0]["subject"] = "重复页"
        rejected(lambda: sync(), "分页")
        server.repeat = False
        server.directory[0]["subject"] = "改名班"
        server.switch = True
        server.rosters[FIRST] = [dict(id="12025550129@c.us", role="participant")]
        rejected(lambda: sync(), "身份")
        server.switch = False
        rejected(probe, "专用号不符")
        server.me = SELF
        assert groups() == before

        server.block = True
        ticket = sync()
        call("groupSync.stop", ticket=ticket)
        server.release.set()
        call("groupSync.poll", ticket=ticket, expect_error="结束")
        server.block = False
        assert groups() == before
        group = call("groups.directory", groupId=before[FIRST]["id"])["selected"]
        call("groups.save", id=group["id"], name=group["name"], externalId=FIRST, generation=1,
             version=group["version"], watched=False)
        server.requests.clear()
        assert sync()["checkedGroups"] == 0
        assert not any("participants" in path for path in server.requests)
        call("groupSync.start", ticket=probe(), phone=SELF, confirm=True, interval=15,
             background=True, expect_error="解锁")
        server.directory.append(dict(id=SECOND, subject="后台同步班"))
        ticket = probe()
        call("groupSync.start", ticket=ticket, phone=SELF, confirm=True, interval=15,
             background=True, confirmBackground=True)
        # No foreground command advances the job.
        state = wait_background(call, lambda s: s["rows"] and s["rows"][0]["phase"] == "waiting")
        assert state["revision"] and groups()[SECOND]["name"] == "后台同步班", state
        # A temporary failure is recoverable even without the participant stream.
        server.temporary = True
        call("groupSync.now", ticket=ticket)
        wait_background(call, lambda s: s["rows"] and s["rows"][0]["phase"] == "reconnecting")
        call("groupSync.now", ticket=ticket)
        wait_background(call, lambda s: s["rows"] and s["rows"][0]["rounds"] == 2)
        server.repeat = True
        call("groupSync.now", ticket=ticket)
        failed = wait_background(call, lambda s: s["errors"])
        assert not failed["rows"] and "分页" in failed["errors"][0]["error"]
        server.repeat = False
        call("groupSync.dismiss")
        assert not call("groupSync.list")["errors"]
        ticket = probe()
        call("groupSync.start", ticket=ticket, phone=SELF, confirm=True, interval=15,
             background=True, confirmBackground=True)
        # The following desktop unlock must open an idle setup form.
        assert call("session.lock", disconnect=True) == dict(exists=True, background=False)


def check_ui(context, home):
    page, proc, errors = connect(context, home)
    page.set_default_timeout(30000)
    dialog = page.locator("dialog[open]").last

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        click("同步群组", page.locator(".grp:visible"))
        expect(dialog.get_by_label("会话名称")).to_have_value("watch")
        dialog.locator("input[name=secret]").fill("synthetic")
        dialog.get_by_label("我同意核对").check()
        click("核对身份")
        expect(dialog).to_contain_text(SELF)
        dialog.get_by_label("同步范围").select_option("members")
        dialog.get_by_label("我已核实").check()
        expect(dialog.get_by_role("button", name="开始同步")).to_be_disabled()
        dialog.get_by_label("我允许读取").check()
        click("开始同步")
        expect(dialog).to_contain_text("本轮同步完成")
        click("查看接收批次")
        expect(page.get_by_label("批次来源")).to_have_value("waha")
        expect(page.get_by_text("WAHA · 群目录", exact=True).first).to_be_visible()
        page.locator("nav [data-page=groups]").click()
        click("同步群组", page.locator(".grp:visible"))
        dialog.locator("input[name=secret]").fill("synthetic")
        dialog.get_by_label("我同意核对").check()
        click("核对身份")
        dialog.get_by_label("同步频率").select_option("15")
        dialog.get_by_label("我同意在工作区").check()
        dialog.get_by_label("我已核实").check()
        click("开始同步")
        click("离开并继续同步")
        expect(dialog).to_have_count(0)
        page.locator("nav [data-page=customers]").click()
        click("查看在线连接", page)
        click("同步详情", page.locator(".device-list:visible"))
        expect(dialog).to_contain_text("后台同步中")
        click("停止同步")
        expect(dialog).to_contain_text("已停止")
        expect(page.locator(".device-indicator")).to_have_count(0)
        assert not errors, errors
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)


def revoke(home, server):
    with workspace(home) as call:
        before = call("groups.coverage", generation=1)
        server.started.clear()
        server.release.clear()
        server.block = True
        server.rosters[SECOND] = [dict(id="12025550133@c.us", role="participant")]
        ticket = call("groupSync.probe", consent=True, source="watch", port=server.server_port,
                      secret="synthetic", **GRANT)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("groupSync.start", ticket=ticket, phone=SELF, confirm=True, members=True, confirmMembers=True,
             interval=15, background=True, confirmBackground=True)
        assert server.started.wait(30)
        call("maintenance.account", code="", role="monitor", operation="pause", revision=1)
        server.release.set()
        failed = wait_background(call, lambda s: s["errors"])
        assert not failed["rows"] and "授权" in failed["errors"][0]["error"]
        assert call("groups.coverage", generation=1) == before
        call("maintenance.account", code="", role="monitor", operation="revoke", revision=2, confirm=True)
        call("maintenance.account", code="", role="monitor", operation="bind", revision=3,
             scope="all", binding="新监控", transport="device")
        call("groupSync.info", **GRANT, expect_error="授权")
        assert not call("groups.coverage", generation=3)["rows"]
        assert not call("groupSync.info", generation=3, monitorRevision=4, feedVersion=0)["phone"]


if __name__ == "__main__":
    expect.set_options(timeout=30000)
    with ThreadingHTTPServer(("127.0.0.1", 0), Mock) as server, TemporaryDirectory() as home:
        server.me = SELF
        server.requests, server.bad = [], []
        server.block = server.repeat = server.switch = False
        server.started, server.release = Event(), Event()
        server.directory = [dict(id=FIRST, subject="同名班"), dict(id=SECOND, subject="同名班")]
        server.rosters = {FIRST: [MEMBER, OPAQUE, dict(id=SELF[1:]+"@c.us", role="participant"),
                                  dict(id="12025550127@c.us", role="left")], SECOND: [MEMBER]}
        Thread(target=server.serve_forever, daemon=True).start()
        try:
            check(home, server)
            with sync_playwright() as pw:
                browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
                check_ui(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home)
                browser.close()
            revoke(home, server)
            assert not server.bad, server.bad
        finally:
            server.shutdown()
    print("Dedicated monitor, paged headers, roster replay, private auto-link, fill suggestion, cancellation and offline UI passed.")
