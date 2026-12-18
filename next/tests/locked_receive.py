"""Lock and resume real Bridge processes with disposable SQLCipher files and loopback WAHA peers."""
from contextlib import closing
from tempfile import TemporaryDirectory

from capture import PASSWORD, workspace
from device import CONTACT, account, grant, jid, poll, probe, server
from group_events import event
from group_recheck import peer
from group_sync import FIRST, GRANT, MEMBER, SELF, poll as group_poll, rejected, wait_background
from online_sync import incoming, status, total, verify, wait
from rotation import Window


def lock(window, background, **options):
    state = dict(exists=True, background=background)
    assert window.call("session.lock", **options) == state
    assert window.call("session.status") == state


def unlock(window):
    fresh = window.call("session.unlock", password=PASSWORD)["session"]
    assert fresh and fresh != window.token
    rejected(lambda: window.call("workspace.snapshot"), "已锁定")
    window.token = fresh


def private(call, mock, background):
    ticket, ready = probe(call, mock, grant(call, mock.code))
    assert ready["phase"] == "ready"
    call("device.start", ticket=ticket, confirm=True, scope="single", peer=CONTACT,
         background=background, send=background, interval=0 if background else 5)
    state = status(call, mock.code, "waiting", 1) if background else poll(call, ticket)
    assert state["phase"] == "waiting" and state["send"] == background
    return ticket


def released(reader, mock):
    ticket, ready = probe(reader, mock, grant(reader, mock.code))
    assert ready["phone"] == mock.phone
    reader("device.stop", ticket=ticket)


def check_assistants(home, a, b):
    b.phone = "+12025550122"
    with closing(Window(home, create=True, password=PASSWORD)) as owner, workspace(home) as reader:
        call = owner.call
        for mock, code in ((a, "A"), (b, "B")):
            account(call, code)
            mock.code, mock.chats = code, [{"id": jid(CONTACT)}]
            mock.messages = {jid(CONTACT): [incoming(mock, 0)]}

        front = private(call, b, False)
        back = private(call, a, True)
        staged = call("customers.stage", offset=0, rows=[dict(phone=CONTACT)])
        original = owner.token
        lock(owner, True)
        for token in (None, "", original):
            owner.token = token
            for action in ("workspace.snapshot", "device.list", "groupSync.list", "maintenance.resetPreview"):
                rejected(lambda: call(action), "已锁定")
            rejected(lambda: call("session.lock", disconnect=True), "已锁定")
            rejected(lambda: call("device.now", ticket=back), "已锁定")
            rejected(lambda: call("registry.save", row=dict(phone=CONTACT)), "已锁定")
        rejected(lambda: call("session.demo"), "解锁")
        rejected(lambda: call("session.create", password=PASSWORD), "解锁")
        rejected(lambda: call("session.unlock", password="wrong-password"), "密码")
        assert call("session.status") == dict(exists=True, background=True)
        released(reader, b)
        verify(reader, "A", 1)

        # The owner receives no commands for a full timer cycle. Only the independent
        # observer can check that a newly arrived message was committed while locked.
        for mock in (a, b):
            mock.messages[jid(CONTACT)].insert(0, incoming(mock, 1))
        wait(lambda: total(reader, "A"), lambda n: n == 2)
        verify(reader, "A", 2)
        verify(reader, "B", 1)
        unlock(owner)
        rejected(lambda: call("customers.stage", offset=1, rows=[dict(phone=CONTACT)], **staged), "重新核对")
        row = status(call, "A", "waiting", 2)
        assert row["ticket"] != back and row["background"] and not row["send"]
        rejected(lambda: call("device.poll", ticket=front), "已结束")
        rejected(lambda: call("device.now", ticket=back), "已结束")
        grant_reply = dict(account="A", phone=row["phone"], peer=CONTACT, approval=row["approval"], confirm=True)
        rejected(lambda: call("device.enableSend", ticket=back, **grant_reply), "已结束")
        assert call("device.enableSend", ticket=row["ticket"], **grant_reply)["send"]
        call("device.now", ticket=row["ticket"])
        status(call, "A", "waiting", row["rounds"] + 1)
        verify(call, "A", 2)
        assert not call("registry.list")["rows"]

        lock(owner, False, disconnect=True)
        released(reader, a)
        unlock(owner)
        assert not call("device.list")["rows"]
        # Revoking archive permission in another window also closes the last
        # locked receiver. Granting it back cannot silently restart that job.
        private(call, a, True)
        lock(owner, True)
        reader("assistant.authorize", account="A", archive=False)
        wait(lambda: call("session.status"), lambda s: s == dict(exists=True, background=False))
        reader("assistant.authorize", account="A", archive=True)
        unlock(owner)
        assert not call("device.list")["rows"]
        private(call, a, True)
        lock(owner, True)
    # Closing the locked window must release the receiver and keep saved messages.
    with workspace(home) as reader:
        released(reader, a)
        verify(reader, "A", 2)


def check_monitor(home, mock):
    with closing(Window(home, create=True, password=PASSWORD)) as owner, workspace(home) as reader:
        call = owner.call
        call("maintenance.account", operation="bind", role="monitor", scope="all", code="",
             binding="合成监控号", transport="waha")

        def start(background):
            ticket = call("groupSync.probe", consent=True, source="watch", port=mock.server_port,
                          secret="synthetic", **GRANT)["ticket"]
            assert group_poll(call, ticket)["phase"] == "ready"
            call("groupSync.start", ticket=ticket, phone=SELF, confirm=True, interval=15,
                 background=background, confirmBackground=background, events=background, confirmEvents=background)
            return ticket

        front = start(False)
        assert group_poll(call, front)["phase"] == "waiting"
        lock(owner, False)
        unlock(owner)
        rejected(lambda: call("groupSync.poll", ticket=front), "已结束")

        back = start(True)
        stream = mock.peers.get(timeout=10)
        wait_background(call, lambda s: s["rows"] and s["rows"][0]["eventStatus"] == "live")
        group = next(g for g in call("groups.coverage", generation=1)["rows"] if g["externalId"] == FIRST)
        lock(owner, True)
        joined = event("locked", "join", MEMBER)
        stream.send(joined)
        stream.send(joined)
        wait(lambda: reader("groups.list", groupId=group["id"], tab="members", generation=1)["rows"],
             lambda rows: len(rows) == 1)
        unlock(owner)
        rejected(lambda: call("groupSync.poll", ticket=back), "已结束")
        rejected(lambda: call("groupSync.stop", ticket=back), "已结束")
        watch, = wait_background(call, lambda s: s["rows"] and s["rows"][0]["eventDuplicates"] == 1)["rows"]
        assert watch["ticket"] != back
        assert call("groupSync.poll", ticket=watch["ticket"])["background"]
        assert watch["eventStatus"] == "live" and watch["eventCreated"] == 1
        lock(owner, False, disconnect=True)
        assert stream.closed.wait(5)


if __name__ == "__main__":
    with TemporaryDirectory() as tmp, server() as a, server() as b:
        check_assistants(tmp, a, b)
    with TemporaryDirectory() as tmp, peer() as monitor:
        check_monitor(tmp, monitor)
    print("Locked reception passed: private messages, monitor events, revocation, resume and disconnect")
