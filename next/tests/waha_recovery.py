"""Only the WS subscription drops. Authorized HTTP remains available throughout."""
from tempfile import TemporaryDirectory
from time import time

import seat_online as seat
from capture import group_customer, workspace
from device import CONTACT, SELF, account, jid, message, probe, server
from message_events import enable
from online_sync import status
from waha_changes import edit, revoke
from waha_reactions import event, snapshot


def private():
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        enable(mock)
        group_customer(call, "回环", CONTACT)
        now = int(time())
        rows = [dict(message(CONTACT, f"M{i}", str(i), i <= 2, now-30+i), ack=1)
                for i in reversed(range(14))]
        mock.messages = {jid(CONTACT): rows}
        ticket, _ = probe(call, mock, account(call))
        call("device.start", ticket=ticket, confirm=True, scope="single", peer=CONTACT, background=True, liveEvents=True)
        stream = mock.peers.get(timeout=5)
        status(call, "A", "waiting", 1)
        thread = call("workspace.snapshot")["contacts"][0]["threadId"]
        mock.pages.clear()
        envelope = dict(session="default", me=dict(id=jid(SELF)))

        def read(rounds, last):
            status(call, "A", "waiting", rounds)
            pages = [offset for path, offset in mock.pages if path.endswith("/messages")]
            assert pages == [*range(0, last, 2), last], pages
            mock.pages.clear()
            return call("workspace.thread", threadId=thread)["messages"]

        # NOWEB can omit "to" and the raw key. Only HTTP may advance the receipt.
        rows[-2]["ack"] = 2
        hint = dict(id=rows[-2]["id"], fromMe=True, ack=3, ackName="READ", **{"from": jid(CONTACT)})
        stream.send(dict(envelope, event="message.ack", payload=hint))
        assert read(2, 12)[1]["delivery"] == "已送达"
        stream.send(event(rows[-7], "❤️", now))
        assert read(3, 6)[6]["peerReaction"] == "❤️"
        rows[-6] = edit(rows[-6], "跨页更正", now)
        stream.send(dict(envelope, event="message.edited", payload=dict(rows[0], editedMessageId="M5")))
        assert read(4, 8)[5]["text"] == "跨页更正"
        rows[-1] = dict(revoke("M0"), timestamp=rows[-1]["timestamp"])
        stream.send(dict(envelope, event="message.revoked", payload=dict(after=revoke("CTRL"), revokedMessageId="M0")))
        assert read(5, 12)[0]["change"] == "revoke"

        stream.drop()
        assert stream.closed.wait(3)
        rows[-2]["ack"] = 3
        rows[-3] = dict(revoke("M2"), timestamp=rows[-3]["timestamp"])
        rows[-4] = edit(rows[-4], "历史更正", now)
        rows[-5] = snapshot(rows[-5], "👍", now*1000)
        rows.insert(-8, message(CONTACT, "LATE", "迟到来信", stamp=now-24))
        mock.peers.get(timeout=6)
        result = read(6, 15)
        assert len(result) == 15 and sum(m["text"] == "迟到来信" for m in result) == 1
        assert result[1]["delivery"] == "已读" and result[2]["change"] == "revoke"
        assert result[3]["text"] == "历史更正" and result[4]["myReaction"] == "👍"
        call("device.stop", ticket=ticket)


def rooms():
    with TemporaryDirectory() as home, seat.Server() as mock, workspace(home, create=True) as call:
        enable(mock, "support")
        call("maintenance.account", operation="bind", code="S", role="support", binding="席位", scope="all")
        for i in range(6):
            mock.incoming("support", seat.FIRST, f"群聊{i}", stamp=1730000010+i)

        def live(action, **args):
            if action == "device.start":
                args["liveEvents"] = True
            return call(action, **args)

        auth = seat.connect(live, mock, send=False)
        stream = mock.peers.get(timeout=5)
        before = seat.settled(call, auth)["rounds"]
        room = seat.watch(call, auth, seat.FIRST)
        before = seat.settled(call, auth, before)["rounds"]
        mock.pages.clear()
        stream.drop()
        assert stream.closed.wait(3)
        rows = mock.messages["support", seat.FIRST]
        mock.incoming("support", seat.FIRST, "旧页补收", stamp=1730000005)
        rows.insert(-1, rows.pop(0))
        mock.peers.get(timeout=6)
        seat.settled(call, auth, before)
        assert [(group, i) for _, group, i in mock.pages if group] == [(seat.FIRST, i) for i in range(9)], mock.pages
        messages = call("assistant.room", **room)["messages"]
        assert len(messages) == 8 and sum(m["text"] == "旧页补收" for m in messages) == 1
        call("device.stop", **auth)


if __name__ == "__main__":
    private()
    rooms()
    print("PASS WAHA deep receipt, reaction, edit and revoke hints, WS-only private and authorized room recovery")
