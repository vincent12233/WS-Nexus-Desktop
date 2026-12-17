"""Lock a seat mid-send or mid-review. Only synthetic loopback and local pipe peers are used."""
from contextlib import closing
from tempfile import TemporaryDirectory
from unittest.mock import patch

import capture
from direct_groups import FAKE, Fixture, bind, open_seat, temporary_device
from group_sync import rejected
from locked_receive import lock, unlock
from rotation import Window
from seat_files import attachment, review
from seat_online import FIRST, VIP, Server, connect, draft, settled, wait, watch


def receive_only(owner, proof):
    unlock(owner)
    call = owner.call
    row, = call("device.list")["rows"]
    assert row["ticket"] != proof["ticket"] and row["watching"] == [proof["id"]]
    assert not row["send"] and not row["sendFiles"]
    rejected(lambda: call("seat.send", **proof), "授权")
    rejected(lambda: call("seat.send", **dict(proof, ticket=row["ticket"])), "只允许接收")
    return row["ticket"]


def check_waha(owner, reader, server):
    call = owner.call
    call("maintenance.account", operation="bind", code="S", role="support", binding="测试客服", scope="all")
    seat = connect(call, server, send_files=True)
    before = settled(call, seat)["rounds"]
    room = watch(call, seat, FIRST)
    settled(call, seat, before)
    draft(call, room, "保留原草稿")
    proof = review(call, room, attachment())
    # Stop the identity check just before the sole possible HTTP POST.
    server.pause = ("support", "identity")
    call("seat.send", **proof)
    try:
        assert server.blocked.wait(10)
        lock(owner, True)
        rejected(lambda: call("seat.send", **proof), "已锁定")
    finally:
        server.release.set()
    ticket = receive_only(owner, proof)
    assert call("seat.poll", **proof)["phase"] == "unknown"
    state = call("assistant.room", **room)
    assert state["draft"] == "保留原草稿" and state["needsFileReview"]

    server.incoming("support", FIRST, "锁定后仍接收")
    server.blocked.clear()
    server.release.clear()
    server.pause = ("support", FIRST)
    call("device.now", ticket=ticket)
    try:
        assert server.blocked.wait(10)
        lock(owner, True)
    finally:
        server.release.set()
    wait(lambda: reader("assistant.room", **room),
         lambda r: any(m["text"] == "锁定后仍接收" for m in r["messages"]))
    assert not server.posts


def check_direct(owner, reader, device):
    call = owner.call
    bind(call, "V", "vip")
    seat = open_seat(call, device, "V", "vip", VIP, send=True, send_files=True)
    room = watch(call, seat, FIRST)
    first = review(call, room, attachment())
    call("seat.send", **first)
    wait(lambda: call("seat.poll", **first), lambda r: r["phase"] == "sent")
    sent, = device.commands("group-send")
    assert device.commands("watch-groups")[-1]["sendFiles"]
    draft(call, room, "未发草稿")
    proof = review(call, room, attachment("第二份.txt", b"second"))
    lock(owner, True)
    rejected(lambda: call("seat.send", **proof), "已锁定")
    wait(lambda: device.commands("watch-groups")[-1], lambda row: not row["sendFiles"])
    assert device.watch() == {FIRST: sent["token"]}

    # The independent reader must see both commits while the owner is still locked.
    device.emit("desktop-ack", jid=FIRST, token=sent["token"], id=sent["id"], outgoing=True, ack=3)
    device.incoming(FIRST, "锁定期间的来信")
    state = wait(lambda: reader("assistant.room", **room),
                 lambda r: any(m["delivery"] == "已有成员已读" for m in r["messages"]) and
                 any(m["text"] == "锁定期间的来信" for m in r["messages"]))
    assert state["draft"] == "未发草稿"
    receive_only(owner, proof)
    assert call("seat.poll", **first)["phase"] == "sent"
    assert device.commands("group-send") == [sent]


if __name__ == "__main__":
    with TemporaryDirectory() as home, Server() as server, \
            closing(Window(home, True, capture.PASSWORD)) as owner, capture.workspace(home) as reader:
        check_waha(owner, reader, server)
    with temporary_device(FAKE) as runtime, patch("rotation.bridge", capture.bridge), \
            TemporaryDirectory() as home, closing(Window(home, True, capture.PASSWORD)) as owner, \
            capture.workspace(home) as reader:
        check_direct(owner, reader, Fixture(runtime))
    print("Lock cancelled a pending WAHA submission, revoked file approval and preserved live seat receipts.")
