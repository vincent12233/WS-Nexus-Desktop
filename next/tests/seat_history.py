"""Offline VIP and support histories. Only synthetic local SQLCipher profiles."""
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright

from capture import workspace, PASSWORD
from desktop import connect, shots


ACTION = "assistant.seatHistory"
KNOWN = "+12025550126"
BLOCKED = "+12025550127"


def room(call, role, account, name="周五测试班"):
    call("maintenance.account", operation="bind", role=role, code=account, binding="测试-" + account, scope="all")
    key = dict(role=role, account=account, name=name)
    return dict(**key, **call("assistant.room", **key, op="create"))


def check(home):
    rows = [dict(stamp="2025-06-12 09:30", sender=sender, body=sender + " 的文字  \n换行 ")
            for sender in (KNOWN, "本人", "成员", "成员", BLOCKED)]
    with workspace(home, create=True) as call:
        vip = room(call, "vip", "V")
        support = room(call, "support", "S")
        third = room(call, "third", "T")
        call("customers.save", name="合成客户", phone=KNOWN)
        call("registry.save", row=dict(phone=BLOCKED, device="仅登记", slot="003"))
        register = call("registry.list")
        call("maintenance.exclude", phone=BLOCKED[1:], reason="仅测试")
        source = dict(rows=rows, source="a" * 64, order="dmy", self="本人")
        packet = {**source, **vip}
        call(ACTION, **source, **third, op="preview", expect_error="请选择客服")
        call(ACTION, **{**packet, "id": support["id"]}, op="preview", expect_error="群聊归属")
        call(ACTION, **{**packet, "role": "support"}, op="preview", expect_error="不匹配")
        call(ACTION, **{**packet, "rows": rows[:2]}, op="preview", expect_error="三位发言人")
        call(ACTION, **{**packet, "rows": rows + [dict(rows[0], stamp="2025-13-12")]},
             op="preview", expect_error="第 6 条")
        call("assistant.room", **vip, op="draft", text="保留草稿")
        entry = call("assistant.room", **vip, op="record", sender="组员", text="今天的未读", outgoing=False)
        call(ACTION, **packet, op="preview", expect_error="未读")
        call("assistant.room", **vip, op="read", last=entry["messages"][-1]["id"])
        preview = call(ACTION, **packet, op="preview")
        assert (preview["added"], preview["matched"], preview["skipped"]) == (4, 1, [4]), preview
        assert call("automation.batches", account="V")["total"] == 0
        call(ACTION, **packet, op="save", token=preview["token"], expect_error="确认")
        with workspace(home) as other:
            other("maintenance.account", code="V", role="vip", revision=1, operation="pause")
            call(ACTION, **packet, op="save", token=preview["token"], confirm=True, expect_error="停用")
            other("maintenance.account", code="V", role="vip", revision=2, operation="resume")
            call(ACTION, **packet, op="save", token=preview["token"], confirm=True, expect_error="已变化")
        preview = call(ACTION, **packet, op="preview")
        saved = call(ACTION, **packet, op="save", token=preview["token"], confirm=True)
        assert (saved["added"], saved["skipped"], saved["duplicate"]) == (4, 1, 0)
        other = dict(role="vip", account="V", name="另一个群")
        other.update(call("assistant.room", **other, op="create"))
        call(ACTION, **other, **source, op="preview", expect_error="另一个群")
        assert call(ACTION, **other, op="batches")["rows"] == []
        batch, = call(ACTION, **vip, op="batches")["rows"]
        assert (batch["id"], batch["source"], batch["added"], batch["skipped"]) == (saved["batch"], "a" * 12, 4, 1)
        assert call("assistant.room", **support)["messages"] == []
        for changed in [dict(self="成员"), dict(order="mdy")]:
            call(ACTION, **{**packet, **changed}, op="preview", expect_error="上次选择")
        old = call("assistant.room", **vip)
        assert old["draft"] == "保留草稿"
        assert old["messages"][-1]["text"] == "今天的未读"
        assert [m["text"] for m in old["messages"][:-1]] == [row["body"] for row in rows[:4]]
        assert [m["outgoing"] for m in old["messages"][:-1]] == [False, True, False, False]
        latest = call("assistant.rooms", account="V", role="vip")["rooms"][0]
        assert latest["unread"] == 0 and latest["preview"] == "今天的未读"
        assert call("automation.batches", account="V")["rows"][0]["applied"] == 4
        assert call("automation.batches", account="S")["total"] == 0
        assert call("registry.list") == register
        assert call("workspace.snapshot")["customerCount"] == 1
        assert call("assistant.pending", all=True)["total"] == 0
    with workspace(home) as call:
        again = call(ACTION, **packet, op="preview")
        assert again["added"] == 0 and again["duplicates"] == [0, 1, 2, 3]
        partial = dict(packet, rows=rows[1:] + [dict(rows[0], body="新增行")], source="b" * 64)
        review = call(ACTION, **partial, op="preview")
        assert review["added"] == 1 and len(review["duplicates"]) == 3
        call(ACTION, **partial, op="save", confirm=True, token=review["token"])
        assert len(call("assistant.room", **vip)["messages"]) == 6
        call("maintenance.account", operation="revoke", role="vip", code="V", revision=3, confirm=True)
        call(ACTION, **partial, op="preview", expect_error="撤权")
        assert not call("assistant.room", **vip)["enabled"]


