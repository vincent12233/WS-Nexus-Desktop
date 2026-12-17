"""Two loopback WAHA servers, one background receiver, one independent SQLCipher reader."""
from tempfile import TemporaryDirectory
from time import monotonic, sleep
from urllib.parse import parse_qs, unquote, urlsplit

from capture import workspace
from device import CHATS, CONTACT, Handler, account, grant, jid, message, probe, rejected, server, sync


MESSAGES = CHATS + "/" + jid(CONTACT) + "/messages"


class Interrupted(Handler):
    def do_GET(self):
        mock = self.server
        url = urlsplit(self.path)
        if mock.offline and unquote(url.path) == MESSAGES and parse_qs(url.query)["offset"] == ["100"]:
            mock.requests.append(self.path)
            mock.failures += 1
            self.send_response(503)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        super().do_GET()


def incoming(mock, n):
    # Both assistants see the same sender and external IDs, but different text.
    return dict(message(CONTACT, f"ID{n}", f"{mock.code}-{n}", stamp=1730000000+n), to=jid(mock.phone))


def start(call, mock):
    ticket, ready = probe(call, mock, grant(call, mock.code))
    assert ready["phase"] == "ready" and ready["phone"] == mock.phone
    scope = dict(scope="all", interval=5) if mock.code == "A" else dict(scope="single", peer=CONTACT)
    state = call("device.start", ticket=ticket, confirm=True, background=True, **scope)
    assert state["background"] and not state["send"]
    return ticket  # No device.poll on the running job.


def wait(read, accept, timeout=35):
    deadline = monotonic() + timeout
    while True:
        value = read()
        if accept(value):
            return value
        assert monotonic() < deadline, value
        sleep(.25)


def status(call, code, phase, rounds):
    def read():
        result = call("device.list")
        assert not result["errors"], result
        return next(r for r in result["rows"] if r["account"] == code)
    return wait(read, lambda r: r["phase"] == phase and r["rounds"] >= rounds)


def total(reader, code):
    return reader("assistant.pending", account=code, all=True)["total"]


def verify(reader, code, count):
    bodies = []
    for offset in range(0, count, 50):
        page = reader("assistant.pending", account=code, all=True, offset=offset)
        assert page["total"] == count, page["total"]
        assert all(r["phone"] == CONTACT and not r["threadId"] for r in page["rows"])
        bodies.extend(r["body"] for r in page["rows"])
    assert bodies == [f"{code}-{i}" for i in reversed(range(count))]


def hold(mock):
    mock.release.clear()
    mock.blocked.clear()
    mock.pause_on = MESSAGES
    mock.messages[jid(CONTACT)].insert(0, incoming(mock, 999))


def moving_directory():
    class Shift(Handler):
        def do_GET(self):
            url = urlsplit(self.path)
            if url.path == CHATS and parse_qs(url.query)["offset"] == ["2"] and mock.chats[0]["id"] == jid(CONTACT):
                mock.chats[:] = mock.chats[-count:] + mock.chats[:-count]
            super().do_GET()

    for count in (1, 2, 3):
        with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
            mock.RequestHandlerClass = Shift
            phones = [f"+1202555012{i}" for i in range(3, 7)]
            mock.chats = [dict(id=jid(p)) for p in phones]
            if count == 1:  # An ignored group is still the boundary between pages.
                mock.chats.insert(1, dict(id="12025550129@g.us"))
            mock.messages = {jid(p): [message(p, "M", p)] for p in phones}
            result = sync(call, mock, account(call))
            assert result["pending"] == result["completed"] == result["discovered"] == total(call, "A") == 4, result
            expected = [0, 2, 0, 2, 4, 5] if count == 1 else [0, 2, 0, 2, 4]
            assert [n for path, n in mock.pages if path == CHATS] == expected
            assert len([path for path, n in mock.pages if path != CHATS and n == 0]) == 4


