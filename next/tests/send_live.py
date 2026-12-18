"""One explicitly confirmed reply, real encrypted desktop pipe and a synthetic loopback peer."""
from base64 import b64encode
import json
from tempfile import TemporaryDirectory
from time import monotonic, sleep, time

from capture import workspace, group_chat
from device import CONTACT, OTHER, SELF, SESSION, Handler, account, grant, jid, message, probe, server


class Replies(Handler):
    protocol_version = "HTTP/1.1"
    disable_nagle_algorithm = True

    def do_POST(self):
        mock = self.server
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        mock.posts.append((self.path, body))
        if (self.headers.get("Host") != f"127.0.0.1:{mock.port}" or self.headers.get("X-Api-Key") != "test"
                or self.path not in ("/api/sendText", "/api/sendFile", "/api/sendVoice", "/api/sendVideo") or body["session"] != "default"
                or body["chatId"] != jid(CONTACT)):
            return self.send_error(400)
        if mock.delay:
            mock.blocked.set()
            if not mock.release.wait(timeout=10):
                return self.send_error(500)
        text = body.get("text", body.get("caption", "")) or "[附件]"
        mock.reply = dict(message(CONTACT, "R" + str(len(mock.posts)), text, True, int(time())), ack=1)
        data = json.dumps(mock.reply).encode()
        self.send_response(mock.code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def online(call, mock, send=True):
    ticket, ready = probe(call, mock, grant(call))
    assert ready["phase"] == "ready" and ready["phone"] == SELF
    call("device.start", ticket=ticket, scope="single", peer=CONTACT, confirm=True,
         background=True, send=send, media=True)
    wait_for_round(call, 1)
    return ticket


def wait_for_round(call, n):
    deadline = monotonic() + 15
    while monotonic() < deadline:
        devices = call("device.list")
        assert not devices["errors"], devices
        row = devices["rows"][0]
        if row["rounds"] >= n and row["phase"] == "waiting":
            return
        sleep(.08)
    raise AssertionError(row)


def wait_for_result(call, response, phase, *alternatives):
    deadline = monotonic() + 15
    while monotonic() < deadline:
        result = call("send.poll", account="A", ticket=response["ticket"])
        if result["phase"] != "sending":
            assert result["phase"] in (phase, *alternatives), result
            return result
        sleep(.08)
    raise AssertionError(result)


def test(home, mock):
    with workspace(home, create=True) as call:
        account(call)
        call("assistant.authorize", account="A", archive=True, media=True, block=True)
        saved = group_chat(call, name="回环测试", account="A", phone=CONTACT)
        identity = dict(account="A", threadId=saved["threadId"], customerId=saved["id"])
        version = 1

        def history():
            return call("workspace.thread", **identity)

        def proof():
            data = history()
            return dict(**identity, version=version, phone=CONTACT, generation=data["generation"],
                        lastId=data["messages"][-1]["id"] if data["messages"] else 0,
                        expectedDraft=data["draft"], expectedFile=(data["draftFile"] or {}).get("token", ""))

        def draft(text):
            assert not call("workspace.draft", **proof(), text=text).get("draftConflict")
            return proof()

        def start():
            p = proof()
            preview = call("send.prepare", **p)
            assert preview["name"] == "回环测试" and preview["phone"] == CONTACT
            assert preview["text"] == p["expectedDraft"].strip() and "bytes" not in preview
            return call("send.start", **p, confirm=True, operation=preview["operation"])

        assert not call("send.available", account="A", peer=CONTACT)["available"]
        ticket = online(call, mock, send=False)
        call("send.prepare", **draft("ready"), expect_error="只允许接收")
        row, = call("device.list")["rows"]
        access = dict(ticket=ticket, approval=row["approval"], account="A", phone=SELF, peer=CONTACT)
        call("device.enableSend", **access, expect_error="确认")
        call("device.enableSend", **dict(access, approval=-1), confirm=True, expect_error="重新核对")
        call("device.enableSend", **dict(access, peer=OTHER), confirm=True, expect_error="范围")
        assert not call("send.available", account="A", peer=CONTACT)["available"]
        assert call("device.enableSend", **access, confirm=True)["ticket"] == ticket
        assert call("send.available", account="A", peer=CONTACT)["phone"] == SELF
        assert not call("send.available", account="A", peer=OTHER)["available"]
        call("send.prepare", **draft("中文"), expect_error="拦截中文")
        before = draft("ready")
        op = call("send.prepare", **before)["operation"]
        call("send.start", **before, operation=op, expect_error="确认")
        after = draft("changed")
        call("send.start", **after, operation=op, confirm=True, expect_error="变化")
        call("workspace.record", **after, text="local", outgoing=True)
        assert not mock.posts and not history()["messages"][-1]["delivery"]

        # A second window edits the shared draft while the HTTP response is pending.
        mock.delay = True
        sent = draft("  Hello  ")
        request = start()
        assert mock.blocked.wait(5)
        call("send.start", **sent, confirm=True, operation=request["ticket"], expect_error="等待确认")
        call("send.poll", account="B", ticket=request["ticket"], expect_error="失效")
        draft("newer")
        mock.delay = False
        mock.release.set()
        wait_for_result(call, request, "sent")
        call("send.start", **sent, confirm=True, operation=request["ticket"], expect_error="确认")
        assert len(mock.posts) == 1 and mock.posts[0][1]["text"] == "Hello"
        assert history()["draft"] == "newer"
        first = history()["messages"][-1]
        assert first["text"] == "Hello" and first["delivery"] == "服务器已接收", first
        for n, ack in enumerate((3, 1), start=2):
            mock.messages[jid(CONTACT)] = [dict(mock.reply, ack=ack)]
            call("device.now", ticket=ticket)
            wait_for_round(call, n)
            assert len(history()["messages"]) == 2
            assert call("workspace.receipts", **identity)["receipts"][str(first["id"])] == "已读"

        # Both operations can happen in one minute. A minute-only local stamp would
        # sort before the second-precision online reply and permanently disable review.
        call("workspace.record", **proof(), text="local again", outgoing=True)
        assert history()["messages"][-1]["text"] == "local again" and len(mock.posts) == 1
        draft("newer")
        data = b64encode(b"fixture").decode()
        call("workspace.attachDraft", **proof(), filename="测试.txt", data=data)
        call("send.prepare", **proof(), expect_error="拦截中文")
        call("assistant.file", **identity, draft=True, remove=True, expectedFile=proof()["expectedFile"])
        call("workspace.attachDraft", **proof(), filename="test.txt", data=data)
        wait_for_result(call, start(), "sent")
        path, body = mock.posts[-1]
        assert path == "/api/sendFile" and body["file"]["data"] == data and body["caption"] == "newer"
        assert not history()["draft"] and not history()["draftFile"]
        f = history()["messages"][-1]
        assert call("assistant.file", **identity, id=f["id"])["data"] == data

        mock.code = 400
        draft("try once")
        wait_for_result(call, start(), "failed")
        assert history()["draft"] == "try once" and "未发出" in history()["deliveryWarning"]
        mock.code = 503
        wait_for_result(call, start(), "unknown")
        blocked = proof()
        call("send.prepare", **blocked, expect_error="阻止重复发送")
        assert len(history()["messages"]) == 4 and "禁止重发" in history()["deliveryWarning"]
        call("device.stop", ticket=ticket)

    with workspace(home) as call:
        ticket = online(call, mock)
        call("send.prepare", **blocked, expect_error="阻止重复发送")
        review = call("send.prepare", **blocked, allowReview=True)
        assert review["unconfirmedAt"]
        call("send.start", **blocked, operation=review["operation"], confirm=True, expect_error="阻止重复发送")
        op = call("send.prepare", **blocked, allowReview=True)["operation"]
        call("send.resolve", **blocked, operation=op, confirm=True, verified="failed")
        assert call("workspace.thread", **identity)["draft"] == "try once" and len(mock.posts) == 4
        wait_for_result(call, start(), "unknown")
        op = call("send.prepare", **blocked, allowReview=True)["operation"]
        call("send.resolve", **blocked, operation=op, confirm=True, verified="sent")
        assert len(mock.posts) == 5
        result = call("workspace.thread", **identity)
        assert not result["draft"] and not result["deliveryWarning"] and len(result["messages"]) == 4
        call("device.stop", ticket=ticket)

        # An all-chat connection keeps its account grant when just one peer is excluded.
        # Hold the last identity GET until another desktop has changed the permission.
        mock.code = 201
        ticket, _ = probe(call, mock, grant(call))
        call("device.start", ticket=ticket, scope="all", confirm=True, background=True, send=True, media=True)
        wait_for_round(call, 1)
        clip = b64encode(b"\0\0\0\x18ftypisom").decode()
        call("workspace.attachDraft", **proof(), filename="clip.MP4", data=clip)
        call("send.prepare", **draft("x" * 1025), expect_error="1024")
        draft("video caption")
        wait_for_result(call, start(), "sent")
        path, body = mock.posts[-1]
        assert path == "/api/sendVideo" and body["caption"] == "video caption"
        assert body["file"]["data"] == clip and body["file"]["mimetype"] == "video/mp4"
        draft("keep this draft")
        count = len(mock.posts)
        # A quote is bound to this thread and must still exist when the operator confirms.
        other = group_chat(call, "另一会话", OTHER)
        call("assistant.import", account="A", phone=OTHER, privateConfirmed=True, rows=[
            dict(external="wa:false_"+jid(OTHER)+"_OTHER", body="wrong peer", direction="来信", stamp="2025-05-04 10:20:30")])
        foreign = call("workspace.thread", threadId=other["threadId"])["lastId"]
        call("send.prepare", **proof(), quoteId=foreign, expect_error="已变化")
        quoted = dict(proof(), quoteId=first["id"])
        review = call("send.prepare", **quoted)
        assert review["quote"] == dict(text="Hello", outgoing=True)
        call("assistant.message", **identity, ids=[first["id"]], op="delete")
        call("send.start", **quoted, confirm=True, operation=review["operation"], expect_error="已变化")
        assert len(mock.posts) == count and history()["draft"] == "keep this draft"
        with workspace(home) as peer:
            def during_check(action, *alternatives, **args):
                mock.blocked.clear()
                mock.release.clear()
                mock.pause_on = SESSION
                request = start()
                try:
                    assert mock.blocked.wait(10)
                    peer(action, **args)
                finally:
                    mock.release.set()
                receipt = wait_for_result(call, request, "failed", *alternatives)
                assert len(mock.posts) == count
                return receipt["error"]

            for number in (CONTACT, CONTACT[1:]):
                if number == CONTACT[1:]:
                    call("workspace.attachDraft", **proof(), filename="proof.txt", data=data)
                original = proof()
                assert "排除" in during_check("maintenance.exclude", phone=number)
                peer("maintenance.exclude", phone=number, remove=True)
                assert proof() == original

            customer = saved["id"]
            assert "收件号码" in during_check("customers.save", id=customer, version=1, phone="+12025550145")
            peer("customers.save", id=customer, version=2, phone=CONTACT)
            version = 3
            assert "收件号码" in during_check("customers.archive", id=customer, version=version, reason="合成封存")
            peer("customers.archive", id=customer, version=4, restore=True)
            version = 5
            # A receiver stopped by the timer before the GET returns stays unconfirmed.
            during_check("assistant.authorize", "unknown", account="A", archive=True, media=False)
            assert proof() == dict(original, version=version)


def concurrent_reply(call, mock):
    account(call)
    call("assistant.authorize", account="A", archive=True, media=True)
    saved = group_chat(call, "并行收发", CONTACT)
    target = dict(account="A", threadId=saved["threadId"], customerId=saved["id"])
    ticket = online(call, mock)
    call("workspace.draft", **target, text="hello")
    proof = dict(**target, lastId=0, version=saved["version"], generation=call("workspace.thread", **target)["generation"],
                 phone=CONTACT, expectedDraft="hello", expectedFile="")
    op = call("send.prepare", **proof)["operation"]
    request = call("send.start", **proof, confirm=True, operation=op)
    try:
        assert mock.blocked.wait(5)
        # The receive endpoint can report a sent message before the POST returns.
        now = int(time())
        mock.messages[jid(CONTACT)] = [message(CONTACT, "live", "concurrent", False, now+1),
                                       dict(message(CONTACT, "R1", "hello", True, now), ack=3)]
        call("device.now", ticket=ticket)
        wait_for_round(call, 2)
        assert call("send.poll", ticket=request["ticket"], account="A")["phase"] == "sending"
        data = call("workspace.thread", **target)
        assert [m["text"] for m in data["messages"]] == ["hello", "concurrent"]
        assert data["draft"] == "hello"
    finally:
        mock.release.set()
    wait_for_result(call, request, "sent")
    data = call("workspace.thread", **target)
    assert len(mock.posts) == 1 and not data["draft"]
    assert [m["text"] for m in data["messages"]] == ["hello", "concurrent"]
    assert data["messages"][0]["delivery"] == "已读" and data["lastId"] == data["messages"][1]["id"]
    call("device.stop", ticket=ticket)


def legacy_quotes(call, mock):
    account(call)
    call("assistant.authorize", account="A", archive=True, media=True)
    saved = group_chat(call, "回执匹配", CONTACT)
    target = dict(account="A", threadId=saved["threadId"], customerId=saved["id"])
    prefix = "true_" + jid(CONTACT) + "_"

    def imported(**keys):
        call("assistant.import", account="A", phone=CONTACT, privateConfirmed=True, rows=[
            dict(stamp="2024-01-01 09:00", direction="回复", body=text, external=key)
            for text, key in keys.items()])

    def thread():
        return call("workspace.thread", **target)

    def proof():
        data = thread()
        return dict(**target, version=saved["version"], generation=data["generation"], phone=CONTACT,
                    lastId=data["lastId"], expectedDraft=data["draft"], expectedFile="")

    imported(bare="BARE", short=prefix+"OLD", long=f"true_{CONTACT[1:]}@s.whatsapp.net_LONG",
             offline="LOCAL", waiting="WAIT", failed="FAIL")
    receipts = [("BARE", "bare", 3), ("OLD", "short", 1), ("LONG", "long", 2),
                ("WAIT", "waiting", 0), ("FAIL", "failed", -1)]
    mock.messages[jid(CONTACT)] = [dict(message(CONTACT, key, text, True, 1730000000+i), ack=ack)
                                   for i, (key, text, ack) in enumerate(receipts)]
    ticket = online(call, mock)
    for rows in (thread()["messages"], call("assistant.history", **target)["rows"]):
        assert {m["text"] for m in rows if m["canQuote"]} == {"bare", "short", "long"}
    ids = {m["text"]: m["id"] for m in thread()["messages"]}
    call("workspace.draft", **proof(), text="reply")
    for text in ("offline", "waiting", "failed"):
        call("send.prepare", **proof(), quoteId=ids[text], expect_error="已变化")
    quoted = dict(proof(), quoteId=ids["long"])
    op = call("send.prepare", **quoted)["operation"]
    wait_for_result(call, call("send.start", **quoted, confirm=True, operation=op), "sent")
    assert mock.posts[-1][1]["reply_to"] == prefix+"LONG"

    # A new alias can make a previously confirmed bare ID ambiguous without changing lastId.
    call("workspace.draft", **proof(), text="do not send")
    quoted = dict(proof(), quoteId=ids["bare"])
    op = call("send.prepare", **quoted)["operation"]
    imported(conflict=prefix+"BARE")
    assert proof()["lastId"] == quoted["lastId"]
    assert not next(m for m in thread()["messages"] if m["id"] == ids["bare"])["canQuote"]
    call("send.start", **quoted, confirm=True, operation=op, expect_error="已变化")
    assert len(mock.posts) == 1
    call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with TemporaryDirectory() as tmp, server() as mock, workspace(tmp, create=True) as call:
        mock.RequestHandlerClass = Replies
        mock.posts, mock.code, mock.delay = [], 200, True
        mock.messages[jid(CONTACT)] = []
        concurrent_reply(call, mock)
    print("PASS incoming message and earlier echo before HTTP acknowledgement")
    with TemporaryDirectory() as tmp, server() as mock, workspace(tmp, create=True) as call:
        mock.RequestHandlerClass = Replies
        mock.posts, mock.code, mock.delay = [], 200, False
        legacy_quotes(call, mock)
    print("PASS private replies to ACK-linked legacy IDs and refusal after alias conflict")
    with TemporaryDirectory() as tmp, server() as mock:
        mock.RequestHandlerClass = Replies
        mock.posts, mock.code, mock.delay = [], 200, False
        mock.messages[jid(CONTACT)] = []
        test(tmp, mock)
    print("PASS single-reply preview, encrypted outbox, media, ACK replay, restart and pre-send revocation")
