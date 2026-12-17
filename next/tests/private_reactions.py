"""Private reactions through the Release Bridge and an isolated synthetic linked device."""
from tempfile import TemporaryDirectory
from time import localtime, strftime, time

from capture import group_customer, workspace
from device import CONTACT, OTHER, SELF, grant, jid, poll, rejected
from device_direct import temporary_device, until
from online_sync import wait
from outbound_changes import CHANGE_DEVICE
from private_changes import change, start
from send_live import wait_for_result

REACTION_DEVICE = CHANGE_DEVICE.replace("'desktop-change'", "'desktop-change','desktop-react'")


def check(home, runtime):
    with workspace(home, create=True) as call:
        target, device, ticket = start(call, runtime)
        read = lambda: call("workspace.thread", **target)
        commands = lambda: device.commands("desktop-react")
        stamp = int(time()) - 600

        def react(key, emoji, offset, outgoing=False, mine=False, **extra):
            device.emit("desktop-reaction", **(dict(phone=CONTACT, id=key, outgoing=outgoing,
                        mine=mine, emoji=emoji, at=stamp*1000+offset) | extra))

        # The two actors can react to the same original, even before it arrives.
        react("IN", "👍", 4500, mine=True)
        react("IN", "❤️", 4600)
        device.private("上海", key="IN", at=stamp)
        device.private("收到", key="OUT", outgoing=True, ack=3, at=stamp+1)
        page = wait(read, lambda p: len(p["messages"]) == 2)
        incoming, reply = page["messages"]
        assert (incoming["myReaction"], incoming["peerReaction"]) == ("👍", "❤️")

        def source(row):
            return dict(target, generation=page["generation"], messageId=row["id"], expectedText=row["text"])

        def current(row):
            return next(m for m in read()["messages"] if m["id"] == row["id"])

        def preview(row, emoji):
            proof = dict(source(row), change="react", text=emoji)
            operation = call("send.changePrepare", **proof)["operation"]
            return dict(proof, operation=operation, confirm=True)

        def submit(row, key, emoji):
            before = len(commands())
            result = call("send.changeStart", **preview(row, emoji))
            cmd = wait(commands, lambda rows: len(rows) > before)[-1]
            assert cmd["id"] != key and cmd["originalId"] == key and cmd["phone"] == CONTACT
            assert cmd["outgoing"] == row["outgoing"] and cmd["emoji"] == emoji and cmd["connectionId"]
            return result, {k: cmd[k] for k in ("id", "phone", "originalId", "outgoing", "emoji")}

        # Each author has a separate clock. Late events cannot restore a removed reaction.
        call("assistant.message", **target, ids=[incoming["id"]], op="reaction", value="👏")
        call("workspace.draft", **target, text="保留草稿")
        contact = lambda: call("workspace.snapshot", threadId=target["threadId"])["contacts"][0]
        prior = contact()
        react("IN", "", 4701)
        react("IN", "❤️", 4700)
        react("IN", "👍", 4500, mine=True)
        react("IN", "🙏", 4800, outgoing=True)
        react("IN", "🙏", 4900, connectionId="old")
        react("OUT", "👏", 5000, outgoing=True, archived=True)
        wait(lambda: current(reply), lambda m: m["peerReaction"] == "👏")
        row = current(incoming)
        assert (row["reaction"], row["myReaction"], row["peerReaction"]) == ("👏", "👍", "")
        assert current(reply)["delivery"] == "已读" and not current(reply)["myReaction"]
        updated = contact()
        assert all(updated[k] == prior[k] for k in ("lastId", "preview", "unreadMessages"))
        status = call("send.changeStatus", **source(incoming))
        assert status["react"] and not status["edit"] and not status["revoke"]
        rejected(lambda: preview(incoming, "ordinary text"), "表情")
        call("send.changeStart", **(preview(incoming, "❤️") | dict(text="🙏")), expect_error="已变化")
        assert not commands()

        # Reacting to evidence must not alter its original text or create a new message.
        call("workspace.suggest", threadId=target["threadId"], messageId=incoming["id"], field="city", suggestion="上海")
        for emoji in ("❤️", ""):
            previous = current(incoming)
            result, ack = submit(incoming, "IN", emoji)
            assert current(incoming) == previous
            device.emit("private-reacted", **ack, at=int(time()*1000))
            wait_for_result(call, result, "sent")
            assert current(incoming) == previous | dict(myReaction=emoji)
        assert read()["draft"] == "保留草稿" and len(read()["messages"]) == 2

        # An interrupted request is settled only by our own exact echo on this original.
        result, ack = submit(reply, "OUT", "👍")
        device.emit("private-command-error", id=ack["id"], dispatched=True)
        wait_for_result(call, result, "unknown")
        react("OUT", "👍", 5400, outgoing=True)
        wait(lambda: current(reply), lambda m: m["peerReaction"] == "👍")
        assert call("send.changeStatus", **source(reply))["pending"]
        react("OUT", "👍", 120000, outgoing=True, mine=True)  # Replayed from eight minutes before submission.
        wait(lambda: current(reply), lambda m: m["myReaction"] == "👍")
        assert call("send.changeStatus", **source(reply))["pending"]
        now = int(time()*1000)
        react("OUT", "👍", 0, outgoing=True, mine=True, at=now)
        wait(lambda: call("send.changeStatus", **source(reply)), lambda s: not s["pending"], timeout=8)

        # Revocation wins even if a newer reaction arrives. No extra archive or auto-created contact.
        change(device, "OUT", outgoing=True)
        react("OUT", "❤️", 0, outgoing=True, at=now+1)
        react("EARLY", "👍", 6500, phone=OTHER)
        react("EARLY", "❤️", 6501, mine=True, phone=OTHER)
        device.private("进群前", key="EARLY", phone=OTHER, at=stamp)
        wait(lambda: call("assistant.pending", account="A", phone=OTHER), lambda p: p["rows"])
        assert call("workspace.snapshot")["customerCount"] == 1
        member = group_customer(call, "新成员", OTHER)
        thread = call("workspace.start", customerId=member["id"], account="A")
        linked, = call("workspace.thread", threadId=thread["threadId"])["messages"]
        assert linked["text"] == "进群前" and linked["peerReaction"] == "👍" and linked["myReaction"] == "❤️"
        revoked = current(reply)
        assert revoked["change"] == "revoke" and not revoked["myReaction"] and not revoked["peerReaction"]
        rejected(lambda: preview(revoked, "👍"), "原消息")
        # A copied platform ID alone cannot attach a reaction or authorize sending.
        call("assistant.import", account="A", phone=CONTACT, privateConfirmed=True, rows=[
            dict(direction="来信", stamp=strftime("%Y-%m-%d %H:%M:%S", localtime(stamp+2)), body="导入", external=f"wa:false_{jid(CONTACT)}_FAKE")])
        imported = next(m for m in read()["messages"] if m["text"] == "导入")
        rejected(lambda: preview(imported, "👍"), "原消息")

        react("FAKE", "👍", 6800)
        device.private("后续消息", key="AFTER")
        wait(read, lambda p: any(m["text"] == "后续消息" for m in p["messages"]))
        assert not current(imported)["peerReaction"]
        device.private("导入", key="FAKE", at=stamp+2)
        wait(lambda: current(imported), lambda m: m["peerReaction"] == "👍", timeout=8)
        assert call("send.changeStatus", **source(imported))["react"]

        # A mismatched receipt followed by a disconnect never proves delivery.
        result, ack = submit(incoming, "IN", "🙏")
        for wrong in (dict(phone=OTHER), dict(originalId="OUT"), dict(outgoing=True), dict(emoji="👏")):
            device.emit("private-reacted", **(ack | wrong), at=int(time()*1000))
        device.emit("reconnecting")
        wait_for_result(call, result, "unknown")
        call("device.stop", ticket=ticket)

    with workspace(home) as call:
        # Reopened history and the incremental receipt API expose both authors, including removals.
        saved, = call("assistant.history", threadId=thread["threadId"], query="进群前")["rows"]
        assert (saved["myReaction"], saved["peerReaction"]) == ("❤️", "👍")
        saved, = call("assistant.history", **target, query="上海")["rows"]
        assert (saved["myReaction"], saved["peerReaction"], saved["reaction"]) == ("", "", "👏")
        update, = call("workspace.receipts", **target, ids=[incoming["id"], reply["id"], linked["id"]])["reactions"]
        assert update == dict(id=incoming["id"], myReaction="", peerReaction="")
        scope = dict(scope="all", includeArchived=True)
        ticket = call("device.probe", **grant(call), **scope, me=SELF, consent=True)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("device.start", **scope, ticket=ticket, background=True, send=True, confirm=True)
        until(lambda: len(device.commands("sync-settings")) >= 2)
        device.emit("archive-ready")
        wait(lambda: call("send.available", account="A", peer=CONTACT), lambda r: r["available"])
        react("IN", "🙏", 7100)
        wait(lambda: current(incoming), lambda m: m["peerReaction"] == "🙏")
        assert not current(incoming)["myReaction"] and current(incoming)["reaction"] == "👏"
        pending = call("send.changeStatus", **source(incoming))["pending"]
        assert pending
        call("send.changePrepare", **source(incoming), change="react", text="🙏", expect_error="阻止重复")
        call("send.changeResolve", **source(incoming), operation=pending, confirm=True, verified="failed")
        assert not call("send.changeStatus", **source(incoming))["pending"]
        assert len(commands()) == 4 and not device.commands("send") and not device.commands("desktop-change")
        assert read()["draft"] == "保留草稿" and not read()["deliveryWarning"]
        assert call("maintenance.health")["integrity"] and not call("device.list")["errors"]
        call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with TemporaryDirectory() as home, temporary_device(REACTION_DEVICE) as runtime:
        check(home, runtime)
    print("PASS private reactions, replay order, offline confirmation, drafts and group linkage")
