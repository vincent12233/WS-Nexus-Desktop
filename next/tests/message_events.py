"""Loopback WAHA event hints and authorized HTTP history on a disposable encrypted workspace."""
from queue import Queue
from tempfile import TemporaryDirectory
from time import time
from urllib.parse import parse_qs, urlsplit
from capture import workspace, group_customer
from device import CONTACT, OTHER, SELF, account, grant, jid, message, probe, server
from device_known import requested
from group_events import EventSocket
from online_sync import wait, status


def enable(mock, session="default"):
    class Events(EventSocket, mock.RequestHandlerClass):
        def do_GET(self):
            url = urlsplit(self.path)
            if url.path != "/ws":
                return super().do_GET()
            topics = ["message.any", "message.edited", "message.revoked", "message.reaction", "message.ack"]
            assert parse_qs(url.query) == {"session": [session], "events": topics, "x-api-key": ["test"]}
            self.upgrade()

    mock.peers = Queue()
    mock.redirect = False
    mock.RequestHandlerClass = Events


def check(call, mock):
    enable(mock)
    group_customer(call, "新成员", CONTACT)
    mock.messages[jid(CONTACT)] = []
    ticket, _ = probe(call, mock, account(call))
    call("device.start", ticket=ticket, confirm=True, scope="customers", background=True, liveEvents=True)
    wait(lambda: status(call, "A", "waiting", 1), lambda r: r.get("liveStatus") == "live", timeout=5)
    stream = mock.peers.get(timeout=4)
    hint = dict(event="message.any", session="default", me=dict(id=jid(SELF)),
                payload=message(OTHER, "NEVER", "事件内容不写入"))
    rows = mock.messages[jid(CONTACT)]
    def received(n):
        row, = wait(lambda: call("workspace.snapshot")["contacts"], lambda r: r and r[0]["preview"] == n, timeout=8)
        return row
    rows.append(message(CONTACT, "FIRST", "来信", stamp=int(time())))
    for _ in range(8):
        stream.send(hint)
    received("来信")
    status(call, "A", "waiting", 2)
    # No hint for the gap. Restoring the subscription should trigger an authorized scan.
    stream.drop()
    assert stream.closed.wait(3)
    wait(lambda: call("device.list")["rows"][0], lambda r: r["liveStatus"] == "retrying", timeout=3)
    rows.insert(0, dict(message(CONTACT, "PHONE", "手机发出", True, int(time())+1), ack=3))
    second = mock.peers.get(timeout=6)
    row = received("手机发出")
    assert row["outgoing"] and row["delivery"] == "已读"
    assert len(call("workspace.thread", threadId=row["threadId"])["messages"]) == 2
    assert requested(mock) == {jid(CONTACT)} and not call("workspace.snapshot")["waitingCount"]
    assert call("device.list")["rows"][0]["rounds"] <= 3
    second.send(dict(hint, session="other"))
    wait(lambda: call("device.list"), lambda r: r["errors"] and not r["rows"], timeout=5)
    assert second.closed.wait(3)

    # A custom interval cannot opt into faster reads. A refused socket keeps HTTP polling.
    ticket, _ = probe(call, mock, grant(call))
    call("device.start", ticket=ticket, confirm=True, scope="customers", interval=5, background=True,
         liveEvents=True, expect_error="重新核对")
    mock.redirect = True
    ticket, _ = probe(call, mock, grant(call))
    call("device.start", ticket=ticket, confirm=True, scope="single", peer=CONTACT, background=True, liveEvents=True)
    row = status(call, "A", "waiting", 1)
    assert row["liveStatus"] == "unavailable" and row["interval"] == 5
    rows.insert(0, message(CONTACT, "FALLBACK", "定时接收", stamp=int(time())+3))
    received("定时接收")
    assert mock.peers.empty() and not mock.errors
    call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        check(call, mock)
    print("PASS WAHA hints, HTTP source, reconnection, phone echo, scope, session identity and polling fallback")
