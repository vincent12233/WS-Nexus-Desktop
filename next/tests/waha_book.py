"""WAHA address book with a loopback-only service and disposable workspace."""
import json
from tempfile import TemporaryDirectory
from urllib.parse import parse_qs, urlsplit

from capture import workspace
from device import CONTACT, OTHER, SELF, Handler, account, grant, jid, probe, rejected, server
from online_sync import status, wait


class Contacts(Handler):
    def do_GET(self):
        mock = self.server
        url = urlsplit(self.path)
        if url.path != "/api/contacts/all":
            return super().do_GET()
        query = parse_qs(url.query)
        assert self.headers["X-Api-Key"] == "test"
        offset, limit = int(query.pop("offset")[0]), int(query.pop("limit")[0])
        assert query == dict(session=["default"], sortBy=["id"], sortOrder=["asc"])
        assert 0 <= offset <= 10000 and 0 < limit <= 500
        mock.offsets.append(offset)
        if mock.repeat:
            offset = 0
        if mock.pause_on:
            mock.blocked.set()
            assert mock.release.wait(15)
        body = json.dumps(mock.book[offset:offset + min(limit, mock.page_size)]).encode()
        try:
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass  # The operator cancelled or stopped the connection.


def check(call, mock):
    mock.RequestHandlerClass = Contacts
    mock.offsets, mock.chats = [], []
    mock.messages = {jid(CONTACT): []}
    account(call)
    call("registry.save", row=dict(phone=CONTACT, device="独立登记", slot="005"))
    registry = call("registry.list")
    call("maintenance.exclude", phone=OTHER[1:], reason="排除测试号码")

    def connect(**scope):
        ticket, _ = probe(call, mock, grant(call))
        call("device.start", ticket=ticket, confirm=True, background=True, interval=5, **scope)
        row = status(call, "A", "waiting", 1)
        return dict(ticket=ticket, account="A", approval=row["approval"])

    single = connect(scope="single", peer=CONTACT)
    rejected(lambda: call("device.book", confirm=True, **single), "范围|全部|授权|核对")
    call("device.stop", ticket=single["ticket"])
    live = connect(scope="all")
    rejected(lambda: call("device.book", **live), "确认|核对|授权")
    rejected(lambda: call("device.book", confirm=True, **dict(live, approval=live["approval"]+1)), "确认|核对|授权")
    assert not mock.offsets

    def begin():
        operation = call("device.book", confirm=True, **live)["operation"]
        return dict(account="A", ticket=live["ticket"], operation=operation)

    def read(target=None):
        target = target or begin()
        rows = []
        while True:
            page = wait(lambda: call("device.bookPoll", **target), lambda r: r["phase"] != "waiting")
            assert len(page["rows"]) <= 500
            rows.extend(page["rows"])
            assert len(rows) <= 10000
            if page["phase"] == "done":
                assert page["transport"] == "waha"
                return rows, page["truncated"]
            assert page["phase"] == "reading" and page["rows"]

    alias = CONTACT[1:] + "@s.whatsapp.net"
    mock.book = [
        {"id": jid(SELF)}, {"id": "123456789@g.us", "phoneNumber": jid(CONTACT)},
        {"id": {"user": CONTACT[1:], "server": "c.us"}, "name": "设备名称", "pushname": "昵称"},
        {"id": jid(OTHER)}, {"id": "123456789@lid"}, {"id": "status@broadcast"},
        {"id": alias}, {"id": jid(CONTACT)}, {"id": "234567890@lid", "phoneNumber": "12025550130@s.whatsapp.net"},
        {"id": "12025550131@c.us", "number": OTHER[1:]}, {"id": "12025550132@c.us", "isGroup": True},
        {"id": "12025550133@c.us", "isMe": True}, {"id": "12025550134@c.us", "isBlocked": True},
    ]
    rows, truncated = read()
    assert mock.offsets == [0, 2, 4, 6, 8, 10, 12, 13]
    assert not truncated and len(rows) == 3
    by_id = {r["uid"]: r for r in rows}
    assert by_id[jid(CONTACT)] == dict(phone=CONTACT, name="设备名称", pushname="昵称", uid=jid(CONTACT))
    assert by_id[alias]["phone"] == CONTACT and by_id["234567890@lid"]["phone"] == "+12025550130"

    # A repeated WAHA page is an error, never an endless loop or a partial success.
    mock.repeat = True
    rejected(read, "分页|重复")
    mock.repeat = False
    mock.pause_on = True
    held = begin()
    assert mock.blocked.wait(10)
    try:
        call("device.now", ticket=live["ticket"])
        assert status(call, "A", "waiting", 2)["rounds"] == 2
        call("device.bookCancel", **held)
    finally:
        mock.pause_on = None
        mock.release.set()
    rejected(lambda: read(held), "取消|结束|失效|核对")

    mock.page_size = 500
    mock.book = [{"id": jid(f"+1202556{i:04}")} for i in range(10001)]
    rows, truncated = read()
    assert len(rows) == 10000 and truncated
    assert len({r["uid"] for r in rows}) == len(rows)
    mock.book.pop()
    assert read() == (rows, False)
    mock.book = mock.book[:501]
    held = begin()
    page = wait(lambda: call("device.bookPoll", **held), lambda r: r["phase"] != "waiting")
    assert page["phase"] == "reading" and len(page["rows"]) == 500
    call("device.bookCancel", **held)
    rejected(lambda: read(held), "取消|结束|失效|核对")
    assert call("registry.list") == registry and call("workspace.snapshot")["customerCount"] == 0

    mock.blocked.clear()
    mock.release.clear()
    mock.pause_on = True
    held = begin()
    assert mock.blocked.wait(10)
    mock.phone = OTHER
    mock.release.set()
    rejected(lambda: read(held), "身份|核对")
    call("device.stop", ticket=live["ticket"])


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as call, server() as mock:
        check(call, mock)
    print("WAHA contacts passed: scope, paging, overlap, filtering, cancellation, background sync, cap and identity")
