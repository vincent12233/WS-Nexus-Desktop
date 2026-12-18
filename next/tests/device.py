"""Disposable SQLCipher workspaces and a GET-only WAHA double bound to loopback."""
from base64 import b64encode
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import re
import sys
from struct import pack
from tempfile import TemporaryDirectory
from threading import Event, Thread
from time import monotonic, sleep
from urllib.parse import parse_qs, unquote, urlsplit
from zlib import compress, crc32

from capture import workspace, group_customer


SELF = "+12025550121"
CONTACT = "+12025550123"
OTHER = "+12025550124"
CHATS = "/api/default/chats"
SESSION = "/api/sessions/default"
QR = "/api/default/auth/qr"


def solid_png():
    # Every pixel is the same RGB value. No pairing token, pattern or metadata.
    def chunk(tag, data):
        return pack(">I", len(data)) + tag + data + pack(">I", crc32(tag + data))
    header = pack(">IIBBBBB", 160, 160, 8, 2, 0, 0, 0)
    scanline = b"\x00" + bytes((108, 114, 193)) * 160
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", compress(scanline * 160)) + chunk(b"IEND", b"")
    return b64encode(png).decode("ascii")


def jid(phone):
    return phone.removeprefix("+") + "@c.us"


def message(phone, key, text, outgoing=False, stamp=1730000000):
    sender, recipient = (SELF, phone) if outgoing else (phone, SELF)
    return {"id": f"{str(outgoing).lower()}_{jid(phone)}_{key}", "body": text,
            "timestamp": stamp, "fromMe": outgoing, "from": jid(sender), "to": jid(recipient),
            "type": "chat", "hasMedia": False}


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        mock = self.server
        path = unquote(urlsplit(self.path).path)
        query = parse_qs(urlsplit(self.path).query, keep_blank_values=True)
        mock.requests.append(self.path)
        try:
            assert self.headers["Host"] == f"127.0.0.1:{mock.port}"
            assert self.headers.get("Content-Length", "0") == "0"
            assert self.headers["X-Api-Key"] == "test" and "test" not in self.path
            assert "application/json" in self.headers.get("Accept", "")
            if mock.pause_on == path:
                mock.pause_on = None
                mock.blocked.set()
                assert mock.release.wait(timeout=15), "test did not resume the response"
            if path == SESSION:
                assert not query
                me = {"id": mock.phone[1:] + ":2@c.us"} if mock.status == "WORKING" else None
                data = {"name": "default", "status": mock.status, "me": me}
            elif path == QR:
                assert mock.status == "SCAN_QR_CODE" and query == {"format": ["base64"]}
                data = {"mimetype": "image/png", "data": solid_png()}
            else:
                if path == CHATS:
                    records = mock.chats
                else:
                    match = re.fullmatch(CHATS + r"/([^/]+)/messages", path)
                    assert match and match[1] in mock.messages, path
                    assert query.pop("downloadMedia") == ["false"]
                    records = mock.messages[match[1]]
                assert set(query) == {"offset", "limit"}, query
                offset, limit = int(query["offset"][0]), int(query["limit"][0])
                assert offset >= 0 and 0 < limit <= 100
                mock.pages.append((path, offset))
                if path == mock.repeat:
                    offset = 0
                # Short pages must not truncate the scan, including pages with ignored chats.
                data = records[offset:offset + min(limit, mock.page_size)]
        except (AssertionError, KeyError, TypeError, ValueError) as exc:
            mock.errors.append((self.path, str(exc)))
            self.send_error(400)
            return
        body = json.dumps(data, ensure_ascii=False).encode()
        try:
            self.send_response(200)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass  # A stopped import may cancel its in-flight request.

    def send_error(self, code, *args):
        self.server.errors.append((self.command, self.path, code))
        super().send_error(code, *args)


@contextmanager
def server():
    """Use with server() as mock. Connect to 127.0.0.1:mock.port with default / test."""
    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as mock:
        mock.port = mock.server_port
        mock.phone, mock.status = SELF, "WORKING"
        mock.page_size = 2
        mock.requests, mock.pages, mock.errors = [], [], []
        mock.pause_on = mock.repeat = None
        mock.release, mock.blocked = Event(), Event()
        mock.chats = [{"id": jid(CONTACT), "archived": True}, {"id": "12025550125@g.us"},
                      {"id": "12025550126@lid"}, {"id": jid(OTHER), "archived": False}]
        mock.messages = {
            jid(CONTACT): [message(CONTACT, "M2", "合成回复", True, 1730000001000),
                           message(CONTACT, "M1", "合成来信")],
            jid(OTHER): [message(OTHER, "M3", "仅登记号码的来信", stamp=1730000002)]
        }
        thread = Thread(target=mock.serve_forever, daemon=True)
        thread.start()
        try:
            yield mock
            assert not mock.errors, mock.errors
        finally:
            mock.release.set()
            mock.shutdown()
            thread.join()


