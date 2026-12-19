"""Delayed private CRM linkage using disposable encrypted workspaces and a simulated phone."""
from tempfile import TemporaryDirectory

from auto_portraits import HELPER, PHOTO, check_customer, connect, lookup, respond
from capture import workspace
from device import CONTACT, OTHER, account, grant, jid, message, poll, probe, server
from device_direct import temporary_device
from direct_groups import bind
from pending_customer import messages
from seat_online import wait


def ownership(call):
    for code in ("A", "B"):
        account(call, code)
    old = call("customers.save", phone=CONTACT, name="原客户")
    call("customers.archive", id=old["id"], version=1, reason="封存")
    # Even without a previously linked message, an archived owner is not consent to
    # transfer the conversation to a new record with the same number.
    for code in ("A", "B"):
        assert messages(call, code, CONTACT)["pending"] == 2
    new = call("customers.save", phone=CONTACT, name="保留档案")
    assert call("workspace.snapshot")["waitingCount"] == 4
    assert call("web.peer", account="A", generation=1, phone=CONTACT, details=True)["reason"] == "ownership"
    preview = call("customers.mergePreview", source=old["id"])
    assert preview["waiting"] == 4
    call("customers.merge", source=old["id"], revision=preview["revision"])
    snapshot = call("workspace.snapshot")
    assert snapshot["customerCount"] == 1 and snapshot["waitingCount"] == 0
    assert len(snapshot["contacts"]) == 2
    for contact in snapshot["contacts"]:
        assert contact["id"] == new["id"]
        history = call("workspace.thread", threadId=contact["threadId"])["messages"]
        assert len(history) == 2 and all(contact["account"] in m["text"] for m in history)


def delayed(call, runtime):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True, media=True)
    device, ticket = connect(call, runtime, True)
    device.private("待匹配")
    first = lookup(device, 0)
    respond(device, first, data="")
    # A subsequent command proves the empty result has already been processed.
    device.private("另一位", phone=OTHER)
    another = lookup(device, 1)
    assert another["phone"] == OTHER
    respond(device, another)
    assert call("workspace.snapshot")["customerCount"] == 0
    owner = call("customers.save", phone=CONTACT, name="已有名字")
    linked = lookup(device, 2)
    assert linked["phone"] == CONTACT and not linked.get("publicName")
    call("customers.save", id=owner["id"], version=1, city="人工更新")
    respond(device, linked)
    fresh = lookup(device, 3)
    assert fresh["phone"] == CONTACT and fresh["request"] != linked["request"]
    assert check_customer(call, CONTACT, "已有名字", "")["version"] == 2
    respond(device, fresh)
    wait(lambda: call("customers.detail", id=owner["id"]), lambda r: r["photo"] == PHOTO)
    assert check_customer(call, CONTACT, "已有名字", PHOTO)["city"] == "人工更新"
    assert call("workspace.snapshot")["customerCount"] == 1
    call("device.stop", ticket=ticket)


def restored(call, runtime):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True, media=True)
    customer = call("customers.save", phone=CONTACT, name=CONTACT, locked=True)
    assert messages(call, "A", CONTACT)["linked"] == 2
    original, = call("workspace.snapshot")["contacts"]
    alias = call("customers.save", phone=OTHER[1:], name="待核对")
    call("customers.save", phone=OTHER, name=OTHER)
    assert messages(call, "A", OTHER)["linked"] == 2
    device, ticket = connect(call, runtime, True, profile_names=True)
    device.private("收信正常", phone="+12025550166")
    barrier = lookup(device, 0)
    assert barrier["phone"] == "+12025550166"
    respond(device, barrier)
    call("customers.save", id=customer["id"], version=1, locked=False)
    unlocked = lookup(device, 1)
    assert unlocked["phone"] == CONTACT and unlocked["publicName"]
    call("customers.archive", id=customer["id"], version=2, reason="封存")
    respond(device, unlocked, publicName=True, pushname="已过期")
    call("customers.archive", id=customer["id"], version=3, restore=True)
    again = lookup(device, 2)
    assert again["phone"] == CONTACT
    respond(device, again, publicName=True, pushname="公开昵称")
    wait(lambda: call("customers.detail", id=customer["id"]), lambda r: r["photo"] == PHOTO)
    assert check_customer(call, CONTACT, "公开昵称", PHOTO)["version"] == 5
    assert call("web.peer", account="A", generation=1, phone=CONTACT)["threadId"] == original["threadId"]
    check_customer(call, OTHER, OTHER, "")
    assert call("customers.detail", id=alias["id"])["photo"] == ""
    call("device.stop", ticket=ticket)


def retry(call, runtime):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True, media=True)
    owner = call("customers.save", phone=CONTACT, name=CONTACT)
    device, ticket = connect(call, runtime, True, profile_names=True)
    device.private("测试")
    first = lookup(device, 0)
    respond(device, first, data="", publicName=True, pushname="公开昵称", retryPhoto="transient")
    wait(lambda: call("customers.detail", id=owner["id"]), lambda r: r["row"]["name"] == "公开昵称")
    # Keep capturing messages while the retry is delayed. Never fetch a hidden
    # picture again or ask for a public name that has already been saved.
    device.private("其他会话", phone=OTHER)
    second = lookup(device, 1)
    assert second["phone"] == OTHER
    respond(device, second, data="")
    again = lookup(device, 2)
    assert again["phone"] == CONTACT and not again.get("publicName")
    respond(device, again)
    wait(lambda: call("customers.detail", id=owner["id"]), lambda r: r["photo"] == PHOTO)
    assert check_customer(call, CONTACT, "公开昵称", PHOTO)["version"] == 3
    assert call("workspace.snapshot")["customerCount"] == 1
    call("device.stop", ticket=ticket)


def cleared(call, mock):
    account(call)
    mock.messages[jid(CONTACT)] = [
        message(CONTACT, "answer", "教师", stamp=1730000010),
        message(CONTACT, "question", "您的职业是什么？", outgoing=True),
    ]
    ticket, _ = probe(call, mock, grant(call))
    call("device.start", ticket=ticket, scope="single", peer=CONTACT, confirm=True,
         suggestFill=True, fillWhenLinked=True)
    assert poll(call, ticket)["pending"] == 2
    assert call("workspace.snapshot")["customerCount"] == 0
    owner = call("customers.save", phone=OTHER, name="客户", job="工程师")
    call("workspace.save", id=owner["id"], version=1, account="A", phone=CONTACT, name="客户", job="")
    assert call("workspace.snapshot")["waitingCount"] == 0
    assert not call("customers.detail", id=owner["id"])["row"]["job"]
    assert call("assistant.facts")["total"] == 1 and call("assistant.fill", op="history")["total"] == 0


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as call:
        ownership(call)
    with TemporaryDirectory() as home, workspace(home, create=True) as call, server() as mock:
        cleared(call, mock)
    for check in (delayed, restored, retry):
        with temporary_device(HELPER) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
            check(call, runtime)
    print("PASS ownership hold, cross-account merge, delayed CRM photos, stale replies, restore, unlock, transport retry and manually cleared fields")
