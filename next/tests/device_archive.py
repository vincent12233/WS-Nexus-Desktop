"""Linked-device archived text consent in a disposable encrypted workspace and offline browser."""
from contextlib import contextmanager
from shutil import which
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, group_customer, workspace
from desktop import connect, shots
from device import CONTACT, OTHER, SELF, grant, poll, rejected
from device_direct import temporary_device, until
from device_history import HistoryDevice, seed_private, request, finish
from direct_groups import FAKE, bind
from seat_online import wait


def check(call, runtime):
    target = seed_private(call)
    bind(call, "B", "assistant")
    bind(call, "S", "support")
    rejected(lambda: call("device.probe", **grant(call, "S"), role="support", transport="device",
                          manage=True, consent=True, scope="rooms", me=SELF, includeArchived=True), "授权|归档")
    blocked = "+12025550127"
    call("maintenance.exclude", phone=blocked[1:], reason="合成排除号码")
    call("registry.save", row=dict(phone=OTHER, device="合成登记", slot="123"))
    registry = call("registry.list")
    single = dict(scope="single", peer=CONTACT)
    all_chats = dict(scope="all", includeArchived=True)
    device = HistoryDevice(runtime)

    def verify(scope):
        device.profile(SELF)
        ticket = call("device.probe", **grant(call), me=SELF, consent=True, **scope)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        assert not device.commands("add") and not device.commands("sync-settings")
        return ticket

    def start(ticket, scope):
        return call("device.start", ticket=ticket, **scope, background=True, confirm=True)

    def rows():
        return call("assistant.pending", account="A", all=True)["rows"]

    def progress():
        state = call("device.list")
        assert not state["errors"], state
        return state["rows"][0]

    def unread():
        return call("workspace.snapshot")["contacts"][0]["unreadMessages"]

    ticket = verify(single)
    start(ticket, single)
    command = until(lambda: device.commands("add"))[0]
    assert command["connectionId"] and command["includeArchived"] is False
    assert not progress()["includeArchived"]
    device.emit("archive-ready")
    device.private("未勾选", archived=True)
    device.private("普通文字", notify=False)
    wait(rows, lambda data: any(r["body"] == "普通文字" for r in data))
    assert len(rows()) == 1 and not rows()[0]["archived"]
    call("device.stop", ticket=ticket)

    # Checking identity does not authorize widening the scope at the second prompt.
    ticket = verify(single)
    rejected(lambda: start(ticket, dict(single, includeArchived=True)), "授权|归档")
    assert not device.commands("add")

    # Live texts and approved files share one conversation. History stays quiet.
    call("assistant.authorize", account="A", archive=True, media=True)
    selected = dict(single, includeArchived=True, media=True)
    ticket = verify(selected)
    start(ticket, selected)
    command = until(lambda: device.commands("add"))[0]
    assert command["connectionId"] and command["includeArchived"] and command["phone"] == CONTACT
    device.private("归档状态未确认", archived=True)
    device.emit("archive-ready")
    assert progress()["media"]
    device.emit("private-media", archived=True, phone=CONTACT, at=int(time()), outgoing=False,
                key="FILE", caption="", mime="text/plain", name="fixture.txt", data="aGk=")
    device.private("范围之外", archived=True, phone=OTHER)
    device.private("指定联系人归档", archived=True)
    wait(progress, lambda item: item["archivedReceived"] == 2)
    assert {r["body"] for r in rows()} == {"指定联系人归档", "普通文字", "[附件]"}
    assert unread() == 1
    call("device.stop", ticket=ticket)

    ticket = verify(all_chats)
    start(ticket, all_chats)
    command = until(lambda: device.commands("sync-settings"))[0]
    assert command["connectionId"] and command["includeArchived"] and progress()["includeArchived"]
    assert not call("send.available", account="A", peer=CONTACT)["available"]
    assert not progress()["media"]
    device.emit("archive-wait")
    wait(progress, lambda item: item["archiveWaiting"])
    device.private("尚未核实", archived=True)
    device.emit("archive-ready")
    wait(progress, lambda item: not item["archiveWaiting"])
    archived = dict(phone=CONTACT, key="OLD", at=int(time()) - 60, body="归档历史", archived=True, outgoing=False)
    device.emit("private-batch", texts=[
        archived, archived, dict(archived, phone=SELF), dict(archived, phone=blocked),
        dict(archived, phone="123456789@g.us"), dict(archived, phone=OTHER, body="台账同号"),
        dict(archived, key="PLAIN", body="普通历史", archived=False, at=archived["at"]+1),
        dict(archived, key="SENT", body="归档回复", outgoing=True)])
    device.private("归档新来信", archived=True)
    state = wait(progress, lambda item: item["added"] >= 5)
    assert (state["archivedReceived"], state["duplicate"], state["pending"]) == (4, 1, 1), state
    assert state["lastHistory"] and state["lastLive"]
    saved = rows()
    assert {r["body"] for r in saved if r["archived"]} == {
        "[附件]", "指定联系人归档", "归档历史", "台账同号", "归档回复", "归档新来信"}
    assert len(saved) == 8 and unread() == 2, saved
    assert {r["phone"] for r in saved if not r["threadId"]} == {OTHER}
    assert not call("assistant.pending", account="B", all=True)["total"]

    # A reconnect must reissue consent for a fresh connection. Late old packets are ignored.
    device.emit("reconnecting")
    device.emit("online")
    renewed = wait(lambda: device.commands("sync-settings"), lambda log: len(log) == 2)[-1]
    assert renewed["includeArchived"] and renewed["connectionId"] != command["connectionId"]
    device.emit("archive-ready", connectionId=command["connectionId"])
    device.private("重连未核实", archived=True)
    device.emit("archive-ready")
    device.private("过期包", archived=True, connectionId=command["connectionId"])
    device.emit("private-batch", texts=[archived])
    device.private("重连后", archived=True)
    device.private("普通新来信")
    wait(unread, lambda count: count == 4)
    state = progress()
    assert (state["archivedReceived"], state["duplicate"], state["added"]) == (5, 2, 7), state
    assert {r["body"] for r in rows()} - {r["body"] for r in saved} == {"重连后", "普通新来信"}
    operation, command = request(call, device, dict(target, ticket=ticket))
    assert command["anchor"]["key"] == "SENT" and command["anchor"]["outgoing"], command["anchor"]
    device.reply(command, ["更早的归档私聊"], archived=True)
    assert finish(call, operation)["added"] == 1
    assert any(row["body"] == "更早的归档私聊" and row["archived"] for row in rows())
    assert unread() == 4
    call("assistant.authorize", account="A", archive=False)
    device.private("撤权后", archived=True)
    wait(lambda: call("device.list"), lambda result: not result["rows"])
    rejected(lambda: verify(all_chats), "归档|授权")
    assert len(rows()) == 11 and call("workspace.snapshot")["customerCount"] == 1
    assert call("registry.list") == registry