def grant(call, code="A"):
    row = next(a for a in call("maintenance.accounts")["rows"] if a["code"] == code)
    return dict(account=code, generation=row["generation"], revision=row["revision"])


def account(call, code="A"):
    call("maintenance.account", operation="bind", code=code, role="assistant",
         binding=f"测试-{code}", scope="all", transport="waha")
    call("assistant.authorize", account=code, archive=True)
    return grant(call, code)


def poll(call, ticket, blocked=None):
    deadline = monotonic() + 15
    while monotonic() < deadline:
        if blocked and blocked.is_set():
            return
        result = call("device.poll", ticket=ticket)
        if result["phase"] in ("ready", "offline", "code", "done", "waiting"):
            return result
        sleep(0.02)
    raise AssertionError("No terminal state or expected HTTP request")


def probe(call, mock, auth):
    response = call("device.probe", **auth, source="default", port=mock.port, secret="test", consent=True)
    assert response["phase"] == "checking"
    ticket = response["ticket"]
    return ticket, poll(call, ticket)


def sync(call, mock, auth, blocked=None):
    ticket, state = probe(call, mock, auth)
    assert state["phase"] == "ready" and state["phone"] == SELF, state
    call("device.start", ticket=ticket, scope="all", confirm=True)
    result = poll(call, ticket, blocked)
    if blocked:
        assert blocked.is_set(), result
        return ticket
    assert result["phase"] == "done", result
    return result


def rejected(operation, reason):
    # A rejected probe can surface on either the initial call or a subsequent asynchronous poll.
    try:
        operation()
    except AssertionError as exc:
        reply = exc.args[0] if exc.args else None
        assert isinstance(reply, dict) and re.search(reason, reply.get("error", "")), reply
        return
    raise AssertionError(f"Expected a Bridge error matching {reason}")


def check_code(home, call, mock, auth):
    def show_once(auth):
        ticket, _ = probe(call, mock, auth)
        assert call("device.code", ticket=ticket, confirm=True)["phase"] == "loadingCode"
        result = poll(call, ticket)
        assert result["phase"] == "code" and result["image"] == "data:image/png;base64," + solid_png()
        again = call("device.poll", ticket=ticket)
        assert again["phase"] == "code" and not again.get("image")
        return ticket

    mock.status = "SCAN_QR_CODE"
    ticket, state = probe(call, mock, auth)
    assert state["phase"] == "offline" and state["status"] == mock.status
    assert mock.requests == [SESSION]
    call("device.code", ticket=ticket, confirm=False, expect_error="确认")
    assert mock.requests == [SESSION]
    mock.status = "STOPPED"
    ticket, state = probe(call, mock, auth)
    assert state["phase"] == "offline" and state["status"] == "STOPPED"
    rejected(lambda: call("device.code", ticket=ticket, confirm=True), "扫码|配对|已结束")
    assert mock.requests == [SESSION, SESSION]
    mock.status = "SCAN_QR_CODE"

    # Stop and revoke while the image is still in flight. Neither operation may publish it.
    with workspace(home) as peer:
        for stop in (True, False):
            ticket, _ = probe(call, mock, auth)
            mock.blocked.clear()
            mock.release.clear()
            mock.pause_on = QR
            assert call("device.code", ticket=ticket, confirm=True)["phase"] == "loadingCode"
            try:
                assert mock.blocked.wait(8), mock.requests
                if stop:
                    call("device.stop", ticket=ticket)
                else:
                    peer("assistant.authorize", account="A", archive=False)
            finally:
                mock.release.set()
            rejected(lambda: poll(call, ticket), "已结束" if stop else "授权")
            if not stop:
                peer("assistant.authorize", account="A", archive=True)
                auth = grant(call)

        ticket = show_once(auth)
        before = len(mock.requests)
        peer("assistant.authorize", account="A", archive=False)
        call("device.poll", ticket=ticket, expect_error="授权")
        peer("assistant.authorize", account="A", archive=True)
        call("device.check", ticket=ticket, expect_error="已结束")
        assert len(mock.requests) == before
        auth = grant(call)

    ticket = show_once(auth)
    assert mock.requests.count(QR + "?format=base64") == 4
    mock.status = "WORKING"
    call("device.check", ticket=ticket)
    ready = poll(call, ticket)
    assert ready["phase"] == "ready" and ready["phone"] == SELF and not ready.get("image")
    assert not mock.pages and not call("device.info", **auth)["phone"]
    return ticket, auth