def resume_background():
    # HTTP and the live event stream cannot report an outage while this app is closed.
    with TemporaryDirectory() as home, server() as mock:
        mock.code = "A"
        mock.chats = [dict(id=jid(CONTACT))]
        rows = [incoming(mock, n) for n in reversed(range(7))]
        mock.messages = {jid(CONTACT): rows}
        with workspace(home, create=True) as call:
            account(call)
            ticket = start(call, mock)
            assert status(call, "A", "waiting", 1)["pending"] == 7
            call("device.stop", ticket=ticket)
        rows.append(incoming(mock, -1))
        with workspace(home) as call:
            ticket = start(call, mock)
            resumed = status(call, "A", "waiting", 1)
            assert resumed["pending"] == 1 and total(call, "A") == 8, resumed
            mock.pages.clear()
            call("device.now", ticket=ticket)
            assert status(call, "A", "waiting", 2)["pending"] == 0
            assert [n for path, n in mock.pages if path == MESSAGES] == [0]
            call("device.stop", ticket=ticket)


def same_second():
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        auth = account(call)
        call("customers.save", name="同秒会话", phone=CONTACT)
        mock.chats = [dict(id=jid(CONTACT))]
        rows = [dict(message(CONTACT, "HEAD", "最新回复", True), ack=2),
                message(CONTACT, "RECENT", "较早来信"), message(CONTACT, "OLD", "前页之前的来信")]
        mock.messages = {jid(CONTACT): rows}
        assert sync(call, mock, auth)["linked"] == 3
        row, = call("workspace.snapshot")["contacts"]
        thread = row["threadId"]
        assert row["outgoing"] and row["preview"] == "最新回复" and row["delivery"] == "已送达", row
        rows[0]["ack"] = 3
        rows.insert(1, message(CONTACT, "LATE", "补收的同秒来信"))
        assert sync(call, mock, auth)["linked"] == 1
        updated, = call("workspace.snapshot")["contacts"]
        assert updated["lastId"] == row["lastId"] and updated["delivery"] == "已读", updated
        history = call("workspace.thread", threadId=thread)
        assert history["lastId"] == row["lastId"] and len(history["messages"]) == 4
        messages = history["messages"]
        assert messages[-1]["id"] == row["lastId"] and messages[-1]["delivery"] == "已读"
        assert call("workspace.thread", threadId=thread, before=row["lastId"])["messages"] == messages[:-1]
        assert call("workspace.thread", threadId=thread, after=messages[-2]["id"])["messages"] == messages[-1:]
        assert call("workspace.thread", threadId=thread, anchor=messages[-2]["id"])["messages"] == messages
        call("workspace.read", threadId=thread, lastId=row["lastId"])
        rows.insert(0, message(CONTACT, "NEW", "新的同秒来信"))
        assert sync(call, mock, auth)["linked"] == 1
        assert call("workspace.snapshot")["contacts"][0]["preview"] == "新的同秒来信"
        call("workspace.record", threadId=thread, text="更新的本机记录", outgoing=True)
        rows.append(message(CONTACT, "LAST", "另一条同秒旧来信"))
        assert sync(call, mock, auth)["linked"] == 1
        assert call("workspace.snapshot")["contacts"][0]["preview"] == "更新的本机记录"
        rows[:] = [message(CONTACT, "CONFLICT", "冲突", True), message(CONTACT, "CONFLICT", "冲突")]
        rejected(lambda: sync(call, mock, auth), "编号")


def moving_pages():
    # The service caps each page at two rows. New arrivals can move part or all of page one to page two.
    class Shift(Handler):
        def do_GET(self):
            url = urlsplit(self.path)
            if unquote(url.path) == MESSAGES and parse_qs(url.query)["offset"] == ["2"] and additions:
                rows[:0] = additions
                additions.clear()
                if count == 1:
                    self.send_response(503)
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
            super().do_GET()

    for count in (1, 2, 3, 5):
        with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
            mock.RequestHandlerClass = Shift
            rows = [message(CONTACT, str(i), str(i), stamp=1730000000+i) for i in (3, 2, 1)]
            additions = [message(CONTACT, str(i), str(i), stamp=1730000004) for i in range(4, 4+count)]
            mock.messages = {jid(CONTACT): rows}
            ticket, _ = probe(call, mock, account(call))
            call("device.start", ticket=ticket, scope="single", peer=CONTACT, background=True, interval=5, confirm=True)
            result = status(call, "A", "waiting", 1)
            assert result["pending"] == 3+count and total(call, "A") == 3+count, result
            assert [n for path, n in mock.pages if path == MESSAGES].count(0) == 2

            if count == 2:
                # A delayed row has the last committed second, but is on the next page.
                rows.insert(2, message(CONTACT, "late", "迟到的同秒消息", stamp=1730000004))
                mock.pages.clear()
                call("device.now", ticket=ticket)
                result = status(call, "A", "waiting", 2)
                assert result["pending"] == 1 and total(call, "A") == 6, result
                assert [n for path, n in mock.pages if path == MESSAGES] == [0, 2]

                # A slower device can fill an older page while the session is offline.
                mock.status = "STARTING"
                call("device.now", ticket=ticket)
                status(call, "A", "reconnecting", 2)
                rows.append(message(CONTACT, "OLD", "断线补收", stamp=1730000000))
                mock.status = "WORKING"
                assert status(call, "A", "waiting", 3)["pending"] == 1 and total(call, "A") == 7
            call("device.stop", ticket=ticket)


