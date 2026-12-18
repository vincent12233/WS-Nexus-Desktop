"""Unmatched private replies through a disposable encrypted Bridge and a loopback WAHA peer."""
from base64 import b64encode
from tempfile import TemporaryDirectory

from capture import group_chat, group_customer, workspace
from device import CONTACT, OTHER, SELF, account, jid, message, rejected, server
from send_live import Replies, online, wait_for_result, wait_for_round


def pending(call):
    return call("assistant.pending", account="A", phone=CONTACT)


def proof(call):
    page = pending(call)
    composer = page["composer"]
    return dict(waiting=True, account="A", phone=CONTACT, generation=composer["generation"],
                latestPendingId=page["latestPendingId"], expectedDraft=composer["draft"],
                expectedFile=(composer["draftFile"] or {}).get("token", ""))


def draft(call, text, **options):
    p = proof(call)
    result = call("assistant.waitingDraft", account="A", phone=CONTACT, generation=p["generation"],
                  text=text, expectedDraft=p["expectedDraft"], expectedFile=p["expectedFile"], **options)
    assert not result.get("draftConflict")
    p = proof(call)
    assert p["expectedDraft"] == text
    return p


def start(call, p):
    preview = call("send.prepare", **p)
    assert preview["account"] == "A" and preview["phone"] == CONTACT
    assert preview["text"] == p["expectedDraft"].strip() and "bytes" not in preview
    return call("send.start", **p, confirm=True, operation=preview["operation"])


def check_replies(call, mock):
    ticket = online(call, mock, send=False)
    p = draft(call, "first")
    call("send.prepare", **p, expect_error="只允许接收")
    row, = call("device.list")["rows"]
    call("device.enableSend", ticket=ticket, approval=row["approval"], account="A",
         phone=SELF, peer=CONTACT, confirm=True)
    call("send.prepare", **dict(p, account="B"), expect_error="在线连接")
    call("send.prepare", **dict(p, phone=OTHER), expect_error="范围")
    rejected(lambda: call("send.prepare", **dict(p, generation=p["generation"] + 1)), "授权|变化|核对")
    call("send.prepare", **draft(call, "中文"), expect_error="拦截中文")

    p = draft(call, "first")
    op = call("send.prepare", **p)["operation"]
    call("send.start", **p, operation=op, expect_error="确认")
    op = call("send.prepare", **p)["operation"]
    draft(call, "second")
    rejected(lambda: call("send.start", **p, operation=op, confirm=True), "草稿|变化|核对")
    p = proof(call)
    op = call("send.prepare", **p)["operation"]
    mock.messages[jid(CONTACT)].insert(0, message(CONTACT, "M2", "newer", stamp=1730000001))
    call("device.now", ticket=ticket)
    wait_for_round(call, 2)
    assert pending(call)["total"] == 2
    rejected(lambda: call("send.start", **p, operation=op, confirm=True), "消息|变化|核对")
    # Replacing the review's original cursor with the latest one cannot renew a stale approval.
    op = call("send.prepare", **proof(call))["operation"]
    mock.messages[jid(CONTACT)].insert(0, message(CONTACT, "M3", "latest", stamp=1730000002))
    call("device.now", ticket=ticket)
    wait_for_round(call, 3)
    rejected(lambda: call("send.start", **proof(call), operation=op, confirm=True), "变化|核对")
    assert not mock.posts

    quoted = dict(proof(call), quoteId=pending(call)["rows"][0]["id"])
    wait_for_result(call, start(call, quoted), "sent")
    assert not proof(call)["expectedDraft"]
    assert len(mock.posts) == 1 and mock.posts[0][1]["text"] == "second"
    assert mock.posts[0][1]["reply_to"] == mock.messages[jid(CONTACT)][0]["id"]
    for n, ack in enumerate((3, 1), start=4):
        mock.messages[jid(CONTACT)] = [dict(mock.reply, ack=ack)]
        call("device.now", ticket=ticket)
        wait_for_round(call, n)
        rows = pending(call)["rows"]
        assert len(rows) == 4 and rows[0]["body"] == "second" and rows[0]["delivery"] == "已读"

    data = b64encode(b"synthetic attachment").decode()
    p = draft(call, "caption", file=dict(filename="example.txt", data=data))
    assert p["expectedFile"]
    staged = dict(account="A", phone=CONTACT, expectedFile=p["expectedFile"])
    assert call("assistant.waitingFile", **staged)["data"] == data
    call("assistant.waitingFile", **dict(staged, phone=OTHER), expect_error="变化")
    call("send.prepare", **p, quoteId=quoted["quoteId"], expect_error="引用")
    wait_for_result(call, start(call, p), "sent")
    path, body = mock.posts[-1]
    assert path == "/api/sendFile" and body["caption"] == "caption" and body["file"]["data"] == data
    assert not proof(call)["expectedFile"] and not proof(call)["expectedDraft"]
    call("assistant.waitingFile", **staged, expect_error="变化")
    file, = [row for row in pending(call)["rows"] if row["body"] == "caption"]
    attachment = dict(account="A", phone=CONTACT, id=file["id"])
    assert call("assistant.waitingFile", **attachment)["data"] == data
    call("assistant.waitingFile", **dict(attachment, account="B"), expect_error="变化")
    state = call("workspace.snapshot")
    assert state["customerCount"] == 0 and not state["contacts"] and state["waitingCount"] == 5

    # Switching to the real customer must invalidate an already open preview.
    p = draft(call, "unsent")
    op = call("send.prepare", **p)["operation"]
    customer = group_customer(call, "原客户中心", CONTACT)
    rejected(lambda: call("send.start", **p, operation=op, confirm=True), "关联|变化|核对")
    call("assistant.waitingFile", **attachment, expect_error="变化")
    assert len(mock.posts) == 2
    state = call("workspace.snapshot")
    assert state["customerCount"] == 1 and state["waitingCount"] == 0
    row, = state["contacts"]
    assert row["id"] == customer["id"]
    target = dict(threadId=row["threadId"], customerId=row["id"], account="A")
    thread = call("workspace.thread", **target)
    assert thread["draft"] == "unsent" and len(thread["messages"]) == 5
    outgoing = {m["text"]: m for m in thread["messages"] if m["outgoing"]}
    assert outgoing["second"]["delivery"] == "已读"
    assert call("assistant.file", **target, id=outgoing["caption"]["id"])["data"] == data

    # A debounced keystroke can be saved just after the roster commit, but stale copies cannot overwrite it.
    late = dict(account="A", phone=CONTACT, generation=p["generation"], lastPendingId=p["latestPendingId"],
                expectedDraft="unsent", expectedFile="", text="last edit")
    assert call("assistant.waitingDraft", **late)["linkedThread"] == target["threadId"]
    call("assistant.waitingDraft", **dict(late, text="stale"), expect_error="变化")
    assert call("workspace.thread", **target)["draft"] == "last edit"