def check_filing(home, mock):
    # Newest-first pages split the question from its answer. Only one phone is in CRM.
    mock.page_size = 2
    for phone in (CONTACT, OTHER):
        mock.messages[jid(phone)] = [
            message(phone, "later", "谢谢", stamp=1730000020),
            message(phone, "answer", "教师", stamp=1730000010),
            message(phone, "question", "您的职业是什么？", outgoing=True),
        ]
    with workspace(home, create=True) as call:
        auth = account(call)
        customer = group_customer(call, "客户中心原档", CONTACT)
        call("registry.save", row=dict(phone=OTHER, device="独立登记", slot="001"))
        for _ in range(2):
            ticket, state = probe(call, mock, auth)
            assert state["phase"] == "ready"
            call("device.start", ticket=ticket, scope="all", confirm=True, suggestFill=True, fillWhenLinked=True)
            assert poll(call, ticket)["phase"] == "done"
            snapshot = call("workspace.snapshot")
            assert snapshot["customerCount"] == snapshot["total"] == 1
            assert snapshot["waitingCount"] == 3
            fact, = call("assistant.facts")["rows"]
            assert (fact["customerId"], fact["field"], fact["suggestion"]) == (customer["id"], "job", "教师")
            assert fact["question"] == "您的职业是什么？" and not fact["job"]
        row, = call("assistant.fill", op="preview", ids=[fact["id"]])["rows"]
        assert not row["blocked"]
        call("assistant.fill", op="apply", rows=[dict(id=row["id"], token=row["token"])], confirm=True)
        assert call("customers.detail", id=customer["id"])["row"]["job"] == "教师"
        assert call("workspace.snapshot")["customerCount"] == 1
        # Disabling suggestions must still receive the conversation.
        mock.messages[jid(CONTACT)][:0] = [
            message(CONTACT, "city", "Delhi", stamp=1730000050),
            message(CONTACT, "ask-city", "Which city?", outgoing=True, stamp=1730000040),
        ]
        assert sync(call, mock, auth)["linked"] == 2
        assert not call("assistant.facts")["total"]
        assert call("assistant.analyze", account="A")["added"] == 1


