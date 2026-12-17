"""WEBJS private changes via authorized HTTP history, without a device or a live service."""
from tempfile import TemporaryDirectory

from capture import group_customer, workspace
from device import CHATS, CONTACT, OTHER, SELF, account, jid, message, probe, server, sync
from message_events import enable
from online_sync import status


def key(token, outgoing=False, phone=CONTACT):
    return dict(id=token, remote=jid(phone), fromMe=outgoing,
                _serialized=f"{str(outgoing).lower()}_{jid(phone)}_{token}")


def edit(row, text, stamp, **fields):
    data = dict(type="chat", latestEditSenderTimestampMs=stamp * 1000 + 123,
                latestEditMsgKey=key("EDIT", row["fromMe"]))
    return dict(row, body=text, _data=data | fields)


def revoke(token, **fields):
    return dict(message(CONTACT, token, "ignored", True, 1730000010),
                _data=dict(type="revoked", **fields))


def check():
    with TemporaryDirectory() as home, server() as mock:
        mock.chats = [dict(id=jid(CONTACT), archived=True)]
        sent = message(CONTACT, "OUT", "原回复", True)
        received = message(CONTACT, "IN", "原文", stamp=1730000001)
        history = [received, sent]
        mock.messages = {jid(CONTACT): history}
        with workspace(home, create=True) as call:
            auth = account(call)
            group_customer(call, "客户", CONTACT)
            sync(call, mock, auth)
            thread = call("workspace.snapshot")["contacts"][0]["threadId"]

            def read():
                return call("workspace.thread", threadId=thread)["messages"]

            original = read()
            history[:] = [edit(received, "更正", 1730000005), edit(sent, "新回复", 1730000006)]
            sync(call, mock, auth)
            changed = read()
            assert [m["text"] for m in changed] == ["新回复", "更正"], changed
            assert [m["id"] for m in changed] == [m["id"] for m in original]
            assert all(m["change"] == "edit" for m in changed)
            assert call("workspace.snapshot")["contacts"][0]["preview"] == "更正"

            # An older page and invalid cross-chat/direction references cannot overwrite either row.
            for page in (
                [edit(received, "过期", 1730000003), sent],
                [edit(received, "时间倒置", 1730000000), revoke("OUT", protocolMessageKey=key("IN"))],
                [edit(received, "其他会话", 1730000008, latestEditMsgKey=key("E", phone=OTHER)),
                 revoke("OUT", protocolMessageKey=key("OUT", True, OTHER))],
                [revoke("OUT", protocolMessageKey=dict(key("OUT", True), id="X"))],
            ):
                history[:] = page
                sync(call, mock, auth)
                assert read() == changed

            # The revoke envelope can have a different ID. Use only its validated original key.
            history[:] = [revoke("CONTROL", protocolMessageKey=key("OUT", True)), revoke("UNKNOWN"),
                          edit(message(CONTACT, "FIRST", "", stamp=1730000002), "首次已编辑", 1730000007),
                          message(CONTACT, "PLAIN", "[消息已撤回]", stamp=1730000003)]
            sync(call, mock, auth)
            history[:] = [received, edit(sent, "迟到编辑", 1730000012)]
            sync(call, mock, auth)
        with workspace(home) as call:
            rows = read()
            assert [(m["text"], m.get("change") or "") for m in rows] == [
                ("[消息已撤回]", "revoke"), ("更正", "edit"), ("首次已编辑", "edit"), ("[消息已撤回]", "")], rows
            assert rows[0]["id"] == original[0]["id"] and not rows[0]["canQuote"]
            assert call("workspace.snapshot")["customerCount"] == 1


def early():
    # Newest first, two rows per page. Neither original exists when the revoke page commits.
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        auth = account(call)
        group_customer(call, "客户", CONTACT)
        mock.chats = [dict(id=jid(CONTACT))]
        mock.messages = {jid(CONTACT): [
            revoke("CTRL1", protocolMessageKey=key("OUT", True)),
            revoke("CTRL2", protocolMessageKey=key("EDIT", True)),
            message(CONTACT, "IN", "其他", stamp=1730000009),
            message(CONTACT, "OUT", "原文", True, 1730000008),
            edit(message(CONTACT, "EDIT", "原文", True, 1730000006), "编辑版", 1730000007),
        ]}
        sync(call, mock, auth)
        thread = call("workspace.snapshot")["contacts"][0]["threadId"]
        rows = call("workspace.thread", threadId=thread)["messages"]
        assert [m["text"] for m in rows] == ["[消息已撤回]", "[消息已撤回]", "其他"], rows
        assert all(m["change"] == "revoke" and not m["canQuote"] for m in rows[:2])


def live():
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        enable(mock)
        group_customer(call, "客户", CONTACT)
        for phone in (CONTACT, OTHER):
            mock.messages[jid(phone)] = [message(phone, f"M{i}", str(i), i == 2, 1730000000+i)
                                         for i in reversed(range(8))]
        rows = mock.messages[jid(CONTACT)]
        ticket, _ = probe(call, mock, account(call))
        call("device.start", ticket=ticket, confirm=True, scope="all", background=True, liveEvents=True)
        stream = mock.peers.get(timeout=5)
        status(call, "A", "waiting", 1)
        thread = call("workspace.snapshot")["contacts"][0]["threadId"]
        envelope = dict(session="default", me=dict(id=jid(SELF)))
        mock.pages.clear()

        def round_text(n, offsets, others=(0,)):
            status(call, "A", "waiting", n)
            for phone, expected in [(CONTACT, offsets), (OTHER, list(others))]:
                assert [p for path, p in mock.pages if path == f"{CHATS}/{jid(phone)}/messages"] == expected, mock.pages
            mock.pages.clear()
            return [m["text"] for m in call("workspace.thread", threadId=thread)["messages"]]

        # The target is on the third page. A participant hint cannot enlarge a private scan.
        hint = dict(rows[4], body="不可信推送")
        rows[4] = edit(rows[4], "历史更正", 1730000009)
        stream.send(dict(envelope, event="message.ack", payload=dict(rows[5], ack=3, to=jid(OTHER))))
        stream.send(dict(envelope, event="message.ack", payload=dict(rows[5], ack=3, ackName="SERVER")))
        stream.send(dict(envelope, event="message.edited", payload=dict(hint, participant=jid(OTHER))))
        stream.send(dict(envelope, event="message.any", payload=hint))
        assert round_text(2, [0])[3] == "3"
        stream.send(dict(envelope, event="message.edited", payload=hint))
        assert round_text(3, [0, 2, 4])[3] == "历史更正"
        stream.drop()
        stream = mock.peers.get(timeout=6)
        complete = [0, 2, 4, 6, 8]
        round_text(4, complete, complete)
        # Coalesce an explicit first-page hint with an unnumbered revoke during an HTTP scan.
        mock.pause_on = f"{CHATS}/{jid(CONTACT)}/messages"
        call("device.now", ticket=ticket)
        assert mock.blocked.wait(5)
        try:
            rows[5] = dict(revoke("M2"), timestamp=rows[5]["timestamp"])
            stream.send(dict(envelope, event="message.edited", payload=dict(rows[0], editedMessageId="M7")))
            stream.send(dict(envelope, event="message.revoked", payload=dict(after=revoke("M3"))))
        finally:
            mock.release.set()
        assert round_text(6, [0, 0, 2, 4], [0, 0])[2:4] == ["[消息已撤回]", "历史更正"]
        call("device.stop", ticket=ticket)


if __name__ == "__main__":
    check()
    early()
    live()
    print("PASS WAHA private HTTP changes, cross-page revokes, bounded event hints, isolation and reconnect")