def unordered_pages():
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        rows = [message(CONTACT, str(i), str(i), stamp=1730000000+i) for i in (4, 2, 3, 1)]
        mock.messages = {jid(CONTACT): rows}
        ticket, _ = probe(call, mock, account(call))
        call("device.start", ticket=ticket, scope="single", peer=CONTACT, background=True, confirm=True)
        assert status(call, "A", "waiting", 1)["pending"] == 4
        # The first page looks ordered, but the next page contains a delayed row from the same second.
        rows.insert(2, message(CONTACT, "LATE", "乱序补收", stamp=1730000004))
        call("device.now", ticket=ticket)
        assert status(call, "A", "waiting", 2)["pending"] == 1 and total(call, "A") == 5
        rows.sort(key=lambda row: row["timestamp"], reverse=True)
        for n in (3, 4):
            mock.pages.clear()
            call("device.now", ticket=ticket)
            assert status(call, "A", "waiting", n)["pending"] == 0
        assert [offset for path, offset in mock.pages if path == MESSAGES] == [0, 2]
        call("device.stop", ticket=ticket)


def shrinking_pages():
    # A deletion while the endpoint is offline shifts an unseen record before the old offset.
    class Shrink(Handler):
        def do_GET(self):
            url = urlsplit(self.path)
            if unquote(url.path) == path and parse_qs(url.query)["offset"] == ["2"] and len(records) == 5:
                records.pop(1)
                self.send_response(503)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            super().do_GET()

    for path in (MESSAGES, CHATS):
        with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
            mock.RequestHandlerClass = Shrink
            phones = [CONTACT] * 5 if path == MESSAGES else [f"+1202555012{i}" for i in range(3, 8)]
            mock.messages = {}
            for n, p in enumerate(phones):
                mock.messages.setdefault(jid(p), []).append(message(p, f"K{n}", f"历史{n}", stamp=1730000010-n))
            mock.chats = [dict(id=p) for p in mock.messages]
            records = mock.chats if path == CHATS else mock.messages[jid(CONTACT)]
            ticket, _ = probe(call, mock, account(call))
            call("device.start", ticket=ticket, scope="all", background=True, interval=5, confirm=True)
            first = status(call, "A", "waiting", 1)
            assert first["pending"] == total(call, "A") == 5, first
            call("device.now", ticket=ticket)
            second = status(call, "A", "waiting", 2)
            assert second["pending"] == 0 and total(call, "A") == 5
            assert call("workspace.snapshot")["customerCount"] == 0
            call("device.stop", ticket=ticket)