def check_deferred_filing(home, mock):
    def receive(call, index, question, answer, suggest=True, fill=True, code="A", source=mock):
        at = 1730000000 + 60 * index
        rows = [message(OTHER, f"A{index}", answer, stamp=at+10),
                message(OTHER, f"Q{index}", question, outgoing=True, stamp=at)]
        rows[0]["to"] = rows[1]["from"] = jid(source.phone)
        source.messages[jid(OTHER)][:0] = rows
        ticket, ready = probe(call, source, grant(call, code))
        assert ready["phone"] == source.phone
        call("device.start", ticket=ticket, scope="single", peer=OTHER, confirm=True,
             suggestFill=suggest, fillWhenLinked=fill)
        result = poll(call, ticket)
        assert result["phase"] == "done" and result["pending"] == 2, result

    mock.messages[jid(OTHER)] = []
    with workspace(home, create=True) as call:
        account(call)
        # Later opted-in scans must not grant permission retroactively on replay.
        receive(call, 0, "Which city?", "Delhi", suggest=False)
        receive(call, 1, "How old are you?", "32", fill=False)
        receive(call, 2, "您的职业是什么？", "教师")
        receive(call, 3, "你投资多久了？", "3年")
        receive(call, 4, "Which city?", "Maybe Pune")
        assert not call("workspace.snapshot")["customerCount"]
        assert not call("assistant.facts")["total"]
        call("assistant.authorize", account="A", archive=False)

    # Delayed matching survives restart but waits for archive access and exclusion checks.
    with workspace(home) as call:
        customer = group_customer(call, "后来匹配", OTHER)
        assert call("workspace.snapshot")["waitingCount"] == 10
        call("maintenance.exclude", phone=OTHER[1:])
        call("assistant.authorize", account="A", archive=True)
        assert call("workspace.snapshot")["waitingCount"] == 10
        call("maintenance.exclude", phone=OTHER[1:], remove=True)
        detail = lambda: call("customers.detail", id=customer["id"])["row"]
        row = detail()
        assert (row["job"], row["years"], row["city"], row["age"]) == ("教师", "3 年", "", "")
        assert row["version"] == customer["version"] + 1
        assert call("workspace.snapshot")["customerCount"] == 1
        assert {(f["field"], f["suggestion"]) for f in call("assistant.facts")["rows"]} == {
            ("age", "32"), ("city", "Maybe Pune")}
        batch, = call("assistant.fill", op="history")["rows"]
        assert batch["count"] == 2 and batch["customers"] == 1
        call("assistant.fill", op="undo", batch=batch["batch"], confirm=True)
        assert not detail()["job"] and not detail()["years"]
        call("assistant.authorize", account="A", archive=True)
        assert call("assistant.fill", op="history")["total"] == 1
        assert call("assistant.facts")["total"] == 4

        # Compare all matching assistants before writing. A conflicting field stays in review.
        account(call, "B")
        call("customers.archive", id=customer["id"], version=detail()["version"], reason="暂时封存")
        with server() as second:
            second.phone = "+12025550122"
            second.messages[jid(OTHER)] = []
            receive(call, 4, "您的职业是什么？", "律师", code="B", source=second)
        call("customers.archive", id=customer["id"], version=detail()["version"], restore=True)
        assert not detail()["job"] and call("assistant.fill", op="history")["total"] == 1
        assert {r["account"] for r in call("assistant.facts")["rows"] if r["field"] == "job"} == {"A", "B"}


