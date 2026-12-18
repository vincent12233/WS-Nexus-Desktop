"""Scoped, on-demand device history in disposable desktop workspaces."""
from tempfile import TemporaryDirectory
from time import time
from uuid import uuid4

from capture import workspace, group_chat
from device import CONTACT, OTHER, SELF as MOBILE, grant, poll, rejected
from device_direct import temporary_device, until
from direct_groups import FAKE, Fixture, bind, open_seat
from group_sync import GRANT, SELF as MONITOR
from seat_online import (FIRST, SECOND, SELF, VIP, Server, connect as open_waha,
                         directory, draft, wait, watch)

AUTHOR = "12025550133@s.whatsapp.net"


class HistoryDevice(Fixture):
    def profile(self, phone, qr=False):
        return super().profile(phone, qr, desktop=True)

    def private(self, text, **overrides):
        row = dict(phone=CONTACT, body=text, key=uuid4().hex, at=int(time()), notify=True, outgoing=False)
        self.emit("private-text", **{**row, **overrides})

    def request(self, index=0):
        return wait(lambda: self.commands("desktop-history"), lambda commands: len(commands) > index)[index]

    def reply(self, request, messages, **overrides):
        data = {key: request[key] for key in ("connectionId", "request", "phone", "jid", "token") if key in request}
        texts = []
        for n, message in enumerate(messages):
            if isinstance(message, str):
                message = dict(id=uuid4().hex, at=request["anchor"]["at"]-len(messages)+n,
                               body=message, outgoing=False)
            if "jid" in data:
                message = dict(author="我" if message["outgoing"] else AUTHOR) | message
            texts.append(message)
        self.emit("desktop-history", **(data | dict(result="returned", texts=texts) | overrides))


def seed_private(call):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True)
    row = group_chat(call, name="测试联系人", phone=CONTACT, account="A")
    return dict(account="A", role="assistant", phone=CONTACT, threadId=row["threadId"],
                customerId=row["id"], version=row["version"])


def request(call, device, target):
    before = len(device.commands("desktop-history"))
    info = call("device.historyInfo", **target)
    assert info["anchor"] and info["anchorAt"]
    started = call("device.history", **target, anchor=info["anchor"], confirm=True)
    assert started["phase"] == "waiting"
    operation = dict(target, operation=started["operation"])
    command = device.request(before)
    assert call("device.historyPoll", **operation)["phase"] == "waiting"
    return operation, command


def finish(call, operation, more=False):
    result = wait(lambda: call("device.historyPoll", **operation, continueHistory=more),
                  lambda row: row["phase"] != "waiting")
    assert result["phase"] == "done"
    return result


def invalid(call, action, target, **changes):
    rejected(lambda: call("device.history"+action, **(target | changes)), "会话|确认|授权|核对|连接|失效|变化|结束|补收")


