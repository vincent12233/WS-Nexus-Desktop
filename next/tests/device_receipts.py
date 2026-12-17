"""Out-of-order delivery reports from local simulated devices in a temporary SQLCipher workspace."""
from tempfile import TemporaryDirectory
from time import time
from uuid import uuid4

from capture import workspace
from device import CONTACT, OTHER, SELF as MOBILE, account, grant, jid, message, poll, server, sync
from device_direct import temporary_device, until
from device_history import HistoryDevice, seed_private
from direct_groups import FAKE, Fixture, bind, open_seat
from seat_online import FIRST, SECOND, SELF, draft, review, Server, connect, settled, wait, watch
from send_live import wait_for_result


def pending(home, runtime):
    scope = dict(account="A", phone=CONTACT)
    with workspace(home, create=True) as call:
        bind(call, "A", "assistant")
        call("assistant.authorize", account="A", archive=True)
        device = HistoryDevice(runtime).profile(MOBILE)
        ticket = call("device.probe", **grant(call), scope="all", me=MOBILE, consent=True)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("device.start", ticket=ticket, scope="all", confirm=True, background=True)
        until(lambda: device.commands("sync-settings"))
        device.private("incoming", key="IN", ack=4)
        device.private("outgoing", key="OUT", outgoing=True, ack=1)
        device.private("other", key="OUT", outgoing=True, phone=OTHER, ack=0)

        def inbox():
            return {r["phone"]: r["delivery"] for r in call("assistant.coverage", kind="inbox")["rows"]}

        wait(inbox, lambda rows: rows == {CONTACT: "服务器已接收", OTHER: "等待平台确认"})
        device.emit("desktop-ack", id="OUT", phone=CONTACT, outgoing=True, ack=3)
        wait(inbox, lambda rows: rows[CONTACT] == "已读")
        device.private("outgoing", key="OUT", outgoing=True, ack=1)
        device.emit("desktop-ack", id="IN", phone=CONTACT, outgoing=True, ack=4)
        device.emit("desktop-ack", id="OUT", phone=CONTACT, outgoing=True, ack=-1)
        device.emit("desktop-ack", id="OUT", phone=OTHER, outgoing=True, ack=2)
        wait(inbox, lambda rows: rows[OTHER] == "已送达")
        assert call("workspace.snapshot")["customerCount"] == 0 and not device.commands("send")
        call("device.stop", ticket=ticket)

    # Restart with no device. A revoked grant must defer both messages and receipts.
    with workspace(home) as call:
        outgoing, incoming = call("assistant.pending", **scope)["rows"]
        assert outgoing["delivery"] == "已读" and incoming["delivery"] == ""
        inbox_row, = call("assistant.coverage", kind="inbox", query=CONTACT)["rows"]
        assert inbox_row["delivery"] == "已读" and inbox_row["lastPendingId"] == outgoing["id"]
        scope["lastPendingId"] = inbox_row["lastPendingId"]
        call("assistant.authorize", account="A", archive=False)
        call("customers.save", name="中心档案", phone=CONTACT)
        assert not call("assistant.pending", **scope)["linkedThread"]
        assert call("workspace.snapshot")["waitingCount"] == 3
        call("assistant.authorize", account="A", archive=True)
        latest, = call("workspace.snapshot")["contacts"]
        assert latest["delivery"] == "已读" and latest["outgoing"]
        thread = latest["threadId"]
        assert call("assistant.pending", **scope)["linkedThread"] == thread
        for change in [dict(account="B"), dict(phone=OTHER), dict(lastPendingId=0), dict(phone=CONTACT[1:])]:
            assert not call("assistant.pending", **(scope | change))["linkedThread"]
        assert call("assistant.pending", **scope, all=True)["rows"][0]["delivery"] == "已读"
        assert call("workspace.receipts", threadId=thread)["receipts"] == {str(latest["lastId"]): "已读"}
        assert call("assistant.pending")["rows"][0]["delivery"] == "已送达"


def pending_waha():
    with TemporaryDirectory() as home, workspace(home, create=True) as call, server() as mock:
        auth = account(call)
        mock.chats = [dict(id=jid(CONTACT), archived=True)]
        row = message(CONTACT, "SEEN", "pending", outgoing=True)
        mock.messages = {jid(CONTACT): [row]}
        for code, label in [(0, "等待平台确认"), (2, "已送达"), (-1, "已送达"), (3, "已读")]:
            row["ack"] = code
            result = sync(call, mock, auth)
            assert result["pending"] == (code == 0) and result["duplicate"] == (code != 0)
            record, = call("assistant.pending")["rows"]
            assert record["archived"] and record["delivery"] == label
        call("customers.save", name="客户中心", phone=CONTACT)
        row["ack"] = 1
        assert sync(call, mock, auth)["duplicate"] == 1
        assert call("workspace.snapshot")["contacts"][0]["delivery"] == "已读"