def check(home, mock):
    messages = CHATS + "/" + jid(CONTACT) + "/messages"
    with workspace(home, create=True) as call:
        a, b = account(call), account(call, "B")
        call("customers.save", name="合成客户", phone=CONTACT)
        call("registry.save", row=dict(phone=OTHER, device="独立登记", slot="001"))
        register = call("registry.list")
        assert call("device.info", **a)["phone"] == ""
        call("device.probe", **a, source="default", port=mock.port, secret="test", consent=False, expect_error="授权")
        assert not mock.requests

        ticket, a = check_code(home, call, mock, a)
        call("device.start", ticket=ticket, scope="all", confirm=True)
        result = poll(call, ticket)
        assert result["phase"] == "done"
        assert (result["linked"], result["pending"], result["duplicate"]) == (2, 1, 0), result
        assert result["invalid"] == 0 and result["skipped"] >= 2, result
        assert [n for path,n in mock.pages if path == CHATS] == [0,2,4], mock.pages
        assert [n for path,n in mock.pages if path == messages] == [0,2], mock.pages
        assert call("device.info", **a)["phone"] == SELF
        rows = call("assistant.pending", account="A", all=True)["rows"]
        assert {(r["phone"], r["body"], r["outgoing"], bool(r["threadId"])) for r in rows} == {
            (CONTACT, "合成来信", False, True), (CONTACT, "合成回复", True, True),
            (OTHER, "仅登记号码的来信", False, False)}
        assert all(r["archived"] == (r["phone"] == CONTACT) for r in rows)
        snapshot = call("workspace.snapshot")
        assert snapshot["customerCount"] == 1 and snapshot["unreadCount"] == 0
        assert call("registry.list") == register
        rejected(lambda: sync(call, mock, b), "身份|其他助理")
        assert not call("device.info", **b)["phone"]
        assert call("assistant.pending", account="B", all=True)["total"] == 0

    with workspace(home) as call, workspace(home) as peer:
        a = grant(call)
        assert call("device.info", **a)["phone"] == SELF
        before = len(mock.pages)
        ticket, _ = probe(call, mock, a)
        call("device.start", ticket=ticket, scope="all", confirm=False, expect_error="身份")
        assert len(mock.pages) == before
        # Other WAHA engines expose a bare token or a serialized peer with a different suffix.
        reply, incoming = mock.messages[jid(CONTACT)]
        reply["id"] = "M2"
        incoming["id"] = {"_serialized": incoming["id"].replace("@c.us", "@s.whatsapp.net")}
        replay = sync(call, mock, a)
        assert (replay["linked"], replay["pending"], replay["duplicate"]) == (0, 0, 3)
        assert call("assistant.pending", account="A", all=True)["rows"] == rows
        for path in (CHATS, messages):
            mock.repeat = path
            rejected(lambda: sync(call, mock, a), "重复")
        mock.repeat = None

        # No intercepted message may be committed before checking this page's identity and current grant.
        mock.messages[jid(CONTACT)].insert(0, message(CONTACT, "M4", "中断后重试", stamp=1730000003))
        for reason in ("停止", "身份", "授权"):
            mock.blocked.clear()
            mock.release.clear()
            mock.pause_on = messages
            ticket = sync(call, mock, a, mock.blocked)
            try:
                if reason == "停止":
                    call("device.stop", ticket=ticket)
                elif reason == "身份":
                    mock.phone = "+12025550122"
                else:
                    peer("assistant.authorize", account="A", archive=False)
                    peer("assistant.authorize", account="A", archive=True)
            finally:
                mock.release.set()
            rejected(lambda: poll(call, ticket), "已结束" if reason == "停止" else reason)
            if reason == "身份":
                rejected(lambda: probe(call, mock, a), "身份")
                mock.phone = SELF
            if reason == "授权":
                renewed = grant(call)
                assert renewed["revision"] > a["revision"]
                rejected(lambda: probe(call, mock, a), "授权")
                a = renewed
            assert call("assistant.pending", account="A", all=True)["rows"] == rows
            assert call("device.info", **a)["phone"] == SELF

        # A page of media and inconsistent senders is filtered but still advances by two raw rows.
        mock.messages[jid(CONTACT)][:0] = [
            dict(message(CONTACT, "M5", "媒体标题"), hasMedia=True, type="image"),
            dict(message(CONTACT, "M6", "错误对方"), **{"from": jid(OTHER)})]
        mock.pages.clear()
        done = sync(call, mock, a)
        assert (done["linked"], done["pending"], done["duplicate"], done["invalid"]) == (1,0,3,1), done
        assert [n for path,n in mock.pages if path == messages] == [0,2,4,5]
        assert call("registry.list") == register
        assert call("workspace.snapshot")["customerCount"] == 1
        assert call("maintenance.health")["integrity"]
        assert not mock.errors, mock.errors

    with workspace(home) as call:
        data = call("assistant.pending", account="A", all=True)
        assert data["total"] == 4 and data["rows"][0]["body"] == "中断后重试"
        a = grant(call)
        assert call("device.info", **a)["phone"] == SELF
        mock.chats.append({"id": jid(SELF)})
        # A private message never grants filing rights. Exclusion keeps both the saved message and the ledger intact.
        unmatched, = (row for row in data["rows"] if row["phone"] == OTHER)
        assert not unmatched["canRegister"]
        call("maintenance.exclude", phone=OTHER[1:], reason="全局排除")
        assert call("assistant.pending", account="A", all=True) == data
        assert call("registry.list") == register
        mock.pages.clear()
        assert sync(call, mock, a)["excluded"] == 1
        assert all(path in (CHATS, messages) for path, _ in mock.pages)

        # M2 was an outgoing message at this same second. A bare id must match its direction and text.
        mock.chats = mock.chats[:1]
        for outgoing, text, reason in [(True, "不同原文", "原文"), (False, "合成回复", "方向")]:
            mock.messages[jid(CONTACT)] = [
                message(CONTACT, "M7", "本页首条也须回滚"),
                dict(message(CONTACT, "M2", text, outgoing, 1730000001), id="M2")]
            rejected(lambda: sync(call, mock, a), reason)
            assert call("assistant.pending", account="A", all=True) == data

        # A corrected message with the very same page of raw ids must be importable on retry.
        pair = [message(CONTACT, "M8", "文" * 16000), message(CONTACT, "M9", "文" * 16001)]
        mock.messages[jid(CONTACT)] = pair
        result = sync(call, mock, a)
        assert (result["linked"], result["invalid"]) == (1, 1), result
        pair[1]["body"] = "修复后的原文"
        result = sync(call, mock, a)
        assert (result["linked"], result["duplicate"]) == (1, 1), result
        saved = call("assistant.pending", account="A", all=True)
        assert saved["total"] == 6 and max(len(row["body"]) for row in saved["rows"]) == 16000
        assert sum(row["body"] == pair[1]["body"] for row in saved["rows"]) == 1

        # Revoke A: release the login for B only after a fresh confirmation, preserving A's old records.
        call("maintenance.account", operation="revoke", code="A", role="assistant", confirm=True, revision=a["revision"])
        mock.chats = []
        b = grant(call, "B")
        assert sync(call, mock, b)["discovered"] == 0
        assert call("device.info", **b)["phone"] == SELF
        assert call("assistant.pending", account="A", all=True)["total"] == 6
        assert call("assistant.pending", account="B", all=True)["total"] == 0
        assert call("registry.list") == register


