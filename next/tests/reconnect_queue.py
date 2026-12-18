"""Check packets accepted just before a direct-device disconnect with an isolated SQLCipher store."""
from tempfile import TemporaryDirectory
from time import time

from capture import group_customer, workspace
from device import CONTACT, OTHER, SELF, grant, poll
from device_direct import temporary_device, until
from device_history import HistoryDevice, seed_private
from direct_groups import FAKE
from seat_online import wait


# Write the final packets and disconnect in one turn, before the desktop's next poll.
BURST = FAKE.replace("    emit(state,fields)", """
    if(state==='burst'){
        process.stdout.cork()
        for(const {state,...payload} of fields.rows)emit(state,payload)
        process.stdout.uncork()
    }else emit(state,fields)""")


def check(call, runtime):
    target = seed_private(call)
    group_customer(call, "移出范围", OTHER)
    device = HistoryDevice(runtime).profile(SELF)
    ticket = call("device.probe", **grant(call), scope="customers", me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, scope="customers", confirm=True, background=True)
    first = until(lambda: device.commands("sync-settings"))[0]
    assert set(first["known"]) == {CONTACT, OTHER}
    device.emit("archive-ready")
    at = int(time()) - 60

    def text(key, delta=0, **fields):
        return dict(phone=CONTACT, key=key, body=key, at=at+delta, outgoing=False) | fields

    def messages():
        return {m["text"]: m["delivery"] for m in call("workspace.thread", **target)["messages"]}

    def latest():
        return next(c for c in call("workspace.snapshot")["contacts"] if c["phone"] == CONTACT)

    reply = text("reply", outgoing=True, ack=1)
    device.emit("private-text", **reply, notify=True)
    wait(messages, lambda rows: rows.get("reply") == "服务器已接收")
    original = latest()["lastId"]
    receipt = dict(phone=CONTACT, id="reply", outgoing=True)
    device.emit("burst", rows=[
        dict(state="private-text", **text("live", -1), notify=True),
        dict(state="private-batch", texts=[text("history", -2), text("excluded", -3, phone=OTHER)]),
        dict(state="desktop-ack", **receipt, ack=3),
        dict(state="reconnecting")])
    wait(lambda: call("device.poll", ticket=ticket), lambda row: row["phase"] == "reconnecting")
    call("maintenance.exclude", phone=OTHER[1:], reason="移出范围")
    device.emit("online")
    renewed = until(lambda: device.commands("sync-settings")[1:])[0]
    old = first["connectionId"]
    assert renewed["connectionId"] != old
    device.emit("archive-ready")
    device.private("stale", connectionId=old)
    device.emit("desktop-ack", **receipt, ack=4, connectionId=old)
    device.emit("private-batch", texts=[text("resumed", -4)])
    rows = wait(messages, lambda values: "resumed" in values)
    assert set(rows) == {"reply", "live", "history", "resumed"}, rows
    wait(messages, lambda values: values["reply"] == "已读")
    assert call("assistant.pending", account="A", all=True)["total"] == 4

    # chat-history.mjs emits tied messages oldest first. Only a truly newer tail may move the preview.
    earlier = text("earlier")
    device.emit("private-batch", texts=[earlier, reply, text("older", -5)])
    wait(messages, lambda values: "earlier" in values)
    current = latest()
    assert current["lastId"] == original and current["preview"] == "reply", current
    assert current["outgoing"] and current["delivery"] == "已读"
    device.emit("private-batch", texts=[earlier, reply, text("newest")])
    wait(messages, lambda values: "newest" in values)
    current = latest()
    assert current["preview"] == "newest" and not current["outgoing"], current
    assert not call("device.list")["errors"]
    call("device.stop", ticket=ticket)


def disconnected_inbox(call, runtime):
    from device_archive_limited import connect, progress
    device, ticket, first = connect(call, runtime)
    at = int(time()) - 60
    live = dict(phone=CONTACT, key="LIVE", body="live", at=at, outgoing=False, notify=True)
    history = dict(live, key="OLD", body="history", archived=True, at=at-10)
    device.emit("burst", rows=[
        dict(state="archive-ready"),
        dict(state="private-directory", chats=[dict(phone=OTHER, at=at)]),
        dict(state="private-text", **live),
        dict(state="private-batch", texts=[history]),
        dict(state="reconnecting"),
        dict(state="private-text", **dict(live, key="STALE"))])
    # Do not reconnect until the verified packets have actually reached disk.
    row = wait(lambda: progress(call), lambda r: r["phase"] == "reconnecting" and r["added"] == 2)
    assert row["liveReceived"] == row["historyReceived"] == row["directoryCount"] == 1
    assert not call("send.available", account="A", peer=CONTACT)["available"]
    assert call("workspace.snapshot")["customerCount"] == 0
    assert call("workspace.snapshot")["directoryOnlyCount"] == 1
    device.emit("online")
    renewed = until(lambda: device.commands("sync-settings")[1:])[0]
    assert renewed["connectionId"] != first["connectionId"]
    device.emit("archive-ready")
    device.emit("private-batch", texts=[history, live, dict(live, key="NEXT", body="next")])
    row = wait(lambda: progress(call), lambda r: r["added"] == 3)
    assert row["duplicate"] == 2 and row["historyReceived"] == 2 and row["liveReceived"] == 1
    messages = call("assistant.pending", account="A", phone=CONTACT)
    assert sorted(m["body"] for m in messages["rows"]) == ["history", "live", "next"]
    assert not device.commands("send")
    call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with temporary_device(BURST) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        disconnected_inbox(call, runtime)
    with temporary_device(BURST) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call, runtime)
    print("Direct reconnect queue, expired connections, excluded customer and same-second preview passed.")