def ui(context, home):
    with workspace(home, create=True) as call:
        vip = room(call, "vip", "V")
        room(call, "support", "S")
        third = room(call, "third", "T", "安娜")
        other = dict(role="third", account="T", name="安迪")
        other.update(call("assistant.room", **other, op="create"))
        call("assistant.room", **third, op="record", text="详情\n" * 40, outgoing=False)
        call("customers.save", name="合成客户", phone=KNOWN)
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    dialog = page.get_by_role("dialog", name="导入群聊历史")

    def button(label):
        return page.get_by_role("button", name=label, exact=True)

    def upload(body):
        dialog.get_by_label("群聊 TXT 文件").set_input_files(
            dict(name="周五测试班.txt", mimeType="text/plain", buffer=body.encode()))

    def preview():
        upload(sample)
        dialog.get_by_label("本人在群中的名称").select_option(label="我")
        expect(button("预览群聊")).to_be_disabled()
        dialog.get_by_label("原文件日期顺序").select_option("dmy")
        button("预览群聊").click()
        expect(dialog.locator("tbody tr")).to_have_count(50)

    sample = "\n".join(f"04/06/25, 9:{i:02} AM - {(KNOWN, '我', '小雨')[i % 3]}: 文字{i}" for i in range(52))
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        button("解锁并进入").click()
        # Exercise the first shortcut immediately after the chat tab mounts, before the next frame.
        chat = page.locator('[data-tab="chat"]')
        chat.evaluate("""async button => {
            button.click()
            await Promise.resolve()
            document.body.dispatchEvent(new KeyboardEvent('keydown',{key:'2',altKey:true,bubbles:true}))
        }""")
        expect(page.locator('.chat-switch')).to_have_text('客服群聊')
        page.keyboard.press("Alt+3")
        page.locator(".person").filter(has_text="周五测试班").click()
        button("导入群聊").click()
        search = page.get_by_placeholder("查找历史消息")
        page.keyboard.press("Control+f")
        expect(search).not_to_be_focused()
        upload("\n".join(sample.splitlines()[:2]))
        expect(dialog.get_by_role("alert")).to_contain_text("三位发言人")
        preview()
        expect(dialog).to_contain_text("匹配到 1 位已有客户")
        expect(button("保存 52 条群消息")).to_be_disabled()
        button("下一页").click()
        expect(dialog.locator("tbody tr")).to_have_count(2)
        expect(dialog).to_contain_text("文字51")
        if shots:
            page.screenshot(path=shots / "seat-vip-preview.png")
        dialog.get_by_label("我已获授权").check()
        button("保存 52 条群消息").click()
        expect(dialog).to_have_count(0)
        expect(page.locator(".messages .message").last).to_contain_text("文字51")
        button("更早的消息").click()
        expect(page.locator(".messages .message").first).to_contain_text("文字0")
        button("返回最新").click()
        expect(page.locator(".message")).to_have_count(50)
        pane = page.locator(".messages")
        pane.evaluate("e => e.scrollTop = 0")
        button("回到底部").click()
        expect(button("回到底部")).to_be_hidden()
        expect(page.locator(".message").last).to_be_in_viewport()
        draft = page.get_by_label("回复草稿")
        draft.fill("搜索前的草稿")
        page.keyboard.press("Control+f")
        expect(search).to_be_focused()
        search.fill("文字51")
        search.dispatch_event("keydown", {"key": "Enter", "isComposing": True})
        expect(page.locator(".message mark")).to_have_text("文字51")
        search.fill("文字5")
        search.press("Enter")  # Enter can arrive before the delayed search.
        expect(page.locator(".chat-anchor")).to_contain_text("文字5")
        page.keyboard.press("Escape")
        expect(page.locator(".message mark")).to_have_count(3)
        search.fill("文字")
        button("更早的消息").click()
        expect(page.locator(".message")).to_have_count(2)
        search.press("ArrowDown")
        page.keyboard.press("ArrowDown")
        expect(button("查看上下文").last).to_be_focused()
        page.keyboard.press("Enter")
        expect(page.locator(".chat-anchor")).to_contain_text("文字1")
        expect(pane).to_contain_text("文字0")
        # A pinned hit must stay in view, even if the inbox filter hides this room.
        inbox = page.get_by_label("搜索群聊", exact=True)
        inbox.fill("隐藏本群")
        expect(page.locator(".people")).to_contain_text("没有符合条件的会话")
        with workspace(home) as call:
            call("assistant.room", **vip, op="record", sender="组员", text="定位期间新消息", outgoing=False)
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(button("返回最新")).to_contain_text("1 条未读", timeout=12000)
            expect(inbox).to_be_focused()
            expect(inbox).to_have_value("隐藏本群")
            expect(page.locator(".chat-anchor")).to_be_in_viewport()
            expect(pane).not_to_contain_text("定位期间新消息")
        inbox.fill("")
        button("较新的消息").click()
        expect(pane).to_contain_text("文字51")
        button("返回搜索结果").click()
        expect(search).to_have_value("文字")
        expect(page.locator(".message")).to_have_count(2)
        expect(button("查看上下文").last).to_be_focused()
        expect(draft).to_have_value("搜索前的草稿")
        button("返回最新").click()
        expect(pane).to_contain_text("定位期间新消息")
        expect(page.locator(".person[aria-current] i")).to_have_count(0)
        button("导入群聊").click()
        preview()
        expect(dialog.get_by_role("status")).to_contain_text("重复 52 条")
        expect(button("保存 0 条群消息")).to_be_disabled()
        page.keyboard.press("Escape")
        button("记录来信").click()
        author = page.get_by_placeholder("群内发言人")
        author.fill("VIP 成员")
        incoming = page.get_by_label("来信原文", exact=True)
        incoming.fill("尚未保存的原文")
        page.keyboard.press("Alt+2")
        inbox = page.get_by_label("搜索群聊", exact=True)
        inbox.fill("周五测试班")
        inbox.press("Enter")
        expect(page.locator(".messages")).to_contain_text("暂无消息")
        expect(incoming).to_have_count(0)
        page.keyboard.press("Alt+3")
        inbox.press("ArrowDown")
        expect(page.locator(".person").filter(has_text="周五测试班")).to_be_focused()
        page.keyboard.press("Enter")
        expect(author).to_have_value("VIP 成员")
        expect(incoming).to_have_value("尚未保存的原文")
        button("取消来信").click()
        expect(draft).to_have_value("搜索前的草稿")
        page.keyboard.press("Alt+4")
        person = page.locator(".person").filter(has_text="安娜")
        person.click()
        expect(pane).to_contain_text("详情")
        unread = person.locator("i[aria-label^=未读]")
        expect(unread).to_have_count(0)
        pane.evaluate("e => e.scrollTop = 80")
        expect(button("回到底部")).to_be_visible()
        with workspace(home) as call:
            call("assistant.room", **other, op="record", text="其他会话的新记录", outgoing=False)
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(page.locator(".people")).to_contain_text("其他会话的新记录")
            expect(button("查看最新记录")).to_be_hidden()
            assert pane.evaluate("e => e.scrollTop") == 80
            call("assistant.room", **third, op="record", text="滚动期间来信", outgoing=False)
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(button("查看最新记录")).to_contain_text("1 条未读")
            assert pane.evaluate("e => e.scrollTop") == 80
            button("查看最新记录").click()
            expect(pane).to_contain_text("滚动期间来信")
            expect(unread).to_have_count(0)
            draft.fill("正在回复")
            call("assistant.room", **third, op="record", text="另一个窗口的来信", outgoing=False)
            expect(pane).to_contain_text("另一个窗口的来信", timeout=6000)
            expect(draft).to_be_focused()
            expect(draft).to_have_value("正在回复")
            expect(unread).to_have_count(0)
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)
    with workspace(home) as call:
        messages = call("assistant.room", **vip)
        assert messages["more"] and len(messages["messages"]) == 50
        assert call("automation.batches", account="V")["total"] == 1


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home:
        check(home)
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        expect.set_options(timeout=20000)
        ui(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home)
        browser.close()
    print("VIP and support group TXT: scope, authorization, excluded numbers, overlap, replay, paging, history and draft isolation passed")