def single_chat(home, mock):
    with workspace(home, create=True) as call:
        auth = account(call)
        for target in ("", SELF, "bad", "1@g.us", CONTACT[1:]):
            ticket, _ = probe(call, mock, auth)
            rejected(lambda: call("device.start", ticket=ticket, scope="single", peer=target, confirm=True), "范围")
        ticket, _ = probe(call, mock, auth)
        rejected(lambda: call("device.start", ticket=ticket, confirm=True), "范围")
        for interval in (-1, 1, 60):
            ticket, _ = probe(call, mock, auth)
            call("device.start", ticket=ticket, scope="single", peer=CONTACT, interval=interval,
                 confirm=True, expect_error="频率")
        ticket, _ = probe(call, mock, auth)
        call("device.start", ticket=ticket, scope="all", peer=CONTACT, confirm=True, expect_error="范围")
        call("maintenance.exclude", phone=OTHER[1:], reason="排除测试号码")
        ticket, _ = probe(call, mock, auth)
        call("device.start", ticket=ticket, scope="single", peer=OTHER, confirm=True, expect_error="排除")
        assert not mock.pages and not call("device.info", **auth)["phone"]
        for replay in (False, True):
            ticket, _ = probe(call, mock, auth)
            call("device.start",ticket=ticket,scope="single",peer=CONTACT,confirm=True)
            result = poll(call, ticket)
            assert result["phase"] == "done" and result["completed"] == 1
            assert result["duplicate"] == (2 if replay else 0)
            assert result["pending"] == (0 if replay else 2)
        messages = CHATS + "/" + jid(CONTACT) + "/messages"
        assert mock.pages == [(messages, 0), (messages, 2)] * 2
        rows = call("assistant.pending", account="A", all=True)["rows"]
        assert len(rows) == 2 and all(r["phone"] == CONTACT for r in rows)
        # WAHA hashes overlong IDs for deduplication. Never use that hash as a reply target.
        customer = group_customer(call, "引用核验", CONTACT)
        thread = call("workspace.start", customerId=customer["id"], account="A")["threadId"]
        mock.messages[jid(CONTACT)] = [message(CONTACT, "K" * 161, "缺少原编号")]
        assert sync(call, mock, auth)["linked"] == 1
        for rows in (call("workspace.thread", threadId=thread)["messages"],
                     call("assistant.history", threadId=thread)["rows"]):
            assert len(rows) == 3 and all(m["canQuote"] == (m["text"] != "缺少原编号") for m in rows)


