"""Conversation recency and live updates across two isolated desktop processes."""
from datetime import datetime, timedelta
import shutil
from tempfile import TemporaryDirectory
from playwright.sync_api import expect, sync_playwright
from capture import group_customer, PASSWORD, workspace
from desktop import connect


def receive(call, phone, minute, text):
    call("assistant.import", account="A", phone=phone, privateConfirmed=True,
         rows=[dict(stamp="2026-01-03 14:"+minute, body=text, direction="来信", external="item-"+minute)])


def seed(home):
    with workspace(home, create=True) as call:
        call("assistant.authorize", account="A", archive=True)
        group_customer(call, "当前会话", "0960001000")
        group_customer(call, "补收会话", "0960002000")
        call("assistant.import", account="A", phone="0960001000", privateConfirmed=True,
             rows=[dict(stamp=f"2026-01-03 13:{i:02d}", body=f"较早消息 {i}", direction="来信", external=f"prior-{i}")
                   for i in range(14)])
        call("assistant.import", account="A", phone="0960001000", privateConfirmed=True,
             rows=[dict(stamp=f"2026-01-02 {10+i//60:02d}:{i%60:02d}", body=f"历史 {i:03d}", direction="来信",
                        external=f"archive-{i}") for i in range(110)])
        receive(call, "0960001000", "30", "最新来信")
        receive(call, "0960003000", "20", "尚未建档")
        receive(call, "0960002000", "10", "昨天补收的旧消息")
        for args in ({}, {"account":"A"}, {"query":"会话"}, {"category":"进群"}):
            rows = call("workspace.snapshot", **args)["contacts"]
            assert [r["name"] for r in rows] == ["当前会话", "补收会话"], rows
        compact = call("workspace.snapshot", offset=1, limit=1, contactsOnly=True)
        assert set(compact) == {"contacts", "total"} and compact["contacts"][0]["name"] == "补收会话"
        for args in ({}, {"account":"A"}, {"query":"会话"}, {"category":"进群"}, {"unreadOnly":True}):
            for offset in (0, 1):
                result = call("workspace.snapshot", offset=offset, limit=1, inboxPage=True, **args)
                assert result["more"] == (offset == 0) and result["contacts"][0] == rows[offset]


