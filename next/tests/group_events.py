"""Real desktop pipe and disposable SQLCipher workspace. The WAHA peer is loopback only."""
import base64
import hashlib
import json
import shutil
import struct
from http.server import ThreadingHTTPServer
from queue import Queue
from tempfile import TemporaryDirectory
from threading import Event, Thread
from time import time
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace
from desktop import connect
from group_sync import FIRST, SECOND, SELF, MEMBER, OPAQUE, GRANT, Mock, poll, wait_background


class EventSocket:
    def upgrade(self):
        server = self.server
        self.protocol_version = "HTTP/1.1"
        self.close_connection = True
        if server.redirect:
            self.send_response(302)
            self.send_header("Location", f"http://127.0.0.1:{server.server_port}/untrusted")
            self.end_headers()
            return
        key = self.headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
        self.send_response(101)
        self.send_header("Upgrade", "websocket")
        self.send_header("Connection", "Upgrade")
        self.send_header("Sec-WebSocket-Accept", base64.b64encode(hashlib.sha1(key.encode()).digest()).decode())
        self.end_headers()
        self.closed = Event()
        server.peers.put(self)
        try:
            while data := self.connection.recv(512):
                if data[0] & 15 == 9:  # Respond to a masked ping.
                    payload = bytes(c ^ data[2+i % 4] for i, c in enumerate(data[6:]))
                    self.connection.sendall(bytes([138, len(payload)]) + payload)
        except ConnectionError:
            pass
        finally:
            self.closed.set()

    def send(self, body):
        frame = json.dumps(body).encode()
        # Split every JSON frame, including in the middle of its envelope.
        self.connection.sendall(b"\x01\x08" + frame[:8] + struct.pack("!BBH", 128, 126, len(frame)-8) + frame[8:])

    def drop(self):
        self.connection.sendall(b"\x88\x02\x03\xe9")


class Peer(EventSocket, Mock):
    def do_GET(self):
        server = self.server
        url = urlsplit(self.path)
        if url.path == "/api/watch/groups" and server.busy:
            self.send_error(503)
            return
        if url.path != "/ws":
            assert "synthetic" not in self.path
            return super().do_GET()
        query = parse_qs(url.query)
        if (query != {"session": ["watch"], "events": ["group.v2.participants"], "x-api-key": ["synthetic"]}
                or self.headers["Host"] != f"127.0.0.1:{server.server_port}"):
            server.bad.append("unexpected subscription")
            self.send_error(403)
            return
        self.upgrade()


def event(uid, kind, *people, group=FIRST, age=0):
    return dict(event="group.v2.participants", session="watch", id=uid,
                me=dict(id=SELF[1:]+"@c.us", lid="955001@lid"),
                payload=dict(group=dict(id=group), type=kind, timestamp=int(time()-age)*1000,
                             participants=list(people), _data=dict(body="discard-only")))