def click(label, scope):
    scope.get_by_role("button", name=label, exact=True).click()


@contextmanager
def opened_device(context, home, runtime, from_chat=False, existing_customer=True, media=False):
    """Start an explicitly approved all-private connection for offline UI checks."""
    with workspace(home, create=True) as call:
        if from_chat:
            if existing_customer:
                group_customer(call, "客户中心原档", OTHER)
            bind(call, "A", "assistant")
            call("assistant.authorize", account="A", archive=True, media=media)
        else:
            seed_private(call)
    device = HistoryDevice(runtime).profile(SELF)
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    expect.set_options(timeout=20000)
    dialog = page.get_by_role("dialog", name="接收私聊 · A")
    account = page.locator("[data-screen=accounts] tr").filter(has_text="测试设备-A")

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        if from_chat:
            page.locator("[data-tab=chat]").click()
            click("登录 WhatsApp 并同步私聊", page)
            expect(dialog.get_by_label("接收范围")).to_have_value("all")
        else:
            click("更多模块", page)
            page.locator("[data-launch=accounts]").click()
            click("设备登录", account)
        expect(dialog).to_contain_text("所选私聊统一接收")
        dialog.get_by_label("本人登录号码").fill(SELF)
        if media:
            dialog.get_by_label("本次允许媒体附件").check()
        if not from_chat:
            dialog.get_by_label("接收范围").select_option("all")
        if shots:
            page.screenshot(path=shots / "archive-permission.png")
        dialog.get_by_label("我允许检查此会话的登录身份").check()
        click("核对身份", dialog)
        expect(dialog).to_contain_text("含已归档私聊")
        expect(dialog.get_by_label("允许逐条发送")).not_to_be_checked()
        expect(dialog.get_by_role("button", name="开始接收")).to_be_disabled()
        assert not device.commands("sync-settings")
        expect(dialog.get_by_label("对照客户中心生成补档建议")).to_be_checked()
        if from_chat:
            expect(dialog.get_by_label("匹配后自动补空")).to_be_checked()
        dialog.get_by_label("我确认这是助理 A 的账号").check()
        click("开始接收", dialog)
        connection = page.locator(".device-list")
        expect(connection).to_contain_text("仅接收")
        expect(connection).to_contain_text("全部可用私聊")
        assert until(lambda: device.commands("sync-settings"))[0]["includeArchived"]
        device.emit("archive-ready")
        yield page, device, errors
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


