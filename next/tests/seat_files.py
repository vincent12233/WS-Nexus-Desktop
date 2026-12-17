"""Confirmed group file sends to a synthetic local service and a fake device process only."""
from base64 import b64encode
from hashlib import sha256
from tempfile import TemporaryDirectory
from capture import workspace
from direct_groups import Fixture, FAKE, bind, open_seat, temporary_device
from seat_online import FIRST, SECOND, VIP, Server, connect, draft, settled, wait, watch


def attachment(name="附件.txt", content=b"synthetic"):
    return dict(filename=name, data=b64encode(content).decode())


def samples():
    return [(attachment(), "document"), (attachment("图.JPEG", b"\xff\xd8\xfftest"), "image"),
            (attachment("讲解.mp3", b"ID3test"), "document"), (attachment("演示.mp4", b"\0\0\0\x18ftypisom"), "video")]


def review(call, room, file, pending=False, original_caption=""):
    page = call("assistant.room", **room)
    proof = dict(room, expectedDraft=page["draft"], through=page["through"], file=file)
    preview = call("seat.prepare", **proof)
    assert bool(preview["unconfirmedAt"]) == pending
    if pending:
        assert preview["originalFilename"] == "附件.txt"
    assert preview["filename"] == file["filename"] and "data" not in preview
    assert preview["text"] == (original_caption if pending else file.get("caption",""))
    assert len(preview["sha256"]) == 64 and preview["size"] > 0
    return dict(proof, operation=preview["operation"], confirm=True)


def submit(call, proof, expected="sent"):
    call("seat.send", **proof)
    receipt = wait(lambda: call("seat.poll", **{k:proof[k] for k in ("role","account","operation")}),
                   lambda r: r["phase"] != "sending")
    assert receipt["phase"] == expected, receipt
    call("seat.send", **proof, expect_error="授权")
    cleared = expected == "sent" and proof["file"].get("caption")
    assert call("assistant.room", **proof)["draft"] == ("" if cleared else proof["expectedDraft"])


