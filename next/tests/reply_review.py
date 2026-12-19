"""Review and repeat-send safeguards using local WAHA and direct device doubles only."""
from base64 import b64encode
from tempfile import TemporaryDirectory
from time import time

from capture import group_customer, workspace
from device import CONTACT, OTHER, SELF, account, grant, jid, message, poll, rejected, server
from device_archive_limited import connect, progress
from device_direct import temporary_device
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from private_changes import change
from seat_online import wait
from send_live import Replies, online, wait_for_result
from waiting_send import draft, pending, start


def check_review(call, mock):
    account(call)
    call("assistant.authorize", account="A", archive=True, media=True)
    online(call, mock)
    proof = draft(call, "Hello")
    call("send.prepare", **proof, expectedSender=OTHER, expect_error="发件")
    preview = call("send.prepare", **proof, expectedSender=SELF)
    assert preview["sender"] == SELF and preview["phone"] == CONTACT and not preview["repeatAt"]
    call("send.start", **proof, expectedSender=OTHER, operation=preview["operation"], confirm=True, expect_error="发件")
    assert not mock.posts

    wait_for_result(call, start(call, proof), "sent")
    proof = draft(call, " Hello ")
    repeat = call("send.prepare", **proof)
    assert repeat["repeatAt"] and repeat["sender"] == SELF
    call("send.start", **proof, confirm=True, operation=repeat["operation"], expect_error="重复")
    assert pending(call)["composer"]["draft"] == " Hello " and len(mock.posts) == 1
    repeat = call("send.prepare", **proof)
    params = dict(**proof, confirm=True, operation=repeat["operation"], confirmRepeat=True)
    wait_for_result(call, call("send.start", **params), "sent")
    rejected(lambda: call("send.start", **params), "确认")
    assert len(mock.posts) == 2

    # Compare attachment bytes, not filenames alone. The previous send is
    # still recognized after a CRM match moves both history and draft.
    def file(name, data):
        return dict(filename=name, data=b64encode(data).decode())
    wait_for_result(call, start(call, draft(call, "Caption", file=file("one.txt", b"first"))), "sent")
    proof = draft(call, "Caption", file=file("one.txt", b"other"))
    assert not call("send.prepare", **proof)["repeatAt"]
    draft(call, "Caption", remove=True)
    proof = draft(call, "Caption", file=file("two.txt", b"first"))
    assert call("send.prepare", **proof)["repeatAt"]
    owner = group_customer(call, "同号客户", CONTACT)
    row, = call("workspace.snapshot")["contacts"]
    target = dict(threadId=row["threadId"], customerId=owner["id"], account="A")
    history = call("workspace.thread", **target)
    call("workspace.read", **target, lastId=history["lastId"], latestInsert=history["latestInsert"])
    linked = dict(**target, phone=CONTACT, version=owner["version"], generation=history["generation"],
                  lastId=history["lastId"], expectedDraft="Caption", expectedFile=history["draftFile"]["token"])
    review = call("send.prepare", **linked)
    assert review["repeatAt"] and review["name"] == "同号客户" and review["sender"] == SELF
    call("send.start", **linked, operation=review["operation"], confirm=True, expect_error="重复")
    assert len(mock.posts) == 3


def check_device(call, runtime):
    device, _, _ = connect(call, runtime)
    device.emit("archive-ready")
    wait(lambda: progress(call), lambda row: not row["archiveWaiting"])
    # The same customer, content and message ID in another account cannot
    # trigger a warning on A or enable a send from B.
    bind(call, "B", "assistant")
    call("assistant.authorize", account="B", archive=True)
    second = HistoryDevice(runtime).profile(OTHER)
    ticket = call("device.probe", **grant(call, "B"), scope="all", me=OTHER, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, scope="all", confirm=True, background=True)
    wait(lambda: second.commands("sync-settings"), bool)
    second.emit("archive-ready")
    now = int(time())
    second.private("same", key="WEB", outgoing=True, at=now-30, ack=2)
    wait(lambda: call("assistant.pending", account="B", phone=CONTACT), lambda page: page["total"] == 1)
    device.private("same", key="PAST", outgoing=True, at=now-360)
    device.private("same", key="OTHER", phone=OTHER, outgoing=True, at=now-50)
    device.private("same", key="IN", at=now-40)
    wait(lambda: pending(call), lambda page: page["total"] == 2)
    proof = draft(call, "same")
    review = call("send.prepare", **proof)
    assert not review["repeatAt"]
    # An edit has the same message ID, but invalidates the previous review.
    change(device, "IN", "updated")
    wait(lambda: pending(call), lambda page: page["rows"][0]["body"] == "updated")
    rejected(lambda: call("send.start", **proof, operation=review["operation"], confirm=True), "变化|核对")
    device.private("same", key="WEB", outgoing=True, at=now-20, ack=0)
    wait(lambda: pending(call), lambda page: page["total"] == 3)
    proof = draft(call, "same")
    call("send.prepare", **proof, expect_error="等待平台确认")
    device.emit("desktop-ack", id="WEB", phone=CONTACT, outgoing=True, ack=-1)
    wait(lambda: pending(call), lambda page: page["rows"][0]["delivery"] == "平台报告失败")
    review = call("send.prepare", **proof)
    assert not review["repeatAt"]
    device.emit("desktop-ack", id="WEB", phone=CONTACT, outgoing=True, ack=2)
    wait(lambda: pending(call), lambda page: page["rows"][0]["delivery"] == "已送达")
    # Advancing a receipt cannot turn an ordinary approval into a repeat approval.
    rejected(lambda: call("send.start", **proof, operation=review["operation"], confirm=True, confirmRepeat=True), "变化|核对")
    assert call("send.prepare", **proof)["repeatAt"]
    change(device, "WEB", outgoing=True)
    wait(lambda: pending(call), lambda page: page["rows"][0]["body"] == "[消息已撤回]")
    assert not call("send.prepare", **proof)["repeatAt"]
    assert not second.commands("send")
    assert not device.commands("send") and call("workspace.snapshot")["customerCount"] == 0


if __name__ == "__main__":
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        mock.RequestHandlerClass = Replies
        mock.posts, mock.code, mock.delay = [], 200, False
        mock.messages[jid(CONTACT)] = [message(CONTACT, "M1", "incoming")]
        check_review(call, mock)
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check_device(call, runtime)
    print("PASS sender verification, repeat text and files, CRM transfer, device edits, revocation and late acknowledgements")