def check_private(call, runtime):
    target = seed_private(call)
    device = HistoryDevice(runtime).profile(MOBILE)
    scope = dict(scope="single", peer=CONTACT)
    ticket = call("device.probe", **grant(call), **scope, me=MOBILE, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, **scope, confirm=True, background=True)
    target["ticket"] = ticket
    until(lambda: device.commands("add"))

    def read():
        return call("workspace.thread", **target)

    def contact():
        return call("workspace.snapshot", threadId=target["threadId"])["contacts"][0]

    info = call("device.historyInfo", **target)
    assert not info["anchor"] and not info["anchorAt"]
    at = int(time())
    device.private("最新", key="LIVE", at=at)
    live = wait(contact, lambda row: row["unreadMessages"] == 1)
    assert live["preview"] == "最新"
    call("workspace.draft", **target, text="保留我的草稿")
    original = call("device.historyInfo", **target)["anchor"]
    invalid(call, "", target, anchor=original)
    invalid(call, "", target, anchor="wrong", confirm=True)
    for bad in (dict(role="vip"), dict(phone=OTHER), dict(account="B"), dict(version=2),
                dict(threadId=99), dict(customerId=99)):
        invalid(call, "Info", target, **bad)
    assert not device.commands("desktop-history")

    # A late response for a cancelled request must not count for the new request.
    old, cancelled = request(call, device, target)
    invalid(call, "", target, anchor=original, confirm=True)
    invalid(call, "Cancel", old, operation=uuid4().hex)
    call("device.historyCancel", **old)
    assert until(lambda: device.commands("desktop-history-cancel"))[0]["request"] == cancelled["request"]
    invalid(call, "Poll", old)
    operation, command = request(call, device, target)
    invalid(call, "Poll", old)
    assert command["phone"] == CONTACT and command["request"] != cancelled["request"]
    anchor = command["anchor"]
    assert (anchor["key"], anchor["at"], anchor["outgoing"]) == ("LIVE", at, False)
    device.reply(cancelled, ["已取消"])
    device.reply(command, ["其他联系人"], phone=OTHER)
    device.reply(command, ["失效连接"], connectionId=str(uuid4()))
    earlier = dict(id="BEFORE", at=at-90, outgoing=True, ack=3, body="更早的回复")
    device.reply(command, [
        dict(id="LIVE", at=at, outgoing=False, body="最新"),
        dict(id="AFTER", at=at+1, outgoing=False, body="晚于所选时间"),
        dict(id="SECOND", at=at, outgoing=False, body="同秒旧消息"),
        earlier,
    ])
    result = finish(call, operation, more=True)
    assert result["nextAnchor"] == call("device.historyInfo", **target)["anchor"] != original
    assert (result["added"], result["duplicate"], result["skipped"]) == (2, 1, 1), result
    batch, = call("automation.batches", account="A", search="补收", current=True)["rows"]
    assert (batch["received"], batch["applied"], batch["skipped"]) == (4, 2, 2)
    assert (batch["started"], batch["ended"]) == (result["from"], result["through"])
    state = read()
    assert state["draft"] == "保留我的草稿"
    messages = state["messages"]
    assert [row["text"] for row in messages] == ["更早的回复", "同秒旧消息", "最新"]
    assert messages[0]["outgoing"] and messages[0]["id"] == result["firstId"] and messages[0]["delivery"] == "已读"
    current = contact()
    assert current["lastId"] == live["lastId"] and current["preview"] == "最新" and current["unreadMessages"] == 1
    invalid(call, "", target, anchor=original, confirm=True)

    # A repeated boundary is quiet.
    operation, command = request(call, device, target)
    assert command["anchor"]["key"] == "BEFORE" and command["anchor"]["outgoing"]
    device.reply(command, [earlier])
    result = finish(call, operation, more=True)
    assert not result["nextAnchor"]
    assert result["duplicate"] == 1 and result["firstId"] == result["added"] == 0
    for response, reason, count in (("timeout", "及时", 1), ("unavailable", "授权", 1), ("returned", "范围", 51)):
        operation, command = request(call, device, target)
        device.reply(command, ["错误包"] * count, result=response)
        rejected(lambda: finish(call, operation), reason)
        assert read()["messages"] == messages

    # The live notification after the reply is an ordering barrier. The page
    # has reached the Bridge but cannot be saved without a foreground poll.
    operation, command = request(call, device, target)
    device.reply(command, ["已到达但未确认"])
    device.private("接收仍在运行", at=at+2)
    wait(contact, lambda row: row["unreadMessages"] == 2)
    assert call("device.historyCancel", **operation)["phase"] == "cancelled"
    invalid(call, "Poll", operation)
    messages = read()["messages"]
    assert len(messages) == 4 and messages[-1]["text"] == "接收仍在运行"
    # Whole pages may share the same timestamp. Continue from the new key, not the second.
    operation, command = request(call, device, target)
    burst = [dict(id=f"BURST{i}", at=command["anchor"]["at"], body=f"同秒历史 {i}", outgoing=False)
             for i in range(50)]
    device.reply(command, burst)
    page = finish(call, operation, more=True)
    assert page["added"] == 50 and page["nextAnchor"] == call("device.historyInfo", **target)["anchor"] != ""
    operation, command = request(call, device, target)
    assert command["anchor"]["key"] == burst[-1]["id"]
    device.reply(command, burst)
    replay = finish(call, operation, more=True)
    assert replay["duplicate"] == 50 and not replay["nextAnchor"]
    assert contact()["unreadMessages"] == 2 and read()["draft"] == "保留我的草稿"
    messages = read()["messages"]
    operation, command = request(call, device, target)
    device.reply(command, ["改档前的旧任务"])
    call("workspace.save", id=target["customerId"], version=target["version"], name="已改名", phone=CONTACT, account="A")
    invalid(call, "Poll", operation)
    assert read()["messages"] == messages
    call("device.stop", ticket=ticket)


def check_history_filing(call, runtime, enabled):
    target = seed_private(call)
    device = HistoryDevice(runtime).profile(MOBILE)
    scope = dict(scope="single", peer=CONTACT)
    ticket = call("device.probe", **grant(call), **scope, me=MOBILE, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, **scope, confirm=True, background=True, suggestFill=enabled)
    target["ticket"] = ticket
    until(lambda: device.commands("add"))
    # The phone returns the question only after its answer has arrived live.
    at = int(time())
    device.private("教师", at=at)
    wait(lambda: call("workspace.thread", **target), lambda row: len(row["messages"]) == 1)
    assert not call("assistant.facts")["total"]
    question = dict(id="QUESTION", at=at-30, outgoing=True, body="您的职业是什么？")
    for expected in (1, 0):
        operation, command = request(call, device, target)
        device.reply(command, [question])
        assert finish(call, operation)["added"] == expected
        facts = call("assistant.facts")["rows"]
        assert len(facts) == int(enabled)
        if enabled:
            fact, = facts
            assert fact["threadId"] == target["threadId"] and fact["customerId"] == target["customerId"]
            assert fact["suggestion"] == "教师" and fact["question"] == question["body"] and not fact["job"]
    call("device.stop", ticket=ticket)