def check(context, home):
    page, process, errors = connect(context, home)
    chat = page.locator(".chat-private")
    rows, messages = chat.locator(".person"), chat.locator(".messages")
    draft = chat.get_by_label("回复草稿", exact=True)
    try:
        # Hold the inbox one update behind the already opened thread.
        page.evaluate("""() => {
            const send=window.dispatch
            window.dispatch=async req=>{
                const reply=await send(req)
                for(const row of reply.result?.contacts??[])if(row.name==='当前会话')row.lastId=0
                return reply
            }
            window.catchUp=()=>{window.dispatch=send; window.dispatchEvent(new Event('focus'))}
        }""")
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入").click()
        page.locator("nav [data-page=chat]").click()
        expect(rows).to_have_count(3)
        expect(rows).to_contain_text(["当前会话", "尚未建档", "补收会话"])
        expect(messages).to_contain_text("最新来信")
        online = chat.get_by_role("button", name="在线发送", exact=True)
        draft.fill("等列表更新")
        expect(online).to_be_disabled()
        draft.press("Control+Enter")
        expect(page.locator("dialog[open]")).to_have_count(0)
        with workspace(home) as peer:
            # A real external commit notifies the inbox even if the initial read has already completed.
            receive(peer, "0960002000", "09", "其他会话历史补收")
            page.evaluate("window.catchUp()")
            expect(online).to_be_enabled(timeout=12000)
            expect(draft).to_have_value("等列表更新")
            draft.fill("正在输入下一句")
            receive(peer, "0960001000", "31", "自动显示来信")
            expect(messages).to_contain_text("自动显示来信", timeout=6000)
            expect(draft).to_be_focused()
            expect(draft).to_have_value("正在输入下一句")
            draft.fill("")
            # Backfill changes the thread without changing the inbox preview or unread count.
            receive(peer, "0960001000", "29", "晚到的历史消息")
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(messages).to_contain_text("晚到的历史消息", timeout=12000)
            expect(rows.first).to_contain_text("自动显示来信")
            expect(draft).to_be_focused()
            messages.evaluate("el=>el.scrollTop=0")
            page.wait_for_function("document.querySelector('.messages').scrollHeight > document.querySelector('.messages').clientHeight")
            receive(peer, "0960001000", "32", "查历史时来信")
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(chat.locator(".chat-latest")).to_contain_text("有新消息", timeout=12000)
            expect(messages).not_to_contain_text("查历史时来信")
            assert messages.evaluate("el=>el.scrollTop") == 0
            messages.evaluate("el=>el.scrollTop=el.scrollHeight")
            expect(messages).to_contain_text("查历史时来信")
            expect(draft).to_be_focused()
            draft.fill("还没写完")
            receive(peer, "0960001000", "28", "编辑期间补收")
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(chat.locator(".chat-latest")).to_contain_text("补收", timeout=12000)
            expect(messages).not_to_contain_text("编辑期间补收")
            expect(draft).to_have_value("还没写完")
            receive(peer, "0960001000", "33", "编辑中来信")
            expect(chat.locator(".chat-latest")).to_contain_text("有新消息", timeout=12000)
            expect(draft).to_have_value("还没写完")
            chat.locator(".chat-latest").click()
            expect(messages).to_contain_text("编辑中来信")
            expect(messages).to_contain_text("编辑期间补收")
            expect(draft).to_have_value("还没写完")
            chat.get_by_role("button", name="查找当前会话").click()
            page.get_by_placeholder("查找原文或译文").fill("自动显示")
            page.locator(".chat-results button").filter(has_text="自动显示来信").click()
            expect(chat.locator(".chat-anchor")).to_contain_text("自动显示来信")
            page.keyboard.press("Control+f")
            search = page.get_by_placeholder("查找原文或译文")
            expect(search).to_be_focused()
            expect(search).to_have_value("自动显示")
            expect(page.locator(".chat-results [aria-current] mark")).to_have_text("自动显示")
            page.get_by_label("开始日期", exact=True).fill("2026-01-02")
            page.get_by_role("button", name="清空查找文字").click()
            expect(search).to_be_focused()
            expect(page.get_by_label("开始日期", exact=True)).to_have_value("2026-01-02")
            search.fill("历史 10")
            expect(page.locator(".chat-results button")).to_have_count(10)
            search.press("ArrowDown")
            page.keyboard.press("ArrowDown")
            page.keyboard.press("Enter")
            expect(chat.locator(".chat-anchor")).to_contain_text("历史 108")
            page.keyboard.press("Control+f")
            # Enter during the restored query must keep the same hit, even before results arrive.
            search.press("Enter")
            expect(search).not_to_be_visible()
            page.keyboard.press("Control+f")
            expect(page.locator(".chat-results [aria-current]")).to_contain_text("历史 108")
            search.fill("历史 007")
            search.press("Enter")
            expect(chat.locator(".chat-anchor")).to_contain_text("历史 007")
            expect(chat.locator(".chat-latest")).to_contain_text("当前为历史上下文")
            receive(peer, "0960001000", "34", "定位期间来信")
            receive(peer, "0960001000", "35", "定位期间第二条")
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(chat.locator(".chat-latest")).to_contain_text("2 条未读", timeout=12000)
            expect(chat.locator(".chat-anchor")).to_be_in_viewport()
            expect(messages).not_to_contain_text("定位期间来信")
            chat.locator(".chat-latest").click()
            expect(messages).to_contain_text("定位期间第二条")
            expect(messages).not_to_contain_text("历史 007")

            # A hit outside the latest page must load its actual bubble before multi-select.
            chat.get_by_role("button", name="会话工具").click()
            dialog = page.locator("dialog[open]")
            dialog.get_by_role("button", name="查找历史").click()
            dialog.locator(".chat-results button").filter(has_text="历史 007").click()
            dialog.get_by_role("button", name="多选消息").click()
            expect(messages.locator(".message.checked")).to_contain_text("历史 007")
            messages.locator(".message").filter(has_text="历史 008").get_by_label("选择消息").check()
            chat.get_by_role("button", name="批量操作", exact=True).click()
            expect(dialog.locator(".as-preview")).to_have_text("历史 007\n历史 008")
            page.keyboard.press("Escape")
            expect(draft).to_have_value("还没写完")
            # Replacing the history after recording a local reply must drop off-page selections.
            draft.press("Enter")
            expect(messages).to_contain_text("还没写完")
            expect(messages).not_to_contain_text("历史 007")
            chat.get_by_role("button", name="更早的消息", exact=True).click()
            expect(messages).to_contain_text("历史 007")
            expect(chat.locator(".chat-selection")).to_have_count(0)
            rows.nth(1).click()
            expect(messages).to_contain_text("尚未建档")
            group_customer(peer, "新关联客户", "0960003000")
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            chat.get_by_role("button", name="打开已关联会话").click(timeout=12000)
            expect(chat.locator(".identity h2")).to_have_text("新关联客户")
            expect(messages).to_contain_text("尚未建档")
            expect(draft).to_have_value("")
            expect(rows).to_contain_text(["当前会话", "新关联客户", "补收会话"])

            # A local incoming note is private to its thread and never becomes an outgoing draft.
            draft.fill("稍后回复")
            chat.get_by_role("button", name="记录来信").click()
            note = chat.get_by_label("客户来信", exact=True)
            note.fill("尚未保存的来信")
            lookup = chat.get_by_label("搜索会话")
            lookup.fill("会话")
            expect(rows).to_have_count(2)
            lookup.press("ArrowDown")
            expect(rows.first).to_be_focused()
            page.keyboard.press("End")
            expect(rows.last).to_be_focused()
            expect(note).to_have_value("尚未保存的来信")
            page.keyboard.press("Enter")
            expect(messages).to_contain_text("其他会话历史补收")
            expect(draft).to_have_value("")
            lookup.fill("新关联")
            lookup.press("Enter")
            expect(note).to_have_value("尚未保存的来信")
            lookup.press("Escape")
            expect(lookup).to_have_value("")
            note.dispatch_event("keydown", {"key":"Escape", "isComposing":True})
            expect(note).to_have_value("尚未保存的来信")
            chat.get_by_role("button", name="取消来信").click()
            expect(draft).to_have_value("稍后回复")

            # A skewed sender clock can keep lastId unchanged after a new local record.
            future = (datetime.now()+timedelta(days=1)).strftime("%Y-%m-%d %H:%M")
            peer("assistant.import", account="A", phone="0960003000", privateConfirmed=True,
                 rows=[dict(stamp=future, body="对方时钟超前", direction="来信", external="ahead")])
            page.evaluate("window.dispatchEvent(new Event('focus'))")
            expect(messages).to_contain_text("对方时钟超前", timeout=12000)
            expect(draft).to_have_value("稍后回复")
            expect(online).to_be_enabled()
            chat.get_by_role("button", name="记录来信").click()
            note.fill("本机补录")
            chat.get_by_role("button", name="保存来信").click()
            expect(messages).to_contain_text("本机补录")
            expect(online).to_be_enabled()
            expect(draft).to_have_value("稍后回复")
            rows.last.click()
            expect(messages).to_contain_text("其他会话历史补收")
            rows.first.click()
            expect(draft).to_have_value("稍后回复")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, sync_playwright() as pw:
        seed(home)
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width":1250,"height":800}), home)
        browser.close()
    print("Chronological inbox, active chat, protected draft, history search and linked handoff passed.")
