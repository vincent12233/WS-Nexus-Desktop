"""Directory-only conversations through a real encrypted Bridge with a simulated device."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect, sync_playwright

from capture import group_customer, workspace
from desktop import shots
from device import CONTACT, OTHER, SELF, grant, rejected
from device_archive import click, opened_device
from device_archive_limited import connect, progress
from device_direct import temporary_device, until
from direct_groups import FAKE
from seat_online import wait
from send_live import wait_for_result
from waiting_send import draft, pending, start


def check(call, runtime):
    known = "+12025550125"
    original = group_customer(call, "原档", known)
    device, ticket, _ = connect(call, runtime)
    device.emit("archive-limited")
    wait(lambda: progress(call), lambda r: r["archiveLimited"])
    at = int(time())-60
    chats = [dict(phone=known, at=at), dict(phone=OTHER, at=0), dict(phone=CONTACT, at=at)]
    device.emit("private-directory", chats=chats)
    state = wait(lambda: call("workspace.snapshot"), lambda s: s["directoryOnlyCount"] == 2)
    assert state["customerCount"] == 1 and state["waitingCount"] == 0
    linked, = state["contacts"]
    assert linked["id"] == original["id"] and linked["time"] and not linked["unread"]
    assert not call("workspace.thread", threadId=linked["threadId"])["messages"]

    def inbox(**kw):
        return call("assistant.coverage", kind="inbox", **kw)["rows"]

    first, second = inbox()
    assert first["phone"] == CONTACT and second["phone"] == OTHER
    assert not inbox(account="B") and not inbox(unreadOnly=True)
    assert [r["phone"] for r in inbox(query=CONTACT[1:])] == [CONTACT]
    page = pending(call)
    assert page["directoryOnly"] and not page["rows"] and page["composer"]["canSend"]
    assert not page["total"] and not page["latestPendingId"] and not page["replyHead"]
    proof = dict(draft(call, "first"), replyHead=0)
    rejected(lambda: call("send.prepare", **dict(proof, latestPendingId=999)), "消息|核对")
    request = start(call, proof)

    def confirm(i, at):
        cmd = until(lambda: device.commands("send")[i:])[0]
        assert cmd["phone"] == CONTACT
        device.private(cmd["text"], outgoing=True, key=cmd["id"], ack=2, at=at)
        device.emit("private-sent", id=cmd["id"])
        wait_for_result(call, request, "sent")

    confirm(0, at+1)
    device.private("incoming", at=at+5)
    current = wait(lambda: pending(call), lambda p: p["total"] == 2)
    assert not current["directoryOnly"] and current["unread"]
    proof = dict(draft(call, "second"), replyHead=current["replyHead"])
    op = call("send.prepare", **proof)["operation"]
    device.emit("private-batch", texts=[dict(phone=CONTACT, at=at-10, body="old", key="OLD", outgoing=False)])
    backfill = wait(lambda: pending(call), lambda p: p["total"] == 3)
    assert backfill["replyHead"] == current["replyHead"] and backfill["latestPendingId"] > current["latestPendingId"]
    request = call("send.start", **proof, confirm=True, operation=op)
    confirm(1, at+10)
    wait(lambda: pending(call), lambda p: p["total"] == 4)
    proof = dict(draft(call, "unsent"), replyHead=pending(call)["replyHead"])
    op = call("send.prepare", **proof)["operation"]
    device.private("new reply", at=at+15)
    changed = wait(lambda: pending(call), lambda p: p["total"] == 5)
    rejected(lambda: call("send.start", **proof, confirm=True, operation=op), "消息|核对")
    # Appending an older message increases the paging cursor, but cannot let a
    # changed review switch to the new latest message under an existing approval.
    proof = dict(proof, latestPendingId=changed["latestPendingId"], replyHead=changed["replyHead"])
    op = call("send.prepare", **proof)["operation"]
    rejected(lambda: call("send.start", **{k:v for k,v in proof.items() if k != "replyHead"},
                          confirm=True, operation=op), "变化|核对")
    assert len(device.commands("send")) == 2

    generation = second["directoryGeneration"]
    identity = dict(account="A", phone=OTHER, directoryGeneration=generation, lastPendingId=0)
    call("assistant.waitingDraft", **identity, generation=generation, text="keep draft", expectedDraft="", expectedFile="")
    assert {r["phone"] for r in inbox(draftOnly=True)} == {CONTACT, OTHER}
    assert call("workspace.snapshot")["customerCount"] == 1
    group_customer(call, "后来匹配", OTHER)
    empty = call("assistant.pending", **identity)["linkedThread"]
    assert empty and not call("assistant.pending", **dict(identity, directoryGeneration=generation+1))["linkedThread"]
    call("assistant.waitingDraft", **identity, generation=generation, text="keep draft!", expectedDraft="keep draft", expectedFile="")
    chat = call("workspace.thread", threadId=empty)
    assert chat["draft"] == "keep draft!" and not chat["messages"]

    group_customer(call, "有正文", CONTACT)
    thread = call("assistant.pending", **dict(identity, phone=CONTACT))["linkedThread"]
    assert thread and thread != empty
    chat = call("workspace.thread", threadId=thread)
    assert chat["draft"] == "unsent"
    assert [m["text"] for m in chat["messages"]] == ["old", "first", "incoming", "second", "new reply"]
    device.emit("private-directory", chats=chats)
    device.private("still live", at=at+30)
    wait(lambda: call("workspace.thread", threadId=thread), lambda p: len(p["messages"]) == 6)
    state = call("workspace.snapshot")
    assert state["customerCount"] == len(state["contacts"]) == 3
    assert not inbox() and not state["waitingCount"] and not state["directoryOnlyCount"]

    peer = "+12025550126"
    device.emit("private-directory", chats=[dict(phone=peer, at=at)])
    wait(inbox, lambda rows: len(rows) == 1)
    call("assistant.waitingDraft", account="A", phone=peer, generation=generation, text="switch", expectedDraft="", expectedFile="")
    call("device.stop", ticket=ticket)
    for method in ("waha", "device"):
        call("device.transport", **grant(call), transport=method, confirm=True)
        assert call("assistant.pending", account="A", phone=peer)["composer"]["draft"] == "switch"


def check_ui(context, home, runtime):
    with opened_device(context, home, runtime, from_chat=True, existing_customer=False) as (page, device, _):
        chat = page.locator(".chat-private")
        rows = chat.locator(".person")
        editor = chat.locator(".compose").get_by_label("回复草稿", exact=True)
        page.set_viewport_size({"width": 390, "height": 760})
        with workspace(home) as peer:
            for phrase in ("First reply", "Next reply"):
                peer("web.phrases", account="A", generation=1, operation="add", body=phrase)
        device.emit("private-directory", chats=[dict(phone=CONTACT, at=int(time()))])
        expect(rows).to_be_visible()
        expect(chat.locator(".chat-sync")).to_contain_text("1 个会话")
        expect(rows).to_contain_text("等待同步消息")
        rows.click()
        expect(chat.locator(".messages")).to_contain_text("可以先发消息")
        shortcuts = chat.locator(".reply-shortcuts")
        click("First reply", shortcuts)
        expect(editor).to_have_value("First reply")
        expect(shortcuts).to_have_count(0)
        assert not device.commands("send")
        page.set_viewport_size({"width": 1280, "height": 760})
        expect(editor).to_be_focused()
        if shots:
            page.screenshot(path=shots / "directory.png")
        click("在线发送", chat)
        grant_dialog = page.get_by_role("dialog", name="开启在线回复")
        grant_dialog.get_by_label("允许本次连接逐条发送").check()
        click("开启在线回复", grant_dialog)
        expect(grant_dialog).not_to_be_visible()
        click("在线发送", chat)
        review = page.get_by_role("dialog", name="在线发送一条回复")
        expect(review).to_contain_text(CONTACT)
        expect(review).to_contain_text(SELF)
        expect(review.get_by_text("我已核对聊天记录，仍需重复发送")).to_have_count(0)
        review.get_by_label("我已核对发件账号、收件号码和内容").check()
        click("确认发送这一条", review)
        command, = until(lambda: device.commands("send") or page.wait_for_timeout(50))
        assert command["phone"] == CONTACT and command["text"] == "First reply"
        device.private(command["text"], key=command["id"], outgoing=True, ack=2)
        device.emit("private-sent", id=command["id"])
        expect(editor).to_have_value("")
        click("First reply", shortcuts)
        click("在线发送", chat)
        repeat = review.get_by_label("我已核对聊天记录，仍需重复发送")
        expect(repeat).not_to_be_checked()
        review.get_by_label("我已核对发件账号、收件号码和内容").check()
        confirm = review.get_by_role("button", name="确认发送这一条")
        expect(confirm).to_be_disabled()
        repeat.check()
        expect(confirm).to_be_enabled()
        if shots:
            page.screenshot(path=shots / "repeat-review.png")
        click("保留草稿", review)
        expect(editor).to_have_value("First reply")
        assert len(device.commands("send")) == 1
        editor.fill("")
        click("Next reply", shortcuts)
        device.private("Hi")
        expect(chat.locator(".messages")).to_contain_text("Hi")
        expect(rows).to_have_count(1)
        expect(editor).to_have_value("Next reply")
        expect(editor).to_be_focused()
        with workspace(home) as peer:
            assert peer("workspace.snapshot")["customerCount"] == 0
            group_customer(peer, "同号客户", CONTACT)
        click("打开已关联会话", chat)
        expect(chat.locator(".chat-center h2")).to_have_text("同号客户")
        expect(editor).to_have_value("Next reply")
        expect(chat.locator(".messages .message")).to_have_count(2)
        expect(rows).to_have_count(1)
        expect(shortcuts).to_have_count(0)
        editor.fill("")
        click("First reply", shortcuts)
        expect(editor).to_have_value("First reply")
        click("在线发送", chat)
        expect(review).to_contain_text("同号客户")
        expect(review).to_contain_text(SELF)
        expect(review).to_contain_text(CONTACT)
        expect(repeat).not_to_be_checked()
        review.get_by_label("我已核对发件账号、收件号码和内容").check()
        expect(confirm).to_be_disabled()
        repeat.check()
        confirm.click()
        again = until(lambda: device.commands("send")[1:] or page.wait_for_timeout(50))[0]
        assert again["phone"] == CONTACT and again["text"] == "First reply"
        device.private(again["text"], key=again["id"], outgoing=True, ack=2)
        device.emit("private-sent", id=again["id"])
        expect(editor).to_have_value("")
        assert len(device.commands("send")) == 2


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call, runtime)
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        check_ui(browser.new_context(offline=True), home, runtime)
        browser.close()
    print("Directory, first reply, history during review, late CRM match and draft handoff passed.")