def check_early_receipts(call, runtime):
    from private_changes import start
    target, device, ticket = start(call, runtime)
    target["ticket"] = ticket
    read = lambda: call("workspace.thread", **target)["messages"]
    at = int(time())
    device.private("现有回复", key="SENT", at=at, outgoing=True, ack=1)
    wait(read, lambda rows: len(rows) == 1)
    # A receipt for the saved reply confirms the preceding reports have reached the buffer.
    for peer, key, ack in [(CONTACT, "HIST", 3), (OTHER, "HIST", 4), (CONTACT, "HIST", 1), (CONTACT, "SENT", 2)]:
        device.emit("desktop-ack", phone=peer, outgoing=True, id=key, ack=ack)
    previous = wait(read, lambda rows: rows[0]["delivery"] == "已送达")
    historical = dict(id="HIST", at=at-60, body="补收的回复", outgoing=True, ack=2)

    # A pending operation rejected while excluded must not revive after authorization returns.
    old, command = request(call, device, target)
    call("maintenance.exclude", phone=CONTACT, reason="等待期间排除")
    invalid(call, "Poll", old)
    call("maintenance.exclude", phone=CONTACT, remove=True)
    device.reply(command, [historical])
    invalid(call, "Poll", old)
    assert read() == previous

    # A later conflict rolls back the whole page. The retry still needs the earlier read receipt.
    operation, command = request(call, device, target)
    device.reply(command, [historical, dict(id="SENT", at=at, outgoing=True, body="冲突内容")])
    rejected(lambda: finish(call, operation), "编号|核对|冲突")
    assert read() == previous
    operation, command = request(call, device, target)
    device.reply(command, [historical])
    assert finish(call, operation)["added"] == 1
    first, last = read()
    assert first["text"] == historical["body"] and first["delivery"] == "已读" and last == previous[0], first
    call("device.stop", ticket=ticket)


