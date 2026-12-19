"""Pending reply reminders on independent simulated devices and a temporary encrypted workspace."""
from tempfile import TemporaryDirectory
from time import time

from capture import group_customer, workspace
from device import CONTACT, OTHER, SELF, grant, poll
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from private_changes import change
from seat_online import wait


def check(call, runtime):
    bindings = []
    devices = []
    for code, owner in (("A", SELF), ("B", OTHER)):
        bind(call, code, "assistant")
        call("assistant.authorize", account=code, archive=True)
        device = HistoryDevice(runtime).profile(owner)
        ticket = call("device.probe", **grant(call, code), scope="all", me=owner, consent=True)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("device.start", ticket=ticket, scope="all", background=True, confirm=True)
        until(lambda: device.commands("sync-settings"))
        device.emit("archive-ready")
        bindings.append(dict(account=code, owner=owner, generation=1))
        devices.append(device)
    a, b = devices
    now = int(time())

    def queue(scope=bindings, **args):
        return call("assistant.replyQueue", bindings=scope, details=True, **args)

    def count(n):
        return wait(queue, lambda q: q["total"] == n)["rows"]

    def locate(item):
        return queue(**{k: item[k] for k in ("account", "phone", "lastPendingId")})["rows"]

    # Out-of-order history and a later follow-up cannot reset the waiting time.
    a.private("first A", key="SAME", at=now-1800)
    a.private("second A", key="SECOND", at=now-120)
    a.private("previous reply", key="PAST", at=now-2000, outgoing=True)
    b.private("first B", key="SAME", at=now-400)
    a.private("old", at=now-25*3600, phone="+12025550987")
    a.emit("private-directory", chats=[dict(phone="+12025550988", at=now)])
    rows = wait(queue, lambda q: q["total"] == 2 and q["rows"][0]["messages"] == 2)["rows"]
    assert [r["account"] for r in rows] == ["A", "B"]
    assert 30 <= rows[0]["minutes"] < 32 and all(not r["threadId"] for r in rows)
    assert "first A" not in str(rows) and "second A" not in str(rows)
    assert call("workspace.snapshot")["customerCount"] == 0
    assert not call("assistant.replyQueue", bindings=bindings)["rows"]
    filtered = queue(account="A")
    assert filtered["total"] == 1 and len(filtered["counts"]) == 2 and filtered["rows"][0]["account"] == "A"
    assert not queue([])["total"]
    assert queue(bindings + bindings)["total"] == 2
    assert not queue([bindings[0] | dict(knownOnly=True)])["total"]
    assert not queue([bindings[0] | dict(peer=OTHER)])["total"]
    assert queue([bindings[0] | dict(peer=CONTACT)])["total"] == 1
    for change_to in (dict(generation=2), dict(owner=OTHER), dict(account="unknown")):
        assert not queue([bindings[0] | change_to])["total"]

    # Neither a read nor drafting is a reply. Migration preserves the reminder
    # and resolves even a click that raced customer creation.
    pending = call("assistant.pending", account="A", phone=CONTACT)
    call("assistant.waitingRead", account="A", phone=CONTACT, generation=1, latestPendingId=pending["latestPendingId"])
    call("assistant.waitingDraft", account="A", phone=CONTACT, generation=1,
         expectedDraft="", expectedFile="", text="未发送的草稿")
    assert locate(rows[0]) and not locate(rows[0])[0]["threadId"]
    group_customer(call, "同一客户", CONTACT)
    left, right = count(2)
    assert left["threadId"] != right["threadId"] and left["name"] == right["name"] == "同一客户"
    assert locate(rows[0])[0]["threadId"] == left["threadId"]
    assert call("workspace.thread", threadId=left["threadId"])["draft"] == "未发送的草稿"
    a.private("reply", key="OUT", outgoing=True, ack=0, at=now-60)
    wait(lambda: call("workspace.thread", threadId=left["threadId"]), lambda s: s["messages"][-1]["text"] == "reply")
    def linked_count(account):
        return call("workspace.snapshot", account=account, replyOnly=True, contactsOnly=True)["total"]

    assert locate(left)[0]["delivery"] == "unconfirmed"
    assert linked_count("A") == 1
    a.emit("desktop-ack", id="OUT", phone=CONTACT, outgoing=True, ack=-1)
    wait(lambda: call("workspace.thread", threadId=left["threadId"]),
         lambda s: s["messages"][-1]["delivery"] == "平台报告失败")
    assert locate(left)[0]["delivery"] == "failed"
    assert linked_count("A") == 1
    a.emit("desktop-ack", id="OUT", phone=CONTACT, outgoing=True, ack=2)
    assert count(1)[0]["account"] == "B"
    assert not locate(left)
    assert linked_count("A") == 0 and linked_count("B") == 1
    change(b, "SAME")
    count(0)
    assert linked_count("B") == 0

    # A newer message invalidates an old click. Outgoing echoes affect only
    # their own assistant. No CRM record is added by the new conversation.
    other = "+12025550777"
    a.private("new", phone=other, key="NEW", at=now-20)
    old, = count(1)
    a.private("newer", phone=other, key="LATER", at=now-15)
    wait(queue, lambda q: q["rows"][0]["messages"] == 2)
    assert not locate(old)
    change(a, "LATER", phone=other)
    wait(queue, lambda q: q["rows"][0]["messages"] == 1)
    assert call("assistant.coverage", kind="inbox", account="A", query=other, replyOnly=True)["total"] == 1
    call("maintenance.exclude", phone=other[1:])
    assert not queue()["total"]
    call("maintenance.exclude", phone=other[1:], remove=True)
    count(1)
    a.private("out", phone=other, key="OUT2", outgoing=True, at=now-10)
    count(0)
    assert call("assistant.coverage", kind="inbox", account="A", query=other, replyOnly=True)["total"] == 0
    # The transcript filter still finds the 25-hour-old conversation.
    old_only = call("assistant.coverage", kind="inbox", account="A", replyOnly=True)
    assert [row["phone"] for row in old_only["rows"]] == ["+12025550987"]
    assert call("workspace.snapshot")["customerCount"] == 1

    # Bulk history must paginate by conversation, not by packet or account.
    texts = [dict(phone=f"+120255506{i:02}", body="test", key=f"K{i}", at=now-3600+i,
                  outgoing=False) for i in range(33)]
    b.emit("private-batch", texts=texts)
    first = count(33)
    last = queue(offset=30)["rows"]
    assert len(first) == 30 and [r["phone"] for r in first + last] == [r["phone"] for r in texts]
    assert not any(dev.commands("send") for dev in devices)
    call("assistant.authorize", account="B", archive=False)
    assert queue()["total"] == 0


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call, runtime)
    print("PASS verified account isolation, age, read/draft, CRM migration, receipts, revocation and pagination")