def check_mid_send(call, mock):
    online(call, mock)
    mock.delay = True
    request = start(call, draft(call, "in flight"))
    try:
        assert mock.blocked.wait(5)
        draft(call, "next reply")
        group_customer(call, "等待回执时匹配", CONTACT)
    finally:
        mock.release.set()
    wait_for_result(call, request, "sent")
    row, = call("workspace.snapshot")["contacts"]
    thread = call("workspace.thread", threadId=row["threadId"])
    assert len(mock.posts) == 1 and pending(call)["total"] == 0
    assert [m["text"] for m in thread["messages"]] == ["incoming", "in flight"]
    assert thread["draft"] == "next reply" and not thread["deliveryWarning"]


def check_conflicting_drafts(call, mock):
    online(call, mock)
    saved = group_chat(call, "已有客户", OTHER)
    target = dict(account="A", customerId=saved["id"], threadId=saved["threadId"])
    call("workspace.draft", **target, text="already editing")
    data = b64encode(b"waiting draft").decode()
    p = draft(call, "pend", file=dict(filename="pending.txt", data=data))
    call("assistant.waitingDraft", **dict(p, expectedFile=""), text="stale", expect_error="其他窗口")
    assert proof(call) == p
    call("customers.save", id=saved["id"], version=saved["version"], phone=CONTACT)
    assert pending(call)["total"] == 0 and not mock.posts
    current = call("workspace.thread", **target)
    assert current["draft"] == "already editing" and not current["draftFile"]
    copy, = call("workspace.recovery", **target, op="list")["rows"]
    assert copy["filename"] == "pending.txt" and copy["text"] == "pend"
    restore = dict(**target, op="restore", recoveryKey=copy["token"], text=copy["text"])
    call("workspace.recovery", **restore, expect_error="已有文字")
    call("workspace.draft", **target, text="", expectedDraft=current["draft"])
    restored = call("workspace.recovery", **restore)["draftFile"]
    assert restored["token"] == p["expectedFile"]
    assert call("workspace.thread", **target)["draft"] == "pend"
    assert call("assistant.file", **target, draft=True, expectedFile=p["expectedFile"])["data"] == data
    assert not call("workspace.recovery", **target, op="count")["total"]
    assert call("workspace.snapshot")["customerCount"] == 1 and not mock.posts


def check_unknown(call, mock):
    online(call, mock)
    mock.code = 503
    p = draft(call, "manual review")
    wait_for_result(call, start(call, p), "unknown")
    review = call("send.prepare", **p, allowReview=True)
    assert review["unconfirmedAt"]
    call("send.resolve", **p, operation=review["operation"], verified="sent", confirm=True)
    assert not proof(call)["expectedDraft"] and not pending(call)["composer"]["deliveryWarning"]
    assert len(mock.posts) == 1 and pending(call)["total"] == 1

    p = draft(call, "check first")
    wait_for_result(call, start(call, p), "unknown")
    assert pending(call)["composer"]["deliveryWarning"] and proof(call) == p
    rejected(lambda: call("send.prepare", **p), "重复|核对")
    assert call("send.prepare", **p, allowReview=True)["unconfirmedAt"]
    customer = group_customer(call, "未知结果", CONTACT)
    row, = call("workspace.snapshot")["contacts"]
    target = dict(threadId=row["threadId"], customerId=customer["id"], account="A")
    thread = call("workspace.thread", **target)
    assert thread["draft"] == p["expectedDraft"] and thread["deliveryWarning"]
    call("workspace.read", **target, lastId=thread["lastId"])
    linked = dict(**target, generation=thread["generation"], version=customer["version"],
                  phone=CONTACT, expectedDraft=thread["draft"], expectedFile="", lastId=thread["lastId"])
    call("send.prepare", **linked, expect_error="阻止重复发送")
    review = call("send.prepare", **linked, allowReview=True)
    assert review["unconfirmedAt"]
    call("send.resolve", **linked, operation=review["operation"], verified="failed", confirm=True)
    thread = call("workspace.thread", **target)
    assert len(mock.posts) == 2 and not thread["deliveryWarning"] and thread["draft"] == p["expectedDraft"]


if __name__ == "__main__":
    for scenario in (check_replies, check_mid_send, check_unknown, check_conflicting_drafts):
        with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
            mock.RequestHandlerClass = Replies
            mock.posts, mock.code, mock.delay = [], 200, False
            mock.messages[jid(CONTACT)] = [message(CONTACT, "M1", "incoming")]
            account(call)
            call("assistant.authorize", account="A", archive=True, media=True, block=True)
            scenario(call, mock)
        print("PASS", scenario.__name__)
