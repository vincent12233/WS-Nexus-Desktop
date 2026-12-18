"""Direct assistant contract when the archive index is unavailable, using an isolated Bridge."""
from tempfile import TemporaryDirectory
from time import time
from uuid import uuid4

from capture import group_customer, workspace
from device import CONTACT, OTHER, SELF, grant, poll
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from seat_online import wait
from send_live import wait_for_result
from waiting_send import draft, start


def connect(call, runtime, scope="all", archived=True):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True)
    device = HistoryDevice(runtime).profile(SELF)
    args = dict(scope=scope, includeArchived=archived)
    ticket = call("device.probe", **grant(call), **args, me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, **args, background=True, send=True, confirm=True)
    command, = until(lambda: device.commands("sync-settings"))
    assert command["includeArchived"] == archived
    device.emit("archive-wait")
    wait(lambda: progress(call), lambda row: row["archiveWaiting"])
    assert not call("send.available", account="A", peer=CONTACT)["available"]
    return device, ticket, command


def progress(call):
    state = call("device.list")
    assert not state["errors"], state
    row, = state["rows"]
    return row


def messages(call):
    rows = call("assistant.pending", all=True, account="A")["rows"]
    saved = {r["body"]: r for r in rows}
    assert len(saved) == len(rows), "Duplicate reply or inbound packet"
    return saved


def reply(call, device, customer=None):
    text = "reply while limited"
    if customer:
        row, = call("workspace.snapshot")["contacts"]
        assert row["id"] == customer["id"]
        target = dict(account="A", threadId=row["threadId"], customerId=row["id"])
        page = call("workspace.thread", **target)
        call("workspace.read", **target, lastId=page["lastId"], latestInsert=page["latestInsert"])
        call("workspace.draft", **target, text=text)
        proof = dict(target, phone=CONTACT, generation=page["generation"], version=customer["version"],
                     lastId=page["lastId"], expectedDraft=text, expectedFile="")
    else:
        proof = draft(call, text)
    request = start(call, proof)
    command, = until(lambda: device.commands("send"))
    assert command["phone"] == CONTACT and command["text"] == text
    device.private("next message")
    # The fast path for an in-flight reply must also reject a flagged archived echo.
    device.private(text, outgoing=True, key=command["id"], ack=3, archived=True)
    device.private(text, outgoing=True, key=command["id"], ack=2)
    device.emit("private-sent", id=command["id"])
    wait_for_result(call, request, "sent")
    saved = wait(lambda: messages(call), lambda rows: "next message" in rows)
    assert saved[text]["delivery"] == "已送达" and not saved[text]["archived"]
    assert len(device.commands("send")) == 1