def waha(home, server):
    file = attachment()
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", code="S", role="support", binding="测试客服", scope="all")
        seat = connect(call, server)
        room = watch(call, seat, FIRST)
        proof = draft(call, room, "这段文字不发送")
        call("seat.prepare", **proof, file=file, expect_error="逐条发送附件")
        call("device.stop", **seat)
        seat = connect(call, server, send_files=True)
        previous = settled(call, seat)["rounds"]
        # Inserting before the second page repeats the first message at the next offset.
        server.shift_once = ("support", FIRST, 1)
        room = watch(call, seat, FIRST, room["id"])
        settled(call, seat, previous)
        state = call("assistant.room", **room)
        assert [r["text"] for r in state["messages"]] == ["客服群来信","翻页中到达"]
        assert call("device.list")["rows"][0]["sendFiles"]
        proof = draft(call, room, "这段文字不发送")
        call("seat.prepare", **proof, file=attachment("bad.exe"), expect_error="类型")
        call("seat.prepare", **proof, file=attachment("bad.pdf"), expect_error="类型")
        call("seat.prepare", **proof, file=attachment(content=b""), expect_error="非空")
        call("seat.prepare", **proof, file=dict(file, data="%%%"), expect_error="损坏")
        call("seat.prepare", **dict(proof, jid=SECOND), file=file, expect_error="授权")
        preview = call("seat.prepare", **proof, file=file)
        assert preview["sha256"] == sha256(b"synthetic").hexdigest().upper()
        for changed in (attachment("改名.txt"), attachment(content=b"different"), None):
            approved = review(call, room, file)
            call("seat.send", **dict(approved, file=changed), expect_error="重新核对")
        assert not server.posts
        for item in (file, attachment("图.JPEG", b"\xff\xd8\xfftest"), attachment("语音.mp3", b"ID3test")):
            submit(call, review(call, room, item))
            post = server.posts[-1]
            assert post["chatId"] == FIRST and post["session"] == "support"
            assert post["file"]["data"] == item["data"] and post["file"]["filename"] == item["filename"]
            assert "这段文字不发送" not in str(post)
        previous = settled(call, seat)["rounds"]
        for remote in server.messages["support", FIRST]:
            if remote.get("hasMedia"):
                remote["body"] = "不要保存的附件说明"
        call("device.now", **seat)
        settled(call, seat, previous)
        page = call("assistant.room", **room)
        assert "不要保存" not in str(page)
        assert all(m["delivery"] == "已读" for m in page["messages"] if m["outgoing"])
        assert [m["text"] for m in page["messages"] if m["outgoing"]] == ["[附件] 附件.txt","[附件] 图.JPEG","[附件] 语音.mp3"]
        assert "synthetic" not in str(page) and file["data"] not in str(page)
        server.mode = "reject"
        submit(call, review(call, room, file), "failed")
        server.mode = "text-receipt"
        submit(call, review(call, room, file), "unknown")
        call("seat.resolve", **review(call, room, file, True), verified="failed")
        assert call("assistant.room", **room)["messages"] == page["messages"]
        server.mode = "unknown"
        submit(call, review(call, room, file), "unknown")
        state = call("assistant.room", **room)
        assert state["needsFileReview"] and "附件.txt" in state["deliveryWarning"]
        assert len(server.posts) == 6
    with workspace(home) as call:
        seat = connect(call, server, send_files=True)
        previous = settled(call, seat)["rounds"]
        room = watch(call, seat, FIRST, room["id"])
        settled(call, seat, previous)
        assert "附件.txt" in call("assistant.room", **room)["deliveryWarning"]
        draft(call, room, "新草稿")
        # Both the unknown result and duplicate block survive a restart and file rename.
        call("seat.send", **review(call, room, attachment("同内容.txt"), True), expect_error="阻止重发")
        verified = review(call, room, attachment("同内容.txt"), True)
        call("seat.resolve", **verified, verified="sent")
        call("seat.resolve", **verified, verified="sent", expect_error="授权")
        state = call("assistant.room", **room)
        assert state["draft"] == "新草稿" and not state["needsReview"] and len(server.posts) == 6
        checked, = [m for m in state["messages"] if m["delivery"] == "手机核对，非平台回执"]
        assert checked["outgoing"] and checked["text"] == "[附件] 附件.txt"
        assert "同内容.txt" not in str(state) and file["data"] not in str(state)
        server.mode = "ok"
        before = len(server.posts)
        proof = draft(call, room, "原文")
        call("seat.prepare", **proof, file=dict(file, caption="改写"), expect_error="草稿")
        long = "长" * 1025
        call("seat.prepare", **draft(call, room, long), file=dict(file, caption=long), expect_error="1024")
        caption = "说明\n" + "文" * 1021
        draft(call, room, caption)
        approved = review(call, room, dict(file, caption=caption))
        call("seat.send", **dict(approved, file=file), expect_error="重新核对")
        assert len(server.posts) == before
        for item, _ in samples():
            draft(call, room, caption)
            submit(call, review(call, room, dict(item, caption=caption)))
            assert server.posts[-1]["caption"] == caption and server.posts[-1]["file"]["data"] == item["data"]
            latest = call("assistant.room", **room)["messages"][-1]
            assert latest["text"] == "[附件] " + item["filename"] + "\n" + caption
        assert len(server.posts) == before + len(samples())
        server.mode = "wrong-caption"
        draft(call, room, "原附件说明")
        submit(call, review(call, room, dict(file, caption="原附件说明")), "unknown")
        assert "附件.txt」" in call("assistant.room", **room)["deliveryWarning"]
        before = len(server.posts)
        draft(call, room, "这条是新回复")
        renamed = dict(file, filename="同内容.txt", caption="这条是新回复")
        call("seat.send", **review(call, room, renamed, True, "原附件说明"), expect_error="阻止重发")
        call("seat.resolve", **review(call, room, file, True, "原附件说明"), verified="sent")
        state = call("assistant.room", **room)
        assert state["draft"] == "这条是新回复" and len(server.posts) == before and not state["needsReview"]
        assert state["messages"][-1]["text"] == "[附件] 附件.txt\n原附件说明"
        assert call("registry.list")["total"] == call("customers.list")["total"] == 0


def direct(call, device):
    bind(call, "V", "vip")
    seat = open_seat(call, device, "V", "vip", VIP, send=True, send_files=True)
    room = watch(call, seat, FIRST)
    draft(call, room, "保留草稿")
    file = attachment()
    submit(call, review(call, room, file))
    assert device.commands("watch-groups")[-1]["sendFiles"]
    item, = device.commands("group-send")
    assert item["jid"] == FIRST and item["token"] == device.watch()[FIRST] and not item["text"]
    assert item["file"] == dict(kind="document", data=file["data"], mime="text/plain", name=file["filename"])
    assert call("assistant.room", **room)["messages"][-1]["text"] == "[附件] 附件.txt"
    for file, kind in samples():
        caption = "一起发送\n" + file["filename"]
        draft(call, room, caption)
        submit(call, review(call, room, dict(file, caption=caption)))
        command = device.commands("group-send")[-1]
        assert command["text"] == caption and command["file"]["kind"] == kind
        assert call("assistant.room", **room)["messages"][-1]["text"] == "[附件] " + file["filename"] + "\n" + caption
    assert len(device.commands("group-send")) == 1 + len(samples())


if __name__ == "__main__":
    with TemporaryDirectory() as home, Server() as server:
        waha(home, server)
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        direct(call, Fixture(runtime))
    print("Seat attachment grants, exact approvals, duplicate prevention after restart, receipts and draft retention passed")
