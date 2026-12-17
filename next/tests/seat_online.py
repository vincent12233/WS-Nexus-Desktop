"""Loopback-only WAHA groups, isolated SQLCipher workspaces and synthetic seats."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from itertools import count
import json
from tempfile import TemporaryDirectory
from threading import Event, Thread
from time import monotonic, sleep, time
from urllib.parse import parse_qs, unquote, urlsplit

from capture import workspace
from device import grant, poll, rejected

SELF, VIP = "+12025550131", "+12025550132"
FIRST, SECOND = "12345601@g.us", "12345602@g.us"
TITLE = "周五测试班"
PEER = "12025550133@c.us"


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        server = self.server
        url = urlsplit(self.path)
        path = unquote(url.path).strip("/").split("/")
        query = parse_qs(url.query)
        try:
            assert path[0] == "api" and self.headers["X-Api-Key"] == "test"
            if path[1] == "sessions":
                assert not query and len(path) == 3
                role = path[2]
                if server.pause == (role, "identity"):
                    server.pause = None
                    server.blocked.set()
                    assert server.release.wait(20)
                data = dict(name=role, status="WORKING", me=dict(id=server.me(role)))
            else:
                role = path[1]
                offset, limit = int(query.pop("offset")[0]), int(query.pop("limit")[0])
                assert 0 <= offset and 0 < limit <= 100
                if path[2:] == ["groups"]:
                    assert query == dict(exclude=["participants"], sortBy=["id"], sortOrder=["asc"])
                    group, rows = "", server.groups[role]
                else:
                    assert path[2:] == ["chats", path[3], "messages"] and query == {"downloadMedia": ["false"]}
                    group, rows = path[3], server.messages[role, path[3]]
                server.pages.append((role, group, offset))
                if server.shift_once == (role, group, offset):
                    server.shift_once = None
                    server.incoming(role, group, "翻页中到达", stamp=1730000001)
                if server.fail_once == (role, group, offset):
                    server.fail_once = None
                    self.reply({}, 503)
                    return
                if server.pause == (role, group):
                    server.pause = None
                    server.blocked.set()
                    assert server.release.wait(20)
                data = rows[offset:offset+min(server.page_size, limit)]
        except (AssertionError, IndexError, KeyError, ValueError) as exc:
            server.errors.append((self.path, repr(exc)))
            self.send_error(400)
            return
        self.reply(data)

    def do_POST(self):
        server = self.server
        try:
            assert self.path in ("/api/sendText","/api/sendFile","/api/sendVoice","/api/sendImage","/api/sendVideo") and self.headers["X-Api-Key"] == "test"
            server.attempts += 1
            if server.mode == "drop-before":
                self.close_connection = True
                return
            post = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            server.posts.append(post)
            if server.mode == "drop-after":
                self.close_connection = True
                return
            media = self.path != "/api/sendText"
            if media:
                voice = self.path == "/api/sendVoice"
                assert set(post) == {"session", "chatId", "file", "convert" if voice else "caption"}
                assert post["convert"] is True if voice else isinstance(post["caption"], str) and len(post["caption"]) <= 1024
                assert set(post["file"]) == {"filename", "mimetype", "data"}
                mime = post["file"]["mimetype"].split("/")[0]
                audio = "sendFile" if post.get("caption") else "sendVoice"
                assert self.path == "/api/" + {"audio":audio,"image":"sendImage","video":"sendVideo"}.get(mime,"sendFile")
            else:
                fields = {"session", "chatId", "text", "linkPreview"}
                if post.get("reply_to"):
                    fields.add("reply_to")
                assert set(post) == fields and post["linkPreview"] is False
            role, group = post["session"], post["chatId"]
            rows = server.messages[role, group]
            if server.mode == "text-receipt":
                assert media
                self.reply(dict(id=f"true_{group}_wrong", type="chat", body="文字回包", fromMe=True,
                                to=group, timestamp=int(time()), ack=1))
                return
            if server.mode == "wrong-caption":
                assert media and post["caption"]
                self.reply(dict(id=f"true_{group}_wrong", hasMedia=True, caption="其他附件说明", fromMe=True,
                                to=group, timestamp=int(time()), ack=1))
                return
            if server.mode != "ok":
                self.reply({}, {"reject": 403, "unknown": 502}[server.mode])
                return
            receipt = dict(id=f"true_{group}_sent{len(server.posts)}", body=post.get("text",""), hasMedia=media, fromMe=True,
                           to=group, timestamp=int(time()), ack=1, **{"from": server.me(role)})
            if "caption" in post:
                receipt["caption"] = post["caption"]
            # History can append the original sender suffix and supply a later delivery status.
            rows.insert(0, dict(receipt, id=receipt["id"]+"_"+server.me(role), ack=3))
            self.reply(receipt, 201)
        except (AssertionError, KeyError, ValueError) as exc:
            server.errors.append((self.path, repr(exc)))
            self.send_error(400)

    def reply(self, data, status=200):
        body = json.dumps(data).encode()
        try:
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass  # A stopped job can cancel its in-flight GET.


class Server(ThreadingHTTPServer):
    def __init__(self):
        super().__init__(("127.0.0.1", 0), Handler)
        self.port, self.page_size = self.server_port, 1
        self.pause, self.fail_once, self.shift_once, self.mode = None, None, None, "ok"
        self.blocked, self.release = Event(), Event()
        self.attempts = 0
        self.posts, self.pages, self.errors = [], [], []
        self.phones = dict(support=SELF, vip=VIP)
        self.groups, self.messages, self.sequence = {}, {}, count()
        for role in self.phones:
            self.groups[role] = [dict(id=group, subject=TITLE) for group in (FIRST, SECOND)]
            for group in (FIRST, SECOND):
                self.messages[role, group] = []
                self.incoming(role, group, "客服群来信" if role == "support" else "VIP 群来信", stamp=1730000000)

    def me(self, role):
        return self.phones[role][1:]+"@c.us"

    def incoming(self, role, group, text, sender=PEER, stamp=None):
        row = dict(id=f"false_{group}_M{next(self.sequence)}_{sender}", type="chat", body=text, fromMe=False,
                   to=self.me(role), participant=sender, timestamp=stamp or int(time()), **{"from": group})
        self.messages[role, group].insert(0, row)
        return row

    def __enter__(self):
        self.thread = Thread(target=self.serve_forever, daemon=True)
        self.thread.start()
        return self

    def __exit__(self, *args):
        self.release.set()
        self.shutdown()
        self.thread.join()
        super().__exit__(*args)
        assert not self.errors, self.errors


def wait(read, expected, timeout=20):
    deadline = monotonic()+timeout
    while monotonic() < deadline:
        state = read()
        if expected(state):
            return state
        sleep(.05)
    raise AssertionError(state)


def directory(call, seat):
    return wait(lambda: call("seat.directory", **seat, query="", offset=0), lambda page: page["ready"])


def connect(call, server, role="support", account="S", send=True, send_files=False):
    """Bind maintenance.account first. Returns a session usable only by this Bridge process."""
    auth = dict(grant(call, account), role=role)
    config = call("device.info", **auth)
    assert not config["archive"] and not config["media"] and config["transport"] == "waha"
    probe = call("device.probe", **auth, port=server.port, source=role, secret="test", manage=True, consent=True)
    ticket = probe["ticket"]
    state = poll(call, ticket)
    assert state["phase"] == "ready" and state["phone"] == server.phones[role], state
    seat = dict(ticket=ticket, role=role, account=account)
    call("device.start", **seat, scope="rooms", background=True, interval=0, confirm=True, send=send, sendFiles=send_files)
    directory(call, seat)
    return seat


def settled(call, seat, after=-1):
    return wait(lambda: call("device.poll", **seat),
                lambda row: row["phase"] == "waiting" and row["rounds"] > after)


def watch(call, seat, jid, room=0):
    result = call("seat.watch", **seat, id=room, jid=jid, title=TITLE, expectedName=TITLE if room else "", confirm=True)
    return dict(seat, id=result["id"], jid=jid)


def draft(call, room, text):
    page = call("assistant.room", **room)
    call("assistant.room", **room, op="draft", expectedDraft=page["draft"], text=text)
    return dict(room, expectedDraft=text, through=page["through"])


def review(call, proof):
    preview = call("seat.prepare", **proof)
    assert (preview["jid"], preview["text"]) == (proof["jid"], proof["expectedDraft"].strip())
    return dict(proof, operation=preview["operation"], confirm=True)


def submit(call, server, proof, phase, reply_to=None):
    size = len(server.posts)
    if phase == "sent":
        server.blocked.clear()
        server.release.clear()
        server.pause = (proof["role"], "identity")
    result = call("seat.send", **proof)
    if phase == "sent":
        assert server.blocked.wait(10)
        try:
            call("seat.unwatch", **proof, expect_error="正在发送")
            assert len(server.posts) == size
        finally:
            server.release.set()
    assert result["phase"] == "sending"
    operation = result["operation"]
    call("seat.poll", operation=operation, role="vip", account="V", expect_error="失效")
    reply = wait(lambda: call("seat.poll", operation=operation, role=proof["role"], account=proof["account"]),
                 lambda row: row["phase"] != "sending")
    assert reply["phase"] == phase, reply
    expected = dict(session=proof["role"], chatId=proof["jid"], text=proof["expectedDraft"].strip(), linkPreview=False)
    if reply_to:
        expected["reply_to"] = reply_to
    assert server.posts[size:] == [expected]


def quoted_reply(home, server):
    incoming = f"false_{FIRST}_MSG__ONE_{PEER}"
    server.messages["support", FIRST][0]["id"] = incoming
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", code="S", role="support", binding="席位", scope="all")
        seat = connect(call, server)
        previous = settled(call, seat)["rounds"]
        room = watch(call, seat, FIRST)
        other = watch(call, seat, SECOND)
        settled(call, seat, previous)
        foreign = call("assistant.room", **other)["messages"][0]["id"]
        for outgoing, external in [(False, incoming), (True, f"true_{FIRST}_sent1")]:
            target = call("assistant.room", **room)["messages"][-1]
            assert target["canQuote"] and target["outgoing"] == outgoing
            proof = draft(call, room, "引用自己" if outgoing else "引用群成员")
            call("seat.prepare", **proof, quoteId=foreign, expect_error="核对")
            quoted = dict(proof, quoteId=target["id"])
            preview = call("seat.prepare", **quoted)
            assert preview["quote"] == dict(sender=target["sender"], text=target["text"], outgoing=outgoing)
            # A confirmed quote cannot silently be turned into an ordinary send.
            call("seat.send", **proof, operation=preview["operation"], confirm=True, expect_error="核对")
            submit(call, server, review(call, quoted), "sent", reply_to=external)
        assert server.attempts == 2
        # A repeated server acceptance must not erase a platform failure.
        for ack, label in [(-1, "平台报告失败"), (1, "平台报告失败"), (3, "已读")]:
            server.messages["support", FIRST][0]["ack"] = ack
            rounds = settled(call, seat)["rounds"]
            call("device.now", **seat)
            settled(call, seat, rounds)
            assert call("assistant.room", **room)["messages"][-1]["delivery"] == label


def shifted_pages(home, server):
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", code="S", role="support", binding="席位", scope="all")
        seat = connect(call, server)
        previous = settled(call, seat)["rounds"]
        room = watch(call, seat, FIRST)
        state = settled(call, seat, previous)
        rows = server.messages["support", FIRST]

        # A page overlapping only the previous tail must be replayed in this pass.
        server.page_size = 2
        server.incoming("support", FIRST, "第一条", stamp=1730000001)
        server.incoming("support", FIRST, "第二条", stamp=1730000001)
        server.shift_once = ("support", FIRST, 2)
        call("device.now", **seat)
        state = settled(call, seat, state["rounds"])
        assert len(call("assistant.room", **room)["messages"]) == 4

        # WAHA may return a new message after the previous edge in the same second.
        server.page_size = 1
        server.incoming("support", FIRST, "同秒来信", stamp=rows[0]["timestamp"])
        rows.insert(1, rows.pop(0))
        call("device.now", **seat)
        state = settled(call, seat, state["rounds"])
        assert len(call("assistant.room", **room)["messages"]) == 5

        # During a disconnect deleting the first row shifts a pending row to offset zero.
        server.incoming("support", FIRST, "待接收")
        server.incoming("support", FIRST, "已接收")
        server.fail_once = ("support", FIRST, 1)
        call("device.now", **seat)
        wait(lambda: call("device.poll", **seat), lambda row: row["phase"] == "reconnecting")
        rows.pop(0)
        server.incoming("support", FIRST, "迟到的历史", stamp=1730000000)
        rows.append(rows.pop(0))
        state = settled(call, seat, state["rounds"])
        page = call("assistant.room", **room)
        assert page["unread"] == 2 and len(page["messages"]) == 8
        assert any(m["text"] == "迟到的历史" for m in page["messages"])
        assert {m["text"] for m in page["messages"][-2:]} == {"待接收", "已接收"}

        # An unordered response cannot supply a shortcut for the next scan.
        rows.clear()
        for second in (2, 1, 3):
            server.incoming("support", FIRST, f"乱序{second}", stamp=1730000000+second)
        call("device.now", **seat)
        state = settled(call, seat, state["rounds"])
        server.incoming("support", FIRST, "乱序补收", stamp=1730000002)
        rows.append(rows.pop(0))
        call("device.now", **seat)
        settled(call, seat, state["rounds"])
        assert any(m["text"] == "乱序补收" for m in call("assistant.room", **room)["messages"])


def reconnect_and_refresh(call, server, seat, one, second_id):
    previous = settled(call, seat)["rounds"]
    two = watch(call, seat, SECOND, second_id)
    previous = settled(call, seat, previous)["rounds"]
    # Both groups have the same subject, text and raw message token. Only the sender differs.
    text = "同名群的相同内容"
    first = server.incoming("support", FIRST, text)
    second = server.incoming("support", SECOND, text, sender="221@lid")
    first["id"] = f"false_{FIRST}_SAME_{PEER}"
    second["id"] = f"false_{SECOND}_SAME_221@lid"
    server.messages["support", SECOND].insert(1, first)  # Deliberately misrouted page.
    server.pages.clear()
    failure = server.fail_once = ("support", SECOND, 1)
    call("device.now", **seat)
    wait(lambda: call("device.poll", **seat), lambda result: result["phase"] == "reconnecting")
    done = settled(call, seat, previous)
    assert server.pages.count(failure) == 2 and done["retries"] == 0, server.pages
    assert done["invalid"] == 1 and done["linked"] == 2, done
    for room, sender in ((one, "+12025550133"), (two, "221@lid")):
        messages = call("assistant.room", **room)["messages"]
        assert [m["sender"] for m in messages if m["text"] == text] == [sender]

    # A disconnected directory refresh must discard any entries read before the outage.
    renamed = "更名后的第一群"
    server.pages.clear()
    server.fail_once = ("support", "", 1)
    call("seat.refresh", **seat)
    wait(lambda: call("device.poll", **seat), lambda row: row["phase"] == "reconnecting")
    server.groups["support"] = [dict(id=FIRST, subject=renamed)]
    call("device.now", **seat)
    row, = directory(call, seat)["rows"]
    assert row == dict(jid=FIRST, title=renamed, id=one["id"], watching=False, media=False)
    paused = settled(call, seat, done["rounds"])
    assert not paused["watching"] and paused["notice"]
    assert all(not group for _, group, _ in server.pages)
    for room in (one, two):
        call("seat.watch", **room, title=TITLE, confirm=True, expect_error="授权")
    call("seat.watch", **one, title=renamed, confirm=True)
    resumed = settled(call, seat, paused["rounds"])
    assert resumed["watching"] == [one["id"]]
    assert call("assistant.room", **one)["title"] == renamed
    assert call("assistant.room", **two)["title"] == TITLE


def check(home, server):
    # Include several one-item pages, a fully filtered page and a hidden sender.
    stream = server.messages["support", FIRST]
    server.incoming("support", FIRST, "匿名成员", "111@lid", stamp=1730000001)
    server.incoming("support", FIRST, "已排除", "12025550134@c.us", stamp=1730000002)
    stream.insert(0, dict(stream[0], id="ignored", body="媒体说明", type="image", hasMedia=True))
    with workspace(home, create=True) as call:
        for account, role in (("S", "support"), ("V", "vip")):
            call("maintenance.account", operation="bind", code=account, role=role, binding="测试-"+account,
                 scope="all", transport="waha")
        call("registry.save", row=dict(phone="+12025550133", device="仅登记", slot="003"))
        call("maintenance.exclude", phone="12025550134", reason="测试排除")
        registry = call("registry.list")
        local = call("assistant.room", role="support", account="S", op="create", name=TITLE)["id"]
        call("assistant.room", role="support", account="S", id=local, op="draft", text="原草稿")
        auth = grant(call, "S")
        call("device.info", **auth, role="vip", expect_error="授权")
        call("device.probe", **auth, role="support", consent=True, expect_error="授权")
        support = connect(call, server)
        assert settled(call, support)["watching"] == []
        rows = directory(call, support)["rows"]
        assert [(r["jid"], r["title"], r["id"]) for r in rows] == [(FIRST, TITLE, 0), (SECOND, TITLE, 0)]
        assert call("seat.directory", **support, query=SECOND)["rows"] == rows[1:]
        call("seat.directory", **dict(support, role="vip"), expect_error="授权")
        call("seat.directory", **dict(support, account="V"), expect_error="授权")
        call("seat.watch", **support, id=0, jid=FIRST, title=TITLE, expect_error="授权")
        call("seat.watch", **support, id=0, jid=FIRST, title="过期群名", confirm=True, expect_error="授权")
        assert all(group == "" for _, group, _ in server.pages)

        previous = settled(call, support)["rounds"]
        one = watch(call, support, FIRST, local)
        settled(call, support, previous)
        assert one["id"] == local
        room = call("assistant.room", **one)
        assert room["draft"] == "原草稿" and room["unread"] == 0
        assert [(m["text"], m["sender"]) for m in room["messages"]] == [
            ("客服群来信", "+12025550133"), ("匿名成员", "111@lid")]
        assert [p for _, group, p in server.pages if group] == list(range(len(stream)+1))

        # Stop while a GET is outstanding. Reselect the exact same group before releasing the old page.
        previous = settled(call, support)["rounds"]
        server.pause = ("support", SECOND)
        two = watch(call, support, SECOND)
        assert server.blocked.wait(10), server.pages
        assert two["id"] != local
        call("seat.unwatch", **two)
        server.messages["support", SECOND] = []
        server.incoming("support", SECOND, "重新授权后", stamp=1730000000)
        assert watch(call, support, SECOND, two["id"]) == two
        server.release.set()
        settled(call, support, previous)
        assert [m["text"] for m in call("assistant.room", **two)["messages"]] == ["重新授权后"]
        call("seat.unwatch", **two)

        # Read through the previous boundary until a strictly older second.
        previous = settled(call, support)["rounds"]
        recent = server.incoming("support", FIRST, "在线新消息")
        stream[:] = [row for row in stream if row["id"] != "ignored"]
        server.pages.clear()
        call("device.now", **support)
        settled(call, support, previous)
        assert [p for _, group, p in server.pages if group] == [0, 1, 2], server.pages
        state = call("assistant.room", **one)
        assert state["unread"] == 1 and len(state["messages"]) == 3
        call("seat.prepare", **one, expectedDraft="原草稿", through=state["through"], expect_error="最新消息")
        call("assistant.room", **one, op="read", last=state["through"])
        stale = review(call, draft(call, one, "旧草稿"))
        proof = draft(call, one, "  确认发往第一群  ")
        call("seat.send", **stale, expect_error="草稿")
        call("seat.prepare", **dict(proof, jid=SECOND), expect_error="授权")
        assert not server.posts
        confirmed = review(call, proof)
        submit(call, server, confirmed, "sent")
        call("seat.send", **confirmed, expect_error="授权")
        recent["id"] = recent["id"].removesuffix("_"+PEER)
        previous = settled(call, support)["rounds"]
        call("device.now", **support)
        settled(call, support, previous)
        state = call("assistant.room", **one)
        outgoing = [m for m in state["messages"] if m["outgoing"]]
        assert len(state["messages"]) == 4 and not state["draft"] and not state["unread"]
        assert len(outgoing) == 1 and outgoing[0]["delivery"] == "已读"
        assert len(server.posts) == 1

        server.mode = "reject"
        proof = draft(call, one, "需核对的消息")
        submit(call, server, review(call, proof), "failed")
        assert call("assistant.room", **one)["draft"] == proof["expectedDraft"]
        server.mode = "unknown"
        submit(call, server, review(call, proof), "unknown")
        assert call("assistant.room", **one)["needsReview"]
        call("seat.send", **review(call, proof), expect_error="阻止重发")
        assert len(server.posts) == 3
        assert call("session.lock", disconnect=True) == dict(exists=True, background=False)

    # Unknown deliveries and room links survive a restart, authorization to receive does not.
    with workspace(home) as call:
        support = connect(call, server)
        assert not settled(call, support)["watching"]
        one = watch(call, support, FIRST, local)
        preview = call("seat.prepare", **dict(proof, **one))
        assert preview["unconfirmedAt"]
        resolve = dict(proof, **one, operation=preview["operation"], confirm=True)
        call("seat.resolve", **resolve, verified="sent")
        reconnect_and_refresh(call, server, support, one, two["id"])
        state = call("assistant.room", **one)
        assert not state["needsReview"] and not state["draft"] and len(server.posts) == 3

        vip = connect(call, server, "vip", "V", send=False)
        previous = settled(call, vip)["rounds"]
        private = watch(call, vip, FIRST)
        settled(call, vip, previous)
        assert private["id"] != local
        assert [m["text"] for m in call("assistant.room", **private)["messages"]] == ["VIP 群来信"]
        call("assistant.room", **dict(private, id=local), expect_error="本账号")
        call("seat.prepare", **draft(call, private, "只读连接"), expect_error="只允许接收")
        call("seat.unwatch", **dict(vip, id=local), expect_error="授权")
        assert call("registry.list") == registry and call("workspace.snapshot")["customerCount"] == 0
        assert call("assistant.pending", all=True)["total"] == 0

        # Revocation between the request and its reply must prevent a late write to the archived room.
        settled(call, support)
        server.blocked.clear()
        server.release.clear()
        server.pause = ("support", FIRST)
        server.incoming("support", FIRST, "撤权后不得写入")
        call("device.now", **support)
        assert server.blocked.wait(10)
        call("maintenance.account", operation="revoke", code="S", role="support", revision=1, confirm=True)
        server.release.set()
        wait(lambda: call("device.list"), lambda result: all(row["account"] != "S" for row in result["rows"]))
        rejected(lambda: call("seat.directory", **support), "授权|结束")
        archived = call("assistant.room", **one)
        assert not archived["enabled"] and archived["messages"] == state["messages"]
        assert call("assistant.room", **private)["draft"] == "只读连接"
        assert len(server.posts) == 3


def revoke_during_identity(home, server):
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", code="S", role="support", binding="席位", scope="all")
        seat = connect(call, server)
        previous = settled(call, seat)["rounds"]
        one = watch(call, seat, FIRST)
        two = watch(call, seat, SECOND)
        settled(call, seat, previous)
        proof = review(call, draft(call, one, "撤权后不能发出"))
        server.pause = ("support", "identity")
        call("seat.send", **proof)
        assert server.blocked.wait(10)
        try:
            call("seat.unwatch", **one, expect_error="正在发送")
            call("seat.unwatch", **two)
            call("maintenance.account", operation="revoke", code="S", role="support", revision=1, confirm=True)
        finally:
            server.release.set()
        wait(lambda: call("device.list"), lambda state: not state["rows"])
        assert not server.posts
        assert call("assistant.room", **one)["draft"] == proof["expectedDraft"]


def interrupted_post(home, server):
    # A missing HTTP reply cannot tell the caller whether the server read the body.
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", code="S", role="support", binding="席位", scope="all")
        seat = connect(call, server)
        previous = settled(call, seat)["rounds"]
        room = watch(call, seat, FIRST)
        settled(call, seat, previous)
        for number, mode in enumerate(("drop-before", "drop-after"), 1):
            server.mode = mode
            proof = draft(call, room, "断连测试 " + str(number))
            start = review(call, proof)
            call("seat.send", **start)
            answer = wait(lambda: call("seat.poll", role="support", account="S", operation=start["operation"]),
                          lambda row: row["phase"] != "sending")
            assert answer["phase"] == "unknown", answer
            pending = review(call, proof)
            call("seat.send", **pending, expect_error="阻止重发")
            call("seat.resolve", **review(call, proof), verified="failed")
            assert call("assistant.room", **room)["draft"] == proof["expectedDraft"]
            assert server.attempts == number and len(server.posts) == number - 1, (server.attempts, server.posts)


if __name__ == "__main__":
    with TemporaryDirectory() as home, Server() as server:
        shifted_pages(home, server)
    with TemporaryDirectory() as home, Server() as server:
        quoted_reply(home, server)
    with TemporaryDirectory() as home, Server() as server:
        interrupted_post(home, server)
    with TemporaryDirectory() as home, Server() as server:
        revoke_during_identity(home, server)
    with TemporaryDirectory() as home, Server() as server:
        check(home, server)
    print("Synthetic WAHA group seats: directory changes, isolation, reconnect, incremental sync, stop/reselect, sends, receipts and revocation passed")