def check(home, a, b):
    a.RequestHandlerClass = Interrupted
    a.offline, a.failures = False, 0
    b.phone = "+12025550122"
    with workspace(home, create=True) as call, workspace(home) as reader:
        call("registry.save", row=dict(phone=CONTACT, device="独立登记", slot="005"))
        registry = call("registry.list")
        for mock, code, size in ((a, "A", 130), (b, "B", 1)):
            account(call, code)
            mock.code, mock.page_size = code, 100
            mock.chats = [{"id": jid(CONTACT)}]
            mock.messages = {jid(CONTACT): [incoming(mock, n) for n in reversed(range(size))]}

        first, second = start(call, a), start(call, b)
        # Do not send the owning process any command until both accounts have committed.
        wait(lambda: (total(reader, "A"), total(reader, "B")), lambda counts: counts == (130, 1))
        assert status(call, "A", "waiting", 1)["added"] == 130
        assert status(call, "B", "waiting", 1)["added"] == 1
        assert [n for path, n in a.pages if path == MESSAGES] == [0, 100, 130]

        # Interrupt A after a full new page. B must still make progress while A is offline.
        a.pages.clear()
        a.messages[jid(CONTACT)][:0] = [incoming(a, n) for n in reversed(range(130, 251))]
        a.offline = True
        call("device.now", ticket=first)
        retry = status(call, "A", "reconnecting", 1)
        assert retry["retries"] >= 1 and a.failures >= 1 and total(reader, "A") == 230
        b.messages[jid(CONTACT)].insert(0, incoming(b, 1))
        call("device.now", ticket=second)
        wait(lambda: total(reader, "B"), lambda n: n == 2)
        assert total(reader, "A") == 230
        a.offline = False
        wait(lambda: total(reader, "A"), lambda n: n == 251)
        done = status(call, "A", "waiting", 2)
        assert (done["added"], done["pending"], done["retries"]) == (251, 121, 0), done
        # Continue past the old cursor once after reconnecting, then resume incremental reads.
        assert [n for path, n in a.pages if path == MESSAGES] == [0, 0, 100, 200, 251], a.pages

        # A replay stops on the new head. B receives another record on its own timer.
        a.pages.clear()
        call("device.now", ticket=first)
        replay = status(call, "A", "waiting", 3)
        assert replay["pending"] == 0 and replay["added"] == 251
        assert [n for path, n in a.pages if path == MESSAGES] == [0]
        verify(reader, "A", 251)
        b.messages[jid(CONTACT)].insert(0, incoming(b, 2))
        wait(lambda: total(reader, "B"), lambda n: n == 3)
        status(call, "B", "waiting", 3)
        verify(reader, "B", 3)

        # A second window pauses or revokes access with a response still in transit.
        for pause in (True, False):
            hold(a)
            call("device.now", ticket=first)
            try:
                assert a.blocked.wait(10), a.requests[-5:]
                auth = grant(reader)
                if pause:
                    reader("automation.feed", account="A", generation=auth["generation"], paused=True)
                else:
                    reader("assistant.authorize", account="A", archive=False)
                devices = wait(lambda: call("device.list"), lambda d: bool(d["errors"]), timeout=10)
                assert [r["account"] for r in devices["rows"]] == ["B"]
                error, = devices["errors"]
                assert error["account"] == "A" and "授权" in error["error"]
            finally:
                a.release.set()
            call("device.now", ticket=first, expect_error="已结束")
            rejected(lambda: probe(call, a, grant(reader)), "授权")
            if pause:
                version = reader("device.info", **auth)["feed"]
                reader("automation.feed", account="A", generation=auth["generation"], paused=False, version=version)
            else:
                reader("assistant.authorize", account="A", archive=True)
            a.messages[jid(CONTACT)].pop(0)
            first = start(call, a)
            assert status(call, "A", "waiting", 1)["added"] == 0
            assert total(reader, "A") == 251

        # Disconnect and lock while both servers hold new messages. Their leases become reusable immediately.
        try:
            for mock, ticket in ((a, first), (b, second)):
                hold(mock)
                call("device.now", ticket=ticket)
            assert a.blocked.wait(10) and b.blocked.wait(10)
            assert call("session.lock", disconnect=True) == dict(exists=True, background=False)
            call("device.list", expect_error="已锁定")
        finally:
            a.release.set()
            b.release.set()
        for mock, count in ((a, 251), (b, 3)):
            ticket, ready = probe(reader, mock, grant(reader, mock.code))
            assert ready["phone"] == mock.phone
            reader("device.stop", ticket=ticket)
            verify(reader, mock.code, count)
        assert reader("registry.list") == registry and reader("workspace.snapshot")["customerCount"] == 0
        assert reader("maintenance.health")["integrity"]


if __name__ == "__main__":
    moving_directory()
    resume_background()
    same_second()
    moving_pages()
    unordered_pages()
    shrinking_pages()
    with TemporaryDirectory() as tmp, server() as first, server() as second:
        check(tmp, first, second)
    print("Background WAHA passed: dual account, scheduled sync, 503 resume, page boundaries, pause/revoke/lock")