def check_lid(home, mock):
    # NOWEB can serialize a private key with the opaque or the phone JID.
    lid = "784334656789@lid"
    phone = CONTACT[1:] + ":3@s.whatsapp.net"

    def paired(key, outgoing=False, remote=lid, alt=phone):
        row = message(CONTACT, key, key, outgoing)
        row["id"] = f"{str(outgoing).lower()}_{lid}_{key}"
        row["to" if outgoing else "from"] = lid
        row["_data"] = dict(key=dict(id=key, fromMe=outgoing, remoteJid=remote, remoteJidAlt=alt))
        return row

    with workspace(home, create=True) as call:
        auth = account(call)
        mock.chats = [dict(id=jid(CONTACT), archived=True)]
        mock.messages = {jid(CONTACT): [
            paired("IN"), dict(paired("OUT", True, phone, lid), ack=2),
            paired("FOREIGN", alt=jid(OTHER)), paired("UNMAPPED", alt=None),
            paired("GROUP", remote="1234567@g.us"), paired("CONFLICT", remote="555@lid"),
            dict(paired("PARTICIPANT"), participant=jid(OTHER))]}
        result = sync(call, mock, auth)
        assert result["pending"] == result["archivedReceived"] == 2, result
        assert call("workspace.snapshot")["customerCount"] == 0
        customer = group_customer(call, "同一位客户", CONTACT)
        thread = call("workspace.start", customerId=customer["id"], account="A")["threadId"]
        rows = call("workspace.thread", threadId=thread)["messages"]
        assert {m["text"]: m["outgoing"] for m in rows} == {"IN": False, "OUT": True}
        call("maintenance.exclude", phone=OTHER[1:], reason="排除")
        mock.pages.clear()
        mock.chats = [dict(id=lid, phoneNumber=phone, archived=True),
                      dict(id="111@lid", phoneNumber=jid(OTHER)), dict(id="222@lid"),
                      dict(id="333@g.us", phoneNumber=jid(CONTACT))]
        mismatch = paired("WRONG", remote="777@lid")
        mismatch["id"], mismatch["from"] = "false_777@lid_WRONG", "777@lid"
        ordinary = message(CONTACT, "IN", "IN")
        ordinary["_data"] = dict(key=dict(id="IN", fromMe=False, remoteJid=phone, remoteJidAlt=""))
        mock.messages = {lid: [paired("NEW"), mismatch, ordinary, dict(message(CONTACT, "OUT", "OUT", True), ack=3)]}
        result = sync(call, mock, auth)
        assert (result["linked"], result["duplicate"], result["excluded"]) == (1, 2, 1), result
        assert {path for path, _ in mock.pages} == {CHATS, f"{CHATS}/{lid}/messages"}
        rows = call("workspace.thread", threadId=thread)["messages"]
        assert len(rows) == 3 and next(r for r in rows if r["outgoing"])["delivery"] == "已读"
        assert call("workspace.snapshot")["unreadCount"] == 0

        # Both routes can have distinct history, with some shared messages and device JIDs.
        routes = [dict(id=jid(CONTACT)), dict(id=lid, phoneNumber=phone)]
        for i, order in enumerate((routes, routes[::-1])):
            mock.chats = order + [dict(id=phone)]
            mock.messages = {jid(CONTACT): [message(CONTACT, f"P{i}", f"P{i}"), ordinary],
                             lid: [paired(f"L{i}"), paired("IN")]}
            result = sync(call, mock, auth)
            assert (result["completed"], result["linked"], result["duplicate"]) == (2, 2, 2), result
        assert call("assistant.history", threadId=thread)["total"] == 7


def check_waiting(home, mock):
    """A scheduled job holds both leases between rounds without silently reading more pages."""
    messages = CHATS + "/" + jid(CONTACT) + "/messages"
    with workspace(home, create=True) as owner, workspace(home) as peer, server() as second:
        a, b = account(owner), account(owner, "B")
        second.phone = "+12025550122"
        ticket, _ = probe(owner, mock, a)
        owner("device.start", ticket=ticket, scope="single", peer=CONTACT, interval=5, confirm=True)
        result = poll(owner, ticket)
        assert result["phase"] == "waiting" and 0 < result["waitSeconds"] <= 300, result
        assert (result["rounds"], result["added"], result["completed"], result["discovered"]) == (1, 2, 1, 1)
        assert result["lastComplete"] and mock.pages == [(messages, 0), (messages, 2)]
        before = list(mock.requests)
        # Each lease independently blocks a second window before any HTTP request.
        rejected(lambda: probe(peer, second, a), "独占")
        rejected(lambda: probe(peer, mock, b), "独占")
        assert not second.requests
        # Failure to claim the session must release the other assistant's lease.
        other_ticket, other = probe(peer, second, b)
        assert other["phone"] == second.phone
        peer("device.stop", ticket=ticket, expect_error="已结束")
        assert peer("device.poll", ticket=other_ticket)["phase"] == "ready"
        peer("device.stop", ticket=other_ticket)
        waiting = owner("device.poll", ticket=ticket)
        assert waiting["phase"] == "waiting" and waiting["rounds"] == 1
        assert waiting["lastComplete"] == result["lastComplete"] and mock.requests == before
        assert owner("device.stop", ticket=ticket)["phase"] == "stopped"
        owner("device.poll", ticket=ticket, expect_error="已结束")

        # A paused authorization must also terminate a waiting job, before the next scheduled read.
        ticket, _ = probe(peer, mock, a)
        peer("device.start", ticket=ticket, scope="all", interval=15, confirm=True)
        state = poll(peer, ticket)
        assert state["phase"] == "waiting" and 300 < state["waitSeconds"] <= 900, state
        assert (state["added"], state["duplicate"], state["completed"]) == (1, 2, 2), state
        before = list(mock.requests)
        owner("assistant.authorize", account="A", archive=False)
        peer("device.poll", ticket=ticket, expect_error="授权")
        peer("device.poll", ticket=ticket, expect_error="已结束")
        assert mock.requests == before
        owner("assistant.authorize", account="A", archive=True)
        a = grant(owner)
        ticket, _ = probe(owner, mock, a)
        owner("device.start", ticket=ticket, scope="single", peer=CONTACT, interval=30, confirm=True)
        state = poll(owner, ticket)
        assert state["phase"] == "waiting" and 900 < state["waitSeconds"] <= 1800
        assert (state["added"], state["duplicate"]) == (0, 2)
        peer("maintenance.exclude", phone=CONTACT[1:], reason="等待期间排除")
        before = list(mock.requests)
        owner("device.poll", ticket=ticket, expect_error="授权")
        assert mock.requests == before
        # Close the process while the lease is held.
        probe(owner, mock, a)
    with workspace(home) as reopened:
        ticket, state = probe(reopened, mock, grant(reopened))
        assert state["phase"] == "ready"
        reopened("device.stop", ticket=ticket)