def private(call, runtime):
    target = seed_private(call)
    device = HistoryDevice(runtime).profile(MOBILE)
    call("assistant.authorize", account="A", archive=True, media=True)
    scope = dict(scope="single", peer=CONTACT, media=True)
    ticket = call("device.probe", **grant(call), **scope, me=MOBILE, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", **scope, ticket=ticket, background=True, send=True, confirm=True)

    def read():
        return call("workspace.thread", **target)

    call("workspace.draft", **target, text="confirmed")
    proof = dict(target, generation=read()["generation"], expectedDraft="confirmed", expectedFile="", lastId=0)
    operation = call("send.prepare", **proof)["operation"]
    result = call("send.start", **proof, confirm=True, operation=operation)
    key = until(lambda: device.commands("send"))[0]["id"]

    def ack(status, **changes):
        device.emit("desktop-ack", **(dict(id=key, phone=CONTACT, outgoing=True, ack=status) | changes))

    # Force the early receipt to be drained while the sender still awaits the echo.
    ack(2)
    device.private("arrived while pending", key="IN")
    wait(read, lambda page: len(page["messages"]) == 1)
    assert read()["draft"] == "confirmed"
    device.private("confirmed", key=key, outgoing=True)
    device.emit("private-sent", id=key)
    wait_for_result(call, result, "sent")

    def labels():
        return {m["text"]: m["delivery"] for m in read()["messages"]}

    wait(labels, lambda rows: rows.get("confirmed") == "已送达")
    device.private("second", key="SECOND", outgoing=True)
    wait(read, lambda page: len(page["messages"]) == 3)
    ack(4, phone=OTHER)
    ack(4, outgoing=False)
    ack(4, connectionId=str(uuid4()))
    ack(4, id="IN")
    ack(5)
    ack("4")
    ack(3)
    ack(1)
    ack(-1)
    # A linked phone can publish a read receipt before the message body.
    ack(3, id="SYNC")
    ack(1, id="SYNC")
    ack(-1, id="SECOND")
    rows = wait(labels, lambda current: current["second"] == "平台报告失败")
    assert not rows["arrived while pending"] and rows["confirmed"] == "已读", rows
    device.private("second", key="SECOND", outgoing=True, ack=1)
    device.private("from another device", key="SYNC", outgoing=True, ack=2)
    rows = wait(labels, lambda current: current.get("from another device") == "已读")
    assert rows["second"] == "平台报告失败"
    preview = call("workspace.snapshot", threadId=target["threadId"])["contacts"][0]
    assert preview["outgoing"] and preview["delivery"] == "已读" and preview["preview"] == "from another device"
    # A prior bridge could save a bare ID or either form of the peer JID.
    # Standalone receipts can arrive without a replay of the message body.
    legacy = ["BARE", f"true_{jid(CONTACT)}_OLD", f"true_{CONTACT[1:]}@s.whatsapp.net_LONG"]
    ambiguous = ["BOTH", f"true_{jid(CONTACT)}_BOTH"]
    imported = call("assistant.import", account="A", phone=CONTACT, privateConfirmed=True,
                    rows=[dict(stamp="2025-01-01 12:00", direction="回复", body=external, external=external)
                          for external in legacy + ambiguous])
    assert imported["linked"] == 5
    for token in ("BARE", "OLD", "LONG", "BOTH"):
        ack(3, id=token)
        ack(2, id=token)
    ack(2, id="SECOND")
    rows = wait(labels, lambda current: current["second"] == "已送达")
    assert all(rows[k] == "已读" for k in legacy), rows
    assert all(not rows[k] for k in ambiguous), rows
    assert len(rows) == 9 and not call("device.list")["errors"]
    # Replayed media offers need the same legacy lookup before downloading any bytes.
    keys = ("BARE", "OLD", "LONG", "BOTH", "IN", "BAD@ID", " BAD ", "NEW")
    for token in keys:
        device.emit("private-media-offer", phone=CONTACT, key=token, token=token, outgoing=True, ack=4)
    fetches = wait(lambda: device.commands("media-fetch"), lambda commands: len(commands) >= len(keys))
    assert [q["token"] for q in fetches if q["allow"]] == ["NEW"], fetches
    rows = wait(labels, lambda current: all(current[k] == "已播放" for k in legacy))
    assert all(not rows[k] for k in ambiguous + ["arrived while pending"]), rows
    # Two copies approved in flight can arrive with different captions.
    file = dict(phone=CONTACT, key="NEW", outgoing=True, at=int(time()), mime="text/plain", name="test.txt", data="aGk=")
    device.emit("private-media", **file, caption="original", ack=2)
    device.emit("private-media", **file, caption="", ack=4)
    device.private("incoming", key="NEXT", ack=4)
    rows = wait(labels, lambda current: "incoming" in current)
    assert rows["original"] == "已播放" and len(read()["messages"]) == 11, rows
    preview = call("workspace.snapshot", threadId=target["threadId"])["contacts"][0]
    assert not preview["outgoing"] and not preview["delivery"]

    # A live attachment can finish downloading after the newer message was read.
    bind(call, "B", "assistant")
    call("assistant.authorize", account="B", archive=True)
    call("assistant.import", account="B", phone=CONTACT, privateConfirmed=True,
         rows=[dict(stamp="2025-01-01 12:00", direction="回复", body="other account", external="LATE")])
    mark = dict(threadId=target["threadId"], lastId=preview["lastId"])
    seen = read()["latestInsert"]
    call("workspace.read", **mark)
    call("workspace.draft", **target, text="kept draft")
    at = file["at"] - 10
    late = dict(file, at=at, key="LATE", outgoing=False, notify=True, caption="late attachment")
    for _ in range(2):
        device.emit("private-media", **late)
    device.private("delayed text", at=at, key="LATE_TEXT")
    device.private("old reply", at=at, outgoing=True)
    device.emit("private-batch", texts=[dict(phone=CONTACT, at=at, key="OFFLINE", outgoing=False,
                                              body="history", notify=True)])
    rows = wait(labels, lambda current: "history" in current)
    assert {"late attachment", "delayed text", "old reply"} <= rows.keys()
    assert call("workspace.read", **mark, latestInsert=seen)["stale"]
    contacts = {r["account"]: r for r in call("workspace.snapshot")["contacts"]}
    assert contacts["A"]["unread"] and contacts["A"]["unreadMessages"] == 2, contacts
    assert contacts["A"]["lastId"] == preview["lastId"] and contacts["A"]["preview"] == "incoming"
    assert not contacts["B"]["unreadMessages"] and contacts["B"]["preview"] == "other account"
    saved = read()
    assert len(saved["messages"]) == 15 and saved["draft"] == "kept draft"
    call("workspace.read", **mark, latestInsert=saved["latestInsert"])
    assert not call("workspace.snapshot", unreadOnly=True)["contacts"]
    assert len(device.commands("send")) == 1

    # Confirmations cannot survive a reconnect. Multiple in-flight echoes retain the strongest ACK.
    def reconnect():
        device.emit("reconnecting")
        available = lambda: call("send.available", account="A", peer=CONTACT)["available"]
        wait(available, lambda ready: not ready)
        device.emit("online")
        wait(available, bool)

    proof.update(lastId=saved["lastId"], expectedDraft="kept draft")
    stale = call("send.prepare", **proof)["operation"]
    reconnect()
    call("send.start", **proof, confirm=True, operation=stale, expect_error="已变化")
    op = call("send.prepare", **proof)["operation"]
    result = call("send.start", **proof, confirm=True, operation=op)
    key = wait(lambda: device.commands("send"), lambda rows: len(rows) == 2)[-1]["id"]
    for code in (3, 0):
        device.private("kept draft", key=key, outgoing=True, ack=code)
    device.emit("private-sent", id=key)
    wait_for_result(call, result, "sent")
    assert labels()["kept draft"] == "已读" and len(read()["messages"]) == 16

    # After dispatch, disconnecting cannot prove non-delivery. Keep the draft and block retries.
    call("workspace.draft", **target, text="check phone")
    proof.update(lastId=read()["lastId"], expectedDraft="check phone")
    op = call("send.prepare", **proof)["operation"]
    result = call("send.start", **proof, confirm=True, operation=op)
    key = wait(lambda: device.commands("send"), lambda rows: len(rows) == 3)[-1]["id"]
    reconnect()
    wait_for_result(call, result, "unknown")
    call("send.prepare", **proof, expect_error="阻止重复发送")
    assert read()["draft"] == "check phone" and len(device.commands("send")) == 3

    # A different message with identical words never resolves the unknown dispatch.
    device.private("check phone", key="OTHER-DEVICE", outgoing=True, ack=3)
    device.private("check phone", key=key, outgoing=True, ack=0)
    saved = wait(read, lambda r: len(r["messages"]) == 18)
    assert saved["messages"][-1]["delivery"] == "等待平台确认"
    ack(-1)
    ack(1)
    wait(read, lambda r: r["messages"][-1]["delivery"] == "平台报告失败")
    assert read()["deliveryWarning"] and read()["draft"] == "check phone"
    pending = read()["pendingReply"]
    ack(3)
    saved = wait(read, lambda r: r["messages"][-1]["delivery"] == "已读")
    assert not saved["deliveryWarning"] and not saved["draft"] and len(saved["messages"]) == 18
    assert len(device.commands("send")) == 3

    # The receipt cleared the old draft during the editor's debounce interval.
    def delayed(reply):
        return call("workspace.draft", **target, expectedDraft="check phone", pendingReply=reply, text="next reply")
    assert delayed(pending + 1)["draftConflict"]
    assert not delayed(pending).get("draftConflict") and read()["draft"] == "next reply"
    assert delayed(pending)["draftConflict"]
    call("workspace.draft", **target, expectedDraft="next reply", text="")

    # A body carrying the positive receipt can arrive after another window edits the draft.
    call("workspace.draft", **target, text="delayed text reply")
    proof.update(lastId=saved["lastId"], expectedDraft="delayed text reply")
    op = call("send.prepare", **proof)["operation"]
    result = call("send.start", **proof, confirm=True, operation=op)
    key = wait(lambda: device.commands("send"), lambda rows: len(rows) == 4)[-1]["id"]
    reconnect()
    wait_for_result(call, result, "unknown")
    call("workspace.draft", **target, expectedDraft="delayed text reply", text="a newer draft")
    assert read()["draft"] == "a newer draft"
    device.private("delayed text reply", key=key, outgoing=True, ack=2)
    saved = wait(read, lambda r: len(r["messages"]) == 19)
    assert not saved["deliveryWarning"] and saved["draft"] == "a newer draft"
    assert saved["messages"][-1]["delivery"] == "已送达" and len(device.commands("send")) == 4
    call("device.stop", ticket=ticket)


def groups(call, runtime):
    bind(call, "S", "support")
    device = Fixture(runtime)
    seat = open_seat(call, device, "S", "support", SELF, send=True)
    room = watch(call, seat, FIRST)
    proof = review(call, draft(call, room, "group text"))
    call("seat.send", **proof)
    assert wait(lambda: call("seat.poll", **proof), lambda row: row["phase"] != "sending")["phase"] == "sent"
    sent = device.commands("group-send")[0]
    key = sent["id"]
    call("seat.unwatch", **room)
    watch(call, seat, FIRST, room["id"])
    token = until(lambda: (value := device.watch().get(FIRST)) and value != sent["token"] and value)

    def ack(status, **changes):
        device.emit("desktop-ack", **(dict(id=key, jid=FIRST, token=token, outgoing=True, ack=status) | changes))

    def delivery():
        return call("assistant.room", **room)["messages"][0]["delivery"]

    ack(3, token=sent["token"])
    ack(3, jid=SECOND)
    ack(3, connectionId=str(uuid4()))
    ack(2)
    wait(delivery, lambda label: label == "已有成员收到")
    ack(3)
    ack(2)
    wait(delivery, lambda label: label == "已有成员已读")
    assert len(device.commands("group-send")) == 1
    call("device.stop", **seat)

    # WAHA's aggregate status still supersedes a partial member receipt.
    with Server() as server:
        server.messages["support", FIRST] = [
            dict(id=f"true_{FIRST}_{key}", body="group text", fromMe=True, to=FIRST,
                 timestamp=int(time()), ack=3, **{"from": server.me("support")})]
        seat = connect(call, server)
        rounds = settled(call, seat)["rounds"]
        watch(call, seat, FIRST, room["id"])
        assert settled(call, seat, rounds)["duplicate"] == 1
        assert delivery() == "已读"
        call("device.stop", **seat)


if __name__ == "__main__":
    pending_waha()
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home:
        pending(home, runtime)
        with TemporaryDirectory() as linked, workspace(linked, create=True) as call:
            private(call, runtime)
            groups(call, runtime)
            assert not call("device.list")["errors"]
    print("Private and anonymous group receipts passed, including early delivery, stale scopes and WAHA handoff.")