def check(home, server):
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", role="monitor", scope="all", code="",
             binding="测试专用", transport="waha")
        call("groups.exclude", generation=1, phones=["+12025550127"])
        options = dict(phone=SELF, confirm=True, interval=15, background=True,
                       confirmBackground=True, events=True)

        def start(**args):
            ticket = call("groupSync.probe", consent=True, source="watch", port=server.server_port,
                          secret="synthetic", **GRANT)["ticket"]
            assert poll(call, ticket)["phase"] == "ready"
            call("groupSync.start", ticket=ticket, **{**options, "confirmEvents": True, **args})
            return ticket

        def wait(**values):
            state = wait_background(call, lambda s: s["errors"] or s["rows"] and
                                    all(s["rows"][0][key] == value for key, value in values.items()))
            assert not state["errors"] and "synthetic" not in json.dumps(state), state
            return state["rows"][0]

        start(confirmEvents=False, expect_error="单独")
        start(background=False, expect_error="单独")
        assert server.peers.empty()
        ticket = start()
        peer = server.peers.get(timeout=10)
        wait(eventStatus="live", phase="waiting")
        groups = {r["externalId"]: r["id"] for r in call("groups.coverage", generation=1)["rows"]}

        def rows(tab="events", group=FIRST, **filters):
            return call("groups.list", groupId=groups[group], tab=tab, generation=1, **filters)["rows"]

        def batches():
            return call("automation.batches", account="", generation=1, channel="waha")["total"]

        assert not rows() and not any("participants" in path for path in server.requests)
        server.busy = True
        call("groupSync.now", ticket=ticket)
        wait(phase="reconnecting")
        server.busy = False
        call("groupSync.now", ticket=ticket)
        wait(phase="waiting", rounds=2)
        peer.send(dict(event("ignored", "join", MEMBER), event="message"))
        peer.send(event("role", "promote", MEMBER))
        peer.send(event("bad", "join", dict(id="955001@lid", role="participant"),
                        dict(id="12025550129@c.us", role="participant", pn="12025550131@c.us")))
        peer.send(event("other", "join", MEMBER, group="98765432@g.us"))
        excluded = dict(id="12025550127@c.us", role="participant")
        joined = event("members", "join", MEMBER, OPAQUE, excluded, age=120)
        peer.send(joined)
        wait(eventCount=1, eventCreated=1, eventPending=1, eventSkipped=4)
        assert len(rows(status="excluded")) == len(rows("identity")) == len(rows("members")) == 1
        assert not rows("identity")[0]["phone"]
        assert len(rows()) == 3 and "discard-only" not in json.dumps(rows())
        assert rows(status="notice")[0]["kind"] == "join"
        customer = rows("members")[0]["customer"]
        before = batches()
        peer.drop()
        peer = server.peers.get(timeout=12)
        wait(eventStatus="live", eventInterruptions=1)
        joined["payload"]["participants"].reverse()
        peer.send(joined)
        wait(eventDuplicates=3, eventCount=1)
        assert batches() == before and len(rows()) == 3
        peer.send(event("depart", "leave", dict(MEMBER, role="left"), age=90))
        wait(eventCount=2)
        assert rows("members", status="left")[0]["role"] == "admin"
        assert rows()[0]["kind"] == "leave" and "group.v2.participants" in rows()[0]["evidence"]
        peer.send(event("return", "join", MEMBER, age=30))
        peer.send(event("old", "leave", dict(MEMBER, role="left"), age=60))
        peer.send(event("across", "join", MEMBER, group=SECOND))
        wait(eventCount=4, eventCreated=1, eventSkipped=5)
        assert rows()[0]["kind"] == "rejoin" and rows(status="stale")[0]["kind"] == "leave"
        assert rows(group=SECOND)[0]["other"] == "一班"
        assert rows("members", status="active")[0]["customer"] == customer
        group = call("groups.directory", groupId=groups[FIRST])["selected"]
        call("groups.save", id=group["id"], name=group["name"], externalId=FIRST,
             generation=1, version=group["version"], watched=False)
        peer.send(event("paused", "leave", dict(MEMBER, role="left")))
        wait(eventSkipped=6)
        assert rows()[0]["kind"] == "rejoin"
        call("groupSync.stop", ticket=ticket)
        assert peer.closed.wait(5) and not call("groupSync.list")["rows"]

        # A redirect must not forward the handshake or disclose the key.
        server.redirect = True
        ticket = start()
        wait(eventStatus="unavailable", phase="waiting")
        server.redirect = False
        call("groupSync.stop", ticket=ticket)
        assert server.peers.empty() and not server.bad
        for mismatch in ("session", "me", "actual"):
            start()
            peer = server.peers.get(timeout=10)
            fake = event("wrong", "join", dict(id="12025550135@c.us", role="participant"), group=SECOND)
            if mismatch == "session":
                fake["session"] = "assistant"
            elif mismatch == "me":
                fake["me"]["id"] = "12025550199@c.us"
            else:
                wait(phase="waiting")
                server.me = "+12025550199"
            peer.send(fake)
            state = wait_background(call, lambda s: s["errors"])
            assert "身份" in state["errors"][0]["error"] and not state["rows"]
            assert peer.closed.wait(5) and len(rows(group=SECOND)) == 1
            server.me = SELF
        start()
        peer = server.peers.get(timeout=10)
        assert call("session.lock", disconnect=True) == dict(exists=True, background=False)
        assert peer.closed.wait(5)