def check_ui(context, home, runtime):
    with opened_device(context, home, runtime) as (page, device, _):
        connection = page.locator(".device-list")
        device.private("仅归档文字", archived=True)
        expect(connection).to_contain_text("新增 1 条")
        expect(connection).not_to_contain_text("其中已归档文字")
        if shots:
            page.screenshot(path=shots / "device-archive.png")
        click("停止连接", connection)
        expect(connection).to_have_count(0)
        click("设备登录", page.locator("[data-screen=accounts] tr").filter(has_text="测试设备-A"))
        expect(page.get_by_label("同时接收已归档私聊文字")).to_have_count(0)
        page.keyboard.press("Escape")
        click("更多模块", page)
        page.locator("[data-launch=enrich]").click()
        click("归档核对", page.locator("[data-screen=enrich]"))
        click("原文", page.locator(".as-coverage tr").filter(has_text=CONTACT))
        evidence = page.locator(".as-originals .as-evidence")
        expect(evidence).to_contain_text("仅归档文字")
        expect(evidence).not_to_contain_text("已归档来源")


def check_waiting_reply(context, home, runtime):
    """Start with zero customers and reconcile a conversation only after a roster match."""
    with opened_device(context, home, runtime, from_chat=True, existing_customer=False, media=True) as (page, device, _):
        chat = page.locator(".chat-private")
        messages = chat.locator(".messages")
        editor = chat.locator(".compose").get_by_label("回复草稿", exact=True)
        rows = chat.locator(".person")
        now = int(time())
        device.private("Hi there", key="PEER01", at=now-120)
        rows.filter(has_text=CONTACT).click()
        expect(messages).to_contain_text("Hi there")
        expect(rows.filter(has_text=CONTACT).get_by_label("未读 1")).to_have_count(0)
        editor.fill("Which city?")
        device.private("另一个号码", phone=OTHER, at=now-110)
        unread = rows.filter(has_text=OTHER).get_by_label("未读 1")
        expect(unread).to_be_visible()
        click("未读 1", chat.locator(".people"))
        expect(rows).to_have_count(1)
        expect(unread).to_be_visible()
        click("查看全部", chat.locator(".people"))
        expect(rows).to_have_count(2)
        expect(editor).to_have_value("Which city?")
        rows.filter(has_text=OTHER).click()
        expect(messages).to_contain_text("另一个号码")
        expect(unread).to_have_count(0)
        expect(editor).to_have_value("")
        editor.fill("Their own draft")
        rows.filter(has_text=CONTACT).click()
        expect(editor).to_have_value("Which city?")

        # Enabling replies must not submit an unlinked draft.
        click("在线发送", chat)
        grant = page.get_by_role("dialog", name="开启在线回复")
        grant.get_by_label("允许本次连接逐条发送").check()
        click("开启在线回复", grant)
        expect(grant).not_to_be_visible()
        expect(chat.locator(".compose")).to_contain_text("回车核对发送")
        expect(editor).to_have_value("Which city?")
        click("引用回复", messages.locator(".message").filter(has_text="Hi there"))
        click("在线发送", chat)
        send = page.get_by_role("dialog", name="在线发送一条回复")
        expect(send).to_contain_text(CONTACT)
        expect(send).to_contain_text(SELF)
        expect(send.locator(".chat-quote")).to_contain_text("Hi there")
        expect(send.get_by_label("待发送内容")).to_have_value("Which city?")
        send.get_by_label("我已核对发件账号、收件号码和内容").check()
        assert not device.commands("send")
        click("确认发送这一条", send)
        command, = until(lambda: device.commands("send") or page.wait_for_timeout(50))
        assert command["phone"] == CONTACT and command["text"] == "Which city?"
        assert command["quote"] == dict(id="PEER01", outgoing=False, text="Hi there")
        expect(editor).not_to_be_editable()
        device.private("等待回执期间的来信", at=now-90)
        expect(messages).to_contain_text("等待回执期间的来信")
        rows.filter(has_text=OTHER).click()
        expect(editor).to_have_value("Their own draft")
        expect(editor).to_be_editable()
        expect(rows.filter(has_text=CONTACT)).to_contain_text("发送中")
        rows.filter(has_text=CONTACT).click()
        expect(editor).to_have_value("Which city?")
        expect(editor).not_to_be_editable()
        device.private(command["text"], key=command["id"], outgoing=True, ack=3, at=now-60)
        device.emit("private-sent", id=command["id"])
        expect(editor).to_have_value("")
        device.private(command["text"], key=command["id"], outgoing=True, ack=1, at=now-60)
        device.private("Delhi", at=now-40)
        expect(messages).to_contain_text("Delhi")
        expect(messages.get_by_text("Which city?", exact=True)).to_have_count(1)
        expect(messages.locator(".chat-receipt")).to_have_text("已读")
        chat.locator(".compose input[type=file]").set_input_files(
            dict(name="receipt.txt", mimeType="text/plain", buffer=b"hi"))
        expect(chat.locator(".chat-pending-file")).to_contain_text("receipt.txt")
        click("在线发送", chat)
        expect(send).to_contain_text("receipt.txt")
        expect(send).to_contain_text(CONTACT)
        send.get_by_label("我已核对发件账号、收件号码和内容").check()
        assert not device.commands("media-send")
        click("确认发送这一条", send)
        upload, = until(lambda: device.commands("media-send") or page.wait_for_timeout(50))
        assert (upload["phone"], upload["name"], upload["data"]) == (CONTACT, "receipt.txt", "aGk=")
        device.emit("private-uploaded", id=upload["id"], at=now-20)
        expect(chat.locator(".chat-pending-file")).to_have_count(0)
        expect(messages).to_contain_text("receipt.txt")
        editor.fill("Next reply")
        rows.filter(has_text=OTHER).click()
        expect(editor).to_have_value("Their own draft")
        rows.filter(has_text=CONTACT).click()
        expect(editor).to_have_value("Next reply")

        with workspace(home) as peer:
            assert peer("workspace.snapshot")["customerCount"] == 0
            assert peer("assistant.pending", account="A", phone=CONTACT)["total"] == 5
            assert peer("assistant.facts")["total"] == 0
            target = group_customer(peer, "后续核实的客户", CONTACT)
            # No manual analyze or link command. The match itself supplies the evidence.
            assert peer("workspace.snapshot")["customerCount"] == 1
            remaining, = peer("assistant.pending", account="A")["rows"]
            assert remaining["phone"] == OTHER
            fact, = peer("assistant.facts", done=True)["rows"]
            assert fact["customerId"] == target["id"] and fact["question"] == "Which city?"
            assert fact["account"] == "A" and fact["suggestion"] == fact["city"] == "Delhi"
            assert fact["batched"] and fact["result"] == "accept"
            history = peer("workspace.thread", threadId=fact["threadId"])
            assert history["draft"] == "Next reply"
            assert [row["text"] for row in history["messages"]] == [
                "Hi there", "等待回执期间的来信", "Which city?", "Delhi", "[附件]"]
            assert history["messages"][2]["delivery"] == "已读"
            file = history["messages"][-1]
            assert file["filename"] == "receipt.txt"
            assert peer("assistant.file", account="A", threadId=fact["threadId"], customerId=target["id"],
                        id=file["id"])["data"] == "aGk="
        click("打开已关联会话", chat)
        expect(chat.locator(".chat-center h2")).to_have_text("后续核实的客户")
        expect(editor).to_have_value("Next reply")
        expect(messages.get_by_text("Which city?", exact=True)).to_have_count(1)
        expect(messages.locator(".message").filter(has_text="Which city?")).to_contain_text("已读")
        expect(messages).to_contain_text("receipt.txt")
        expect(chat.locator(".details dl")).to_contain_text("Delhi")

        # An unread message on the other number must survive linkage without stealing focus.
        device.private("稍后再聊", phone=OTHER)
        expect(unread).to_be_visible()
        with workspace(home) as peer:
            before = peer("workspace.snapshot")
            assert before["customerCount"] == before["unreadCount"] == 1
            second = group_customer(peer, "第二位客户", OTHER)
            after = peer("workspace.snapshot")
            assert after["customerCount"] == 2 and after["waitingCount"] == 0 and after["unreadCount"] == 1
            row, = [item for item in after["contacts"] if item["unread"]]
            assert row["id"] == second["id"] and row["unreadMessages"] == 1
            assert peer("workspace.thread", threadId=row["threadId"])["draft"] == "Their own draft"
        expect(rows.filter(has_text="第二位客户").get_by_label("未读 1")).to_be_visible()
        expect(editor).to_have_value("Next reply")
        assert len(device.commands("send")) == len(device.commands("media-send")) == 1