def check_all(call, runtime):
    device, ticket, initial = connect(call, runtime)
    device.emit("archive-limited", connectionId="")
    device.emit("archive-limited", connectionId=str(uuid4()))
    device.emit("private-sync", result="error")
    state = wait(lambda: progress(call), lambda row: row["historySync"] == "error")
    assert state["archiveWaiting"] and not state["archiveLimited"] and not state["canRetryArchive"]

    device.emit("archive-limited")
    state = wait(lambda: progress(call), lambda row: row["archiveLimited"])
    assert not state["archiveWaiting"] and state["includeArchived"] and state["canRetryArchive"]
    assert call("send.available", account="A", peer=CONTACT)["available"]
    call("device.book", account="A", ticket=ticket, approval=state["approval"], confirm=True, expect_error="归档")
    call("device.retryArchive", ticket=ticket, approval=state["approval"], confirm=True)
    retry, = until(lambda: device.commands("desktop-retry-sync"))
    assert retry["connectionId"] == initial["connectionId"]
    history = dict(phone=CONTACT, key="OLD", outgoing=False, at=int(time()) - 60, body="history")
    device.emit("private-batch", texts=[history, dict(history, key="HIDDEN", archived=True, body="archived history")])
    device.private("hidden", archived=True)
    device.private("live")
    saved = wait(lambda: messages(call), lambda rows: "live" in rows)
    assert set(saved) == {"history", "live"}
    reply(call, device)
    assert call("workspace.snapshot")["customerCount"] == 0
    assert all(not r["threadId"] for r in messages(call).values())

    device.emit("archive-ready")
    device.private("verified", archived=True)
    assert wait(lambda: messages(call), lambda rows: "verified" in rows)["verified"]["archived"]
    assert not progress(call)["archiveLimited"] and progress(call)["archivedReceived"] == 1
    preview = draft(call, "old approval")
    operation = call("send.prepare", **preview)["operation"]
    device.emit("archive-limited")
    prior = wait(lambda: progress(call), lambda row: row["archiveLimited"])
    call("send.start", **preview, operation=operation, confirm=True, expect_error="变化")
    assert len(device.commands("send")) == 1
    device.private("no longer verified", archived=True)
    device.emit("reconnecting")
    device.emit("online")
    renewed = wait(lambda: device.commands("sync-settings"), lambda rows: len(rows) == 2)[-1]
    assert renewed["connectionId"] != initial["connectionId"] and not progress(call)["archiveLimited"]
    device.emit("archive-wait")
    device.emit("archive-limited", connectionId=initial["connectionId"])
    device.emit("archive-ready", connectionId=initial["connectionId"])
    device.emit("private-sync", result="timeout")
    assert wait(lambda: progress(call), lambda row: row["historySync"] == "timeout")["archiveWaiting"]
    device.emit("archive-limited")
    wait(lambda: progress(call), lambda row: row["canRetryArchive"])
    call("device.retryArchive", ticket=ticket, approval=prior["approval"], confirm=True, expect_error="确认")
    device.private("old connection", connectionId=initial["connectionId"])
    device.private("reconnected")
    saved = wait(lambda: messages(call), lambda rows: "reconnected" in rows)
    assert set(saved) == {"history", "live", "next message", "reply while limited", "verified", "reconnected"}
    assert len(device.commands("desktop-retry-sync")) == 1 and not device.commands("desktop-book")
    call("assistant.authorize", account="A", archive=False)
    device.private("revoked")
    wait(lambda: call("device.list"), lambda state: not state["rows"])
    assert messages(call) == saved and not call("send.available", account="A", peer=CONTACT)["available"]


def check_follow(call, runtime):
    customer = group_customer(call, "客户中心原档", CONTACT)
    device, ticket, settings = connect(call, runtime, scope="customers")
    assert settings["followCustomers"] and settings["known"] == [CONTACT]
    device.emit("archive-limited")
    row = wait(lambda: progress(call), lambda state: state["archiveLimited"])
    assert row["followCustomers"] and not row["archiveWaiting"] and not row["canRetryArchive"]
    assert not call("send.available", account="A", peer=OTHER)["available"]
    device.private("outside", phone=OTHER)
    device.private("hidden", archived=True)
    device.private("live")
    assert set(wait(lambda: messages(call), lambda rows: "live" in rows)) == {"live"}
    reply(call, device, customer)
    assert call("workspace.snapshot")["customerCount"] == 1
    assert not call("assistant.pending", account="A")["total"]
    call("device.stop", ticket=ticket)


def check_denied(call, runtime):
    device, _, _ = connect(call, runtime, archived=False)
    device.emit("archive-limited")
    device.emit("private-sync", result="error")
    row = wait(lambda: progress(call), lambda state: state["historySync"] == "error")
    assert row["archiveWaiting"] and not row["archiveLimited"] and not row["canRetryArchive"]
    assert not call("send.available", account="A", peer=CONTACT)["available"]


def check_identity(call, runtime):
    device, _, _ = connect(call, runtime)
    device.emit("archive-limited", sourceIdentity="0" * 64)
    result = wait(lambda: call("device.list"), lambda state: not state["rows"])
    assert "身份" in result["errors"][0]["error"]
    assert not messages(call) and not call("send.available", account="A", peer=CONTACT)["available"]


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime:
        for scenario in (check_all, check_follow, check_denied, check_identity):
            with TemporaryDirectory() as home, workspace(home, create=True) as call:
                scenario(call, runtime)
            print("PASS", scenario.__name__)