def check_ui(context, home, server):
    page, proc, errors = connect(context, home)
    dialog = page.locator("dialog[open]").last

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        click("同步群组", page.locator(".grp:visible"))
        dialog.locator("input[name=secret]").fill("synthetic")
        dialog.get_by_label("我同意核对").check()
        click("核对身份")
        dialog.get_by_label("同步频率").select_option("15")
        option = dialog.get_by_label("我同意实时监测")
        expect(option).to_have_count(0)
        dialog.get_by_label("我同意在工作区").check()
        expect(option).not_to_be_checked()
        option.check()
        dialog.get_by_label("查询并补齐成员姓名和头像").uncheck()
        expect(dialog).to_contain_text("服务端日志可能记录密钥")
        dialog.get_by_label("我已核实").check()
        click("开始同步")
        expect(dialog).to_contain_text("实时进退群 · 已连接")
        peer = server.peers.get(timeout=10)
        peer.send(event("from-ui", "join", dict(OPAQUE, id="40001234@lid", pn="12025550134@c.us"), group=SECOND))
        expect(dialog).to_contain_text("本次更新 1 条")
        expect(dialog).to_contain_text("新建客户 1 位")
        click("停止同步")
        expect(dialog).to_contain_text("实时进退群 · 已停止")
        assert peer.closed.wait(5) and not errors, errors
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)


def revoke(home, server):
    with workspace(home) as call:
        ticket = call("groupSync.probe", consent=True, source="watch", port=server.server_port,
                      secret="synthetic", **GRANT)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("groupSync.start", ticket=ticket, phone=SELF, confirm=True, interval=15,
             background=True, confirmBackground=True, events=True, confirmEvents=True)
        peer = server.peers.get(timeout=10)
        # Exercise backpressure with more observations than fit in the bounded queue.
        burst = event("bulk", "join", *(dict(OPAQUE, id=f"912300{i}@lid") for i in range(300)), group=SECOND)
        peer.send(burst)
        wait_background(call, lambda s: s["rows"] and s["rows"][0]["eventPending"] == 300)
        burst["payload"]["participants"].reverse()
        peer.send(burst)
        state = wait_background(call, lambda s: s["rows"] and s["rows"][0]["eventDuplicates"] == 300)
        assert state["rows"][0]["eventCreated"] == 0 and state["rows"][0]["eventPending"] == 300
        call("maintenance.account", code="", role="monitor", operation="pause", revision=1)
        failed = wait_background(call, lambda s: s["errors"])
        assert "授权" in failed["errors"][0]["error"] and peer.closed.wait(5)
        call("maintenance.account", code="", role="monitor", operation="revoke", revision=2, confirm=True)
        assert not call("groupSync.list")["rows"]


if __name__ == "__main__":
    expect.set_options(timeout=30000)
    with ThreadingHTTPServer(("127.0.0.1", 0), Peer) as server, TemporaryDirectory() as home:
        server.me, server.peers = SELF, Queue()
        server.requests, server.bad = [], []
        server.repeat = server.redirect = server.busy = False
        server.directory = [dict(id=FIRST, subject="一班"), dict(id=SECOND, subject="二班")]
        Thread(target=server.serve_forever, daemon=True).start()
        try:
            check(home, server)
            with sync_playwright() as pw:
                browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
                check_ui(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home, server)
                browser.close()
            revoke(home, server)
            assert not server.bad
        finally:
            server.shutdown()
    print("Scoped WAHA participant events, replay, recovery, account isolation, offline UI and revocation passed.")