def check_chat_sync(context, home, runtime):
    with opened_device(context, home, runtime, from_chat=True) as (page, device, _):
        chat = page.locator(".chat-private")
        assert device.commands("sync-settings")[0]["initialSync"]
        device.emit("private-sync", result="requested")
        expect(chat).to_contain_text("已请求手机历史")
        page.set_viewport_size({"width": 640, "height": 780})
        device.emit("private-batch", texts=[dict(phone=CONTACT, key="first", body="手机历史",
                                                 outgoing=False, at=int(time()) - 120, archived=True)])
        device.emit("private-sync", result="received")
        # First sync reveals the list once. Closing it must preserve manual navigation.
        expect(chat.locator(".person").filter(has_text="手机历史")).to_be_visible()
        click("关闭浮层", chat)
        click("请选择会话", chat)
        chat.locator(".person").filter(has_text="手机历史").click()
        expect(chat.locator(".messages")).to_contain_text("手机历史")
        device.private("在线新消息")
        expect(chat.locator(".messages")).to_contain_text("在线新消息")
        expect(chat.locator(".chat-waiting")).to_be_visible()
        expect(chat.get_by_label("回复草稿", exact=True)).to_be_editable()
        page.set_viewport_size({"width": 1440, "height": 900})
        now = int(time())
        device.private("您的职业是什么？", phone=OTHER, outgoing=True, at=now-30)
        device.private("教师", phone=OTHER, at=now-10)
        chat.locator(".person").filter(has_text="客户中心原档").click()
        expect(chat.locator(".messages")).to_contain_text("教师")
        editor = chat.locator("textarea[data-chat-draft]")
        editor.fill("Thank you")
        # Review a directory-only sync and retry without leaving this conversation.
        device.emit("private-sync", result="empty")
        sync = chat.locator(".chat-sync")
        expect(sync).to_contain_text("历史需核对")
        sync.click()
        status = page.get_by_role("dialog", name="WhatsApp 同步状态")
        expect(status).to_contain_text("手机未返回可用私聊消息")
        click("重试历史", status)
        assert not device.commands("desktop-retry-sync")
        click("确认重试", status)
        until(lambda: device.commands("desktop-retry-sync") or page.wait_for_timeout(50))
        click("返回会话", status)
        expect(editor).to_have_value("Thank you")
        device.emit("private-sync", result="received")
        device.emit("private-batch", texts=[dict(phone=OTHER, key="older", body="此前的消息",
                                                 outgoing=False, at=now-60)])
        expect(chat.locator(".messages")).to_contain_text("此前的消息")
        device.private("还有一件事", phone=OTHER)
        expect(chat.locator(".messages")).to_contain_text("还有一件事")
        expect(editor).to_have_value("Thank you")
        click("在线发送", chat)
        enable = page.get_by_role("dialog", name="开启在线回复")
        expect(enable.get_by_role("button", name="开启在线回复")).to_be_disabled()
        enable.get_by_label("允许本次连接逐条发送").check()
        click("开启在线回复", enable)
        expect(chat).to_contain_text("已连接 · 可核对发送")
        expect(editor).to_have_value("Thank you")
        editor.press("Enter")
        send = page.get_by_role("dialog", name="在线发送一条回复")
        send.get_by_label("我已核对发件账号、收件号码和内容").check()
        assert not device.commands("send")
        click("确认发送这一条", send)
        command, = until(lambda: device.commands("send") or page.wait_for_timeout(50))
        assert command["phone"] == OTHER and command["text"] == "Thank you"
        # No acknowledgement yet. The user must be able to read new messages
        # and switch threads without submitting the pending reply twice.
        expect(send).not_to_be_visible()
        expect(chat.locator(".compose")).to_contain_text("发送中")
        expect(editor).not_to_be_editable()
        device.private("发送期间的消息", phone=OTHER)
        expect(chat.locator(".messages")).to_contain_text("发送期间的消息")
        chat.locator(".person").filter(has_text="在线新消息").click()
        expect(chat.locator(".messages")).to_contain_text("在线新消息")
        expect(chat.locator(".person").filter(has_text="客户中心原档")).to_contain_text("发送中")
        chat.locator(".person").filter(has_text="客户中心原档").click()
        expect(editor).to_have_value("Thank you")
        expect(editor).not_to_be_editable()
        device.private("Thank you", phone=OTHER, key=command["id"], outgoing=True, ack=3)
        device.emit("private-sent", id=command["id"])
        expect(editor).to_have_value("")
        expect(chat.locator(".messages")).to_contain_text("发送期间的消息")
        expect(chat.locator(".messages").get_by_text("Thank you", exact=True)).to_have_count(1)
        assert len(device.commands("send")) == 1
        # A lost submission result never triggers a retry or clears the draft.
        editor.fill("Check on phone")
        click("在线发送", chat)
        send.get_by_label("我已核对发件账号、收件号码和内容").check()
        click("确认发送这一条", send)
        pending, = until(lambda: device.commands("send")[1:] or page.wait_for_timeout(50))
        device.emit("private-command-error", id=pending["id"], dispatched=True)
        expect(editor).to_be_editable()
        expect(editor).to_have_value("Check on phone")
        expect(chat.locator(".seat-warning")).to_contain_text("禁止重发")
        click("在线发送", chat)
        verify = page.get_by_role("dialog", name="核对上次发送")
        expect(verify.get_by_role("button", name="确认发送这一条")).to_have_count(0)
        verify.get_by_label("手机确认未发出", exact=False).check()
        verify.get_by_label("我已核对发件账号、收件号码和内容").check()
        click("登记结果", verify)
        expect(verify).not_to_be_visible()
        expect(editor).to_have_value("Check on phone")
        assert len(device.commands("send")) == 2
        click("核对补档建议", chat)
        review = page.locator("[data-screen=enrich] tbody tr")
        expect(review).to_have_count(1)
        expect(review).to_contain_text("客户中心原档")
        expect(review).to_contain_text("教师")
        with workspace(home) as peer:
            assert peer("workspace.snapshot")["customerCount"] == 1
            assert peer("assistant.pending", account="A")["total"] == 2


if __name__ == "__main__":
    # Media-enabled assistants also request a portrait in the background.
    with temporary_device(FAKE.replace("'desktop-retry-sync'", "'desktop-retry-sync','media-send','desktop-contact'")) as runtime:
        with TemporaryDirectory() as home, workspace(home, create=True) as call:
            check(call, runtime)
        with TemporaryDirectory() as home, sync_playwright() as playwright:
            browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
            check_ui(browser.new_context(offline=True), home, runtime)
            with TemporaryDirectory() as fresh:
                check_chat_sync(browser.new_context(offline=True), fresh, runtime)
            with TemporaryDirectory() as fresh:
                check_waiting_reply(browser.new_context(offline=True, viewport=dict(width=1440, height=900)), fresh, runtime)
            browser.close()
    print("Archived and live chats, unlinked replies, quotes, media, receipts, automatic linkage and fill passed.")