def check_seats(call, runtime):
    bind(call, "S", "support")
    device = HistoryDevice(runtime)
    seat = open_seat(call, device, "S", "support", SELF)
    room = watch(call, seat, FIRST)
    other = watch(call, seat, SECOND)
    assert not call("device.historyInfo", **room)["anchor"]
    device.incoming(FIRST, "本群新消息", id="ROOM")
    live = wait(lambda: call("assistant.room", **room), lambda row: row["unread"] == 1)
    draft(call, room, "群草稿")
    invalid(call, "Info", room, jid=SECOND)
    invalid(call, "Info", room, id=other["id"])
    original = call("device.historyInfo", **room)["anchor"]
    pending, command = request(call, device, room)
    assert command["anchor"]["key"] == "ROOM" and command["anchor"]["author"] == AUTHOR
    call("seat.unwatch", **room)
    assert watch(call, seat, FIRST, room["id"]) == room
    until(lambda: device.watch().get(FIRST) not in (None, command["token"]))
    device.reply(command, ["停收前"])
    invalid(call, "Poll", pending)
    invalid(call, "", room, anchor=original, confirm=True)
    before = call("device.historyInfo", **room)["anchor"]
    pending, old = request(call, device, room)
    device.emit("reconnecting")
    wait(lambda: call("device.poll", **seat), lambda r: r["phase"] == "reconnecting")
    device.emit("online")
    directory(call, seat)
    invalid(call, "Poll", pending)
    invalid(call, "", room, anchor=before, confirm=True)
    operation, command = request(call, device, room)
    device.reply(old, ["旧连接"])
    device.reply(command, ["已撤销选择"], token=old["token"])
    device.reply(command, ["同名另一群"], jid=SECOND)
    same_second = dict(id="SAME", at=command["anchor"]["at"], outgoing=False, body="同一秒的旧群聊")
    device.reply(command, [f"历史 {index}" for index in range(49)] + [same_second])
    done = finish(call, operation, more=True)
    assert done["nextAnchor"] == call("device.historyInfo", **room)["anchor"] != before
    assert done["added"] == 50 and done["from"] < done["through"]
    first = call("assistant.room", **room, anchor=done["firstId"])
    assert first["offset"] == 50 and first["messages"][0]["text"] == "历史 0"
    assert first["draft"] == "群草稿" and first["unread"] == 1
    assert call("assistant.room", **room, unreadOnly=True)["messages"] == live["messages"]
    latest, = call("assistant.rooms", **seat, query=FIRST)["rooms"]
    assert latest["preview"] == "本群新消息" and latest["unread"] == 1
    assert not call("assistant.room", **other)["messages"]
    batch, = call("assistant.seatHistory", **room, op="batches")["rows"]
    assert batch["added"] == 50 and batch["source"] == "手机补收"
    assert (batch["first"], batch["last"]) == (done["from"], done["through"])
    assert not call("assistant.seatHistory", **other, op="batches")["rows"]
    ledger, = call("automation.batches", account="S", channel="support", current=True)["rows"]
    assert ledger["id"] == batch["id"] and ledger["applied"] == 50
    assert not call("automation.batches", account="S", channel="waha")["rows"]
    operation, command = request(call, device, room)
    anchor = command["anchor"]
    device.reply(command, [dict(id=anchor["key"], at=anchor["at"], body="历史 0", outgoing=False)])
    replay = finish(call, operation, more=True)
    assert not replay["nextAnchor"]
    assert replay["duplicate"] == 1 and replay["added"] == 0
    assert call("assistant.seatHistory", **room, op="batches")["rows"] == [batch]
    # A regrant between committed pages invalidates the continuation even with identical messages.
    call("seat.unwatch", **room)
    assert watch(call, seat, FIRST, room["id"]) == room
    until(lambda: device.watch().get(FIRST) not in (None, command["token"]))
    invalid(call, "", room, anchor=done["nextAnchor"], confirm=True)
    call("device.stop", **seat)
    with Server() as server:
        waha = open_waha(call, server, send=False)
        invalid(call, "Info", watch(call, waha, FIRST, room["id"]))
        call("device.stop", **waha)

    # The VIP seat can be a member of the very same group. Neither its
    # permission to receive nor its message IDs can be borrowed by support.
    bind(call, "V", "vip")
    vip = open_seat(call, device, "V", "vip", VIP)
    separate = watch(call, vip, FIRST)
    device.incoming(FIRST, "VIP 群消息", id="ROOM", author="9988@lid")
    wait(lambda: call("assistant.room", **separate), lambda row: row["unread"] == 1)
    invalid(call, "Info", separate, id=room["id"])
    pending, command = request(call, device, separate)
    assert command["anchor"]["author"] == "9988@lid"
    device.emit("archive-wait")
    wait(lambda: call("device.poll", **vip), lambda row: row["archiveWaiting"])
    device.emit("archive-ready")
    wait(lambda: call("device.poll", **vip), lambda row: not row["archiveWaiting"])
    invalid(call, "Poll", pending)
    operation, command = request(call, device, separate)
    device.reply(command, [dict(same_second, body="仅此账号", at=command["anchor"]["at"]-1)])
    first = finish(call, operation, more=True)
    assert first["added"] == 1 and first["nextAnchor"]
    started = call("device.history", **separate, anchor=first["nextAnchor"], confirm=True)
    command = device.request(2)
    assert command["anchor"]["key"] == same_second["id"]
    device.reply(command, [dict(same_second, id="NEXT", body="同秒边界", at=command["anchor"]["at"])])
    second = finish(call, dict(separate, operation=started["operation"]), more=True)
    assert second["added"] == 1 and not second["nextAnchor"]
    assert call("automation.batches", account="V", channel="vip")["total"] == 2
    assert call("assistant.seatHistory", **room, op="batches")["rows"] == [batch]
    call("device.stop", **vip)


def check_monitor(call, runtime):
    bind(call, "", "monitor")
    device = HistoryDevice(runtime).profile(MONITOR)
    ticket = call("groupSync.probe", **GRANT, consent=True, transport="device", me=MONITOR)["ticket"]
    wait(lambda: call("groupSync.poll", ticket=ticket), lambda row: row["phase"] == "ready")
    call("groupSync.start", ticket=ticket, phone=MONITOR, confirm=True, interval=15,
         background=True, confirmBackground=True)
    invalid(call, "Info", dict(account="", role="monitor", ticket=ticket, id=1, jid=FIRST))
    assert not device.commands("desktop-history")
    call("groupSync.stop", ticket=ticket)


def main():
    from DirectGroups.history_ui import check as check_ui
    with temporary_device(FAKE) as runtime:
        with TemporaryDirectory() as home, workspace(home, create=True) as call:
            check_private(call, runtime)
            check_seats(call, runtime)
            check_monitor(call, runtime)
            assert not call("device.list")["errors"]
        with TemporaryDirectory() as home, workspace(home, create=True) as call:
            check_early_receipts(call, runtime)
        for enabled in (True, False):
            with TemporaryDirectory() as home, workspace(home, create=True) as call:
                check_history_filing(call, runtime, enabled)
        check_ui(runtime)
    print("On-demand device history, authorization, cancellation, isolation, pagination and desktop controls passed.")


if __name__ == "__main__":
    main()
