"""WAHA private event hints, HTTP snapshots and one-shot reaction writes on loopback."""
from tempfile import TemporaryDirectory
from time import time

from capture import group_chat, workspace
from device import CHATS, CONTACT, OTHER, SELF, account, jid, message, probe, server
from message_events import enable
from online_sync import status, wait
from send_live import online, wait_for_result
from waha_outbound import Changes


def snapshot(row, emoji, at, mine=True, peer=CONTACT):
    key = dict(id="CONTROL", fromMe=mine, remoteJid=jid(peer).replace("c.us", "s.whatsapp.net"))
    return dict(row, _data=dict(reactions=[dict(key=key, text=emoji, senderTimestampMs=str(at))]))


def event(row, emoji, at, mine=False):
    payload = message(CONTACT, "CTRL"+str(at), "通知正文不导入", mine, at)
    payload["reaction"] = dict(messageId=row["id"], text=emoji)
    return dict(event="message.reaction", session="default", me=dict(id=jid(SELF)), payload=payload)


def receive():
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        enable(mock)
        now = int(time())
        incoming = message(CONTACT, "FIRST", "来信", False, now-60)
        sent = dict(message(CONTACT, "SECOND", "回复", True, now-50), ack=3)
        # NOWEB exposes the remote chat as "from", even for the account's replies.
        sent["from"] = sent.pop("to")
        sent["_data"] = dict(key=dict(id="SECOND", fromMe=True, remoteJid=jid(CONTACT)))
        rows = [sent, snapshot(incoming, "👍", (now-5)*1000+456)]
        # Only the LID explicitly paired with the original's phone is trusted.
        data = rows[1]["_data"]
        data["key"] = dict(id="FIRST", fromMe=False, remoteJid="12345678@lid", remoteJidAlt=jid(CONTACT))
        data["reactions"][0]["key"]["remoteJid"] = "12345678@lid"
        data["reactions"].append(dict(key=dict(fromMe=True,remoteJid="87654321@lid"),text="😢",senderTimestampMs=now*1000))
        mock.messages = {jid(CONTACT): rows}
        account_info = account(call)
        who = group_chat(call, "测试客户", CONTACT)
        ticket, _ = probe(call, mock, account_info)
        call("device.start", ticket=ticket, scope="single", peer=CONTACT, background=True, liveEvents=True, confirm=True)
        stream = mock.peers.get(timeout=5)
        status(call, "A", "waiting", 1)
        read = lambda: call("workspace.thread", threadId=who["threadId"])["messages"]
        first, second = read()
        assert first["myReaction"] == "👍" and second["delivery"] == "已读"
        prior = call("workspace.snapshot")["contacts"][0]

        # A participant from a different conversation cannot act for this peer.
        invalid = event(incoming, "👏", now)
        invalid["payload"]["participant"] = jid(OTHER)
        stream.send(invalid)
        conflict = event(incoming, "👏", now)
        wrong = dict(remoteJid=jid(CONTACT), id="SECOND", fromMe=True)
        conflict["payload"]["_data"] = dict(message=dict(reactionMessage=dict(key=wrong, text="👏")))
        stream.send(conflict)
        webjs = event(sent, "❤️", now)
        webjs["payload"].update(to=jid(CONTACT), participant=jid(CONTACT))
        stream.send(webjs)
        got, reply = wait(read, lambda m: m[1]["peerReaction"] == "❤️")
        assert got == first and reply == second | dict(peerReaction="❤️")
        # An explicit removal tombstone must win over both replay and a stale HTTP page.
        removed = event(incoming, "", now, True)
        removed["payload"]["from"] = removed["payload"].pop("to")
        stream.send(removed)
        stream.send(event(incoming, "🙏", now-1, True))
        wait(read, lambda m: m[0]["myReaction"] == "")
        # Reaction-only history rows do not create text messages or move the latest anchor.
        rows.insert(0, event(incoming, "👏", now+1)["payload"])
        stream.send(dict(removed, event="message.any"))
        first, reply = wait(read, lambda m: m[0]["peerReaction"] == "👏")
        assert not first["myReaction"] and reply["peerReaction"] == "❤️"
        after = call("workspace.snapshot")["contacts"][0]
        assert all(after[k] == prior[k] for k in ("preview", "lastId", "unreadMessages"))
        call("device.stop", ticket=ticket)


def send():
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        now = int(time())
        records = {k: dict(message(CONTACT, k, k, k=="SELF", now-60), ack=2)
                   for k in ("IN", "SELF", "OLD", "STALE", "MISSING", "WRONG", "REJECT", "DROP", "SWITCH")}
        mock.messages = {jid(CONTACT): list(records.values())}
        mock.RequestHandlerClass, mock.target = Changes, ""
        account(call)
        call("assistant.authorize", account="A", archive=True, media=True)
        person = group_chat(call, "回环客户", CONTACT)
        ticket = online(call, mock)
        identity = dict(account="A", threadId=person["threadId"], customerId=person["id"])
        read = lambda: call("workspace.thread", **identity)
        page = read()
        saved = {m["text"]: m for m in page["messages"]}
        assert set(saved) == set(records)
        call("workspace.draft", **identity, text="草稿")

        def attempt(k, emoji, phase, after=None, code=200, before=None):
            mid = records[k]["id"]
            mock.target = f"{CHATS}/{jid(CONTACT)}/messages/{mid}"
            mock.row = before or records[k]
            mock.after = (lambda: snapshot(records[k], emoji, int(time()*1000))) if phase == "sent" else after
            mock.code, mock.writes, mock.reads = code, [], 0
            proof = dict(identity, phone=CONTACT, version=person["version"], generation=page["generation"],
                         messageId=saved[k]["id"], expectedText=k, change="react", text=emoji)
            op = call("send.changePrepare", **proof)["operation"]
            result = call("send.changeStart", **proof, operation=op, confirm=True)
            wait_for_result(call, result, phase)
            write = ("PUT", "/api/reaction", dict(session="default", messageId=mid, reaction=emoji))
            assert mock.writes == ([] if before else [write]), mock.writes
            if phase == "sent":
                records[k] = mock.row
                saved[k]["myReaction"] = emoji
            elif phase == "unknown":
                assert call("send.changeStatus", **proof)["pending"] == op
            current = read()
            assert current["draft"] == "草稿" and {m["text"]:m for m in current["messages"]} == saved

        stamp = now*1000
        attempt("IN", "❤️", "sent")
        attempt("IN", "", "failed", before=message(CONTACT, "IN", "IN", False, now-60))
        attempt("IN", "👍", "sent")
        attempt("IN", "", "sent")
        attempt("SELF", "👏", "sent")
        attempt("OLD", "👍", "unknown", snapshot(records["OLD"], "👍", stamp-30000))
        attempt("STALE", "👍", "failed", before=dict(records["STALE"], body="已更改"))
        attempt("SWITCH", "👍", "failed", before=snapshot(records["SWITCH"], "👏", stamp))
        attempt("MISSING", "🙏", "unknown", records["MISSING"], code=204)
        attempt("WRONG", "👍", "unknown", snapshot(records["WRONG"], "👍", stamp, mine=False))
        attempt("REJECT", "👍", "failed", code=403)
        attempt("DROP", "👏", "unknown", code=0)
        call("device.stop", ticket=ticket)


if __name__ == "__main__":
    receive()
    send()
    print("PASS WAHA reaction history, authorized events, actor isolation, verified writes and uncertain results")