def scale(home, mock):
    mock.page_size = 100
    mock.chats = [mock.chats[0]]
    mock.messages = {jid(CONTACT): [
        dict(message(CONTACT, str(i), "合成文字" + str(i), bool(i % 2), 1730000000 + i), ack=2)
        for i in reversed(range(10000))]}
    for replay in (False, True):
        with workspace(home, create=not replay) as call:
            auth = grant(call) if replay else account(call)
            start = monotonic()
            ticket, state = probe(call, mock, auth)
            assert state["phone"] == SELF
            call("device.start", ticket=ticket, scope="all", confirm=True)
            while True:
                sleep(0.07)
                result = call("device.poll", ticket=ticket)
                if result["phase"] == "done":
                    break
                assert result["phase"] == "syncing" and monotonic() - start < 180
            print("replay" if replay else "first", round(monotonic() - start, 2), "seconds")
            assert result["duplicate"] == (10000 if replay else 0)
            assert result["pending"] == (0 if replay else 10000)
            assert call("assistant.pending", account="A", all=True)["total"] == 10000
            filters = dict(account="A", phone=CONTACT, all=True, archivedOnly=True, text="合成文字3210")
            start = monotonic()
            match = call("assistant.pending", direction="in", **filters)
            print("filtered search", round((monotonic() - start) * 1000), "ms")
            assert match["total"] == 1 and match["rows"][0]["body"] == filters["text"]
            assert call("assistant.pending", direction="out", **filters)["total"] == 0
            preview, = call("assistant.coverage", account="A", kind="inbox")["rows"]
            assert preview["waiting"] == 10000 and preview["outgoingLast"] and preview["preview"] == "合成文字9999"
            assert preview["delivery"] == "已送达"
            if replay:
                start = monotonic()
                group_customer(call, "批量关联", CONTACT)
                print("linked history", round(monotonic() - start, 2), "seconds")
                snapshot = call("workspace.snapshot")
                assert snapshot["customerCount"] == snapshot["total"] == 1
                assert snapshot["waitingCount"] == snapshot["unreadCount"] == 0
                assert snapshot["contacts"][0]["preview"] == preview["preview"]
                assert snapshot["contacts"][0]["delivery"] == preview["delivery"]


if __name__ == "__main__":
    with TemporaryDirectory() as home, server() as mock:
        if "--scale" in sys.argv:
            scale(home, mock)
            sys.exit(0)
        check(home, mock)
    with TemporaryDirectory() as home, server() as mock:
        check_filing(home, mock)
    with TemporaryDirectory() as home, server() as mock:
        check_deferred_filing(home, mock)
    with TemporaryDirectory() as home, server() as mock:
        single_chat(home, mock)
    with TemporaryDirectory() as home, server() as mock:
        check_lid(home, mock)
    with TemporaryDirectory() as home, server() as mock:
        check_waiting(home, mock)
    print("Loopback WAHA: explicit image and identity checks, directions, grants, pagination, cancellation, restart, single contact, scheduled waiting, exclusive leases and independent registry passed")
