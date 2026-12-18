"""Late delivery evidence for replies sent before a private number has a customer."""
from tempfile import TemporaryDirectory
from uuid import uuid4

from capture import group_customer, workspace
from device import CONTACT, SELF, grant, poll
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from seat_online import wait
from send_live import wait_for_result
from waiting_send import draft, pending, proof, start


def check(call, runtime):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True)
    device = HistoryDevice(runtime).profile(SELF)
    scope = dict(scope="single", peer=CONTACT)
    ticket = call("device.probe", **grant(call), **scope, me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", **scope, ticket=ticket, background=True, send=True, confirm=True)
    until(lambda: device.commands("add"))
    device.private("incoming", key="IN")
    wait(lambda: pending(call), lambda page: page["total"] == 1)

    scope = proof(call)
    assert pending(call)["unread"]
    assert call("assistant.waitingRead", **dict(scope, latestPendingId=0))["stale"]
    assert call("workspace.snapshot")["unreadCount"] == 1
    assert not call("assistant.waitingRead", **scope)["stale"]
    assert not pending(call)["unread"] and not call("workspace.snapshot")["unreadCount"]

    def available():
        return call("send.available", account="A", peer=CONTACT)["available"]

    def interrupt(text, count):
        request = start(call, draft(call, text))
        key = wait(lambda: device.commands("send"), lambda rows: len(rows) == count)[-1]["id"]
        device.emit("reconnecting")
        wait(available, lambda ready: not ready)
        device.emit("online")
        wait(available, bool)
        wait_for_result(call, request, "unknown")
        assert pending(call)["composer"]["deliveryWarning"] and proof(call)["expectedDraft"] == text
        return key

    # Identical wording from a different device and our own unconfirmed echo are both insufficient.
    key = interrupt("before match", 1)
    device.private("before match", key=uuid4().hex, outgoing=True, ack=3)
    device.private("before match", key=key, outgoing=True, ack=0)
    page = wait(lambda: pending(call), lambda p: p["total"] == 3)
    assert page["composer"]["deliveryWarning"] and page["composer"]["draft"] == "before match"
    assert {r["delivery"] for r in page["rows"] if r["body"] == "before match"} == {"已读", "等待平台确认"}
    call("send.prepare", **proof(call), expect_error="阻止重复发送")
    device.emit("desktop-ack", id=key, phone=CONTACT, outgoing=True, ack=2)
    page = wait(lambda: pending(call), lambda p: any(r["delivery"] == "已送达" for r in p["rows"]))
    assert page["total"] == 3 and not page["composer"]["deliveryWarning"] and not page["composer"]["draft"]
    assert call("workspace.snapshot")["customerCount"] == 0

    # Another interrupted reply is still unresolved when the roster supplies the customer.
    key = interrupt("after match", 2)
    customer = group_customer(call, "客户中心", CONTACT)
    row, = call("workspace.snapshot")["contacts"]
    assert row["id"] == customer["id"] and pending(call)["total"] == 0

    def read():
        return call("workspace.thread", account="A", threadId=row["threadId"], customerId=customer["id"])

    thread = read()
    assert thread["deliveryWarning"] and thread["draft"] == "after match"
    device.private("after match", key=key, outgoing=True, ack=3)
    thread = wait(read, lambda page: len(page["messages"]) == 4)
    assert not thread["deliveryWarning"] and not thread["draft"]
    reply, = [m for m in thread["messages"] if m["text"] == "after match"]
    assert reply["outgoing"] and reply["delivery"] == "已读"
    assert len(device.commands("send")) == 2 and not call("device.list")["errors"]
    call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call, runtime)
    print("PASS late direct delivery before and after customer matching")
