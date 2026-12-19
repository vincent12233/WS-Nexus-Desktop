"""Private inbox with genuine group-created profiles and unlinked messages in an isolated SQLCipher workspace."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, group_customer, workspace
from desktop import connect, shots


def seed(home):
    with workspace(home, create=True) as call:
        group_customer(call, "客户中心甲", "0960001234")
        call("assistant.authorize", account="A", archive=True)
        call("assistant.import", phone="0960001234", account="A", privateConfirmed=True,
             rows=[dict(stamp=f"2026-01-01 16:{i:02d}", external=f"early-{i}", body=f"早些时候 {i}", direction="来信")
                   for i in range(12)])
        for i, (phone, direction, body) in enumerate([
            ("0960001234", "来信", "已折叠的来信"), ("0960001234", "回复", "明天见"),
            ("0960001999", "回复", "你好"), ("0960001999", "来信", "请问何时开课")
        ]):
            call("assistant.import", phone=phone, account="A", privateConfirmed=True, archived=i % 2 == 0,
                 rows=[dict(stamp=f"2026-01-01 17:0{i}", external=f"test-{i}", body=body, direction=direction)])
        snapshot = call("workspace.snapshot")
        assert snapshot["customerCount"] == 1 and snapshot["waitingCount"] == 2


def check(context, home):
    page, process, errors = connect(context, home)
    chat = page.locator("[data-screen=chat]")
    people = chat.locator(".people")
    rows = people.locator(".person")

    def choose(name):
        people.get_by_role("button", name=name, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入", exact=True).click()
        page.locator("nav [data-page=chat]").click()
        expect(rows).to_have_count(2)
        expect(rows.first).to_contain_text("对方：请问何时开课")
        expect(rows.last).to_contain_text("我：明天见")
        expect(rows.locator(".chat-receipt")).to_have_count(0)
        choose("筛选会话")
        people.get_by_label("会话类别").select_option("reply")
        expect(rows).to_have_count(1)
        expect(rows.first).to_contain_text("请问何时开课")
        choose("清除筛选")
        expect(rows).to_have_count(2)
        expect(chat.locator(".messages")).to_contain_text("已折叠的来信")
        expect(chat.get_by_text("新建客户", exact=True)).to_have_count(0)
        if shots:
            page.screenshot(path=shots / "inbox.png")
        messages = chat.locator(".messages")
        messages.evaluate("el=>el.scrollTop=0")
        jump = chat.get_by_role("button", name="回到底部")
        expect(jump).to_be_visible()
        if shots:
            page.screenshot(path=shots / "inbox-scroll.png", animations="disabled")
        jump.click()
        expect(jump).to_be_hidden()
        assert messages.evaluate("el=>el.scrollHeight-el.scrollTop-el.clientHeight<2")
        latest = messages.locator(".message").last
        for action in ("星标", "置顶消息"):
            latest.click(button="right")
            chat.get_by_role("button", name=action, exact=True).click()
            expect(latest.get_by_label("已星标")).to_be_visible()
        expect(latest.locator(".chat-markers")).to_contain_text("置顶")
        assert messages.evaluate("el=>el.scrollHeight-el.scrollTop-el.clientHeight<2")
        if shots:
            page.screenshot(path=shots / "inbox-markers.png", animations="disabled")
        # Pin an unselected CRM conversation without leaving the unlinked thread.
        rows.first.click()
        expect(chat.locator(".chat-waiting")).to_be_visible()
        rows.last.click(button="right")
        expect(people.get_by_role("button", name="置顶会话")).to_be_visible()
        if shots:
            page.screenshot(path=shots / "inbox-menu.png", animations="disabled")
        choose("置顶会话")
        expect(rows.first.get_by_label("已置顶")).to_be_visible()
        expect(chat.locator(".chat-waiting")).to_be_visible()
        if shots:
            page.screenshot(path=shots / "inbox-pinned.png", animations="disabled")
        rows.first.press("Shift+F10")
        expect(people.get_by_role("button", name="取消置顶会话")).to_be_focused()
        page.keyboard.press("Enter")
        expect(rows.last).to_contain_text("客户中心甲")
        rows.last.press("Shift+F10")
        page.keyboard.press("Escape")
        expect(rows.last).to_be_focused()
        expect(chat.locator(".chat-waiting")).to_be_visible()
        choose("待关联")
        expect(rows).to_have_count(1)
        rows.click()
        expect(chat.locator(".chat-waiting")).to_be_visible()
        expect(chat.locator(".message")).to_have_count(2)
        editor = chat.locator(".compose").get_by_label("回复草稿", exact=True)
        expect(editor).to_be_editable()
        editor.fill("还未登录")
        expect(chat.get_by_role("button", name="在线发送", exact=True)).to_be_disabled()
        editor.press("Enter")
        expect(editor).to_have_value("还未登录")
        expect(chat.locator(".message")).to_have_count(2)
        search = chat.get_by_role("button", name="查找当前会话")
        page.keyboard.press("Control+f")
        query = chat.get_by_label("查找待关联消息")
        query.fill("开课")
        page.keyboard.press("Control+f")
        expect(query).to_be_focused()
        expect(query).to_have_value("开课")
        expect(chat.locator(".message")).to_have_count(1)
        expect(chat.locator(".message")).to_contain_text("请问何时开课")
        chat.get_by_label("消息方向").select_option("out")
        expect(chat.locator(".messages")).to_contain_text("没有匹配的消息")
        chat.get_by_label("查找待关联消息").fill("")
        expect(chat.locator(".message")).to_contain_text("你好")
        search.click()
        expect(chat.locator(".message")).to_have_count(2)
        expect(editor).to_have_value("还未登录")
        if shots:
            page.screenshot(path=shots / "waiting.png")
        for category in ("未进群", "报名", "开户", "入金", "跟票"):
            choose(category)
            expect(people.locator(".empty")).to_have_text("暂无会话")
        choose("进群")
        expect(rows).to_have_count(1)
        expect(rows).to_contain_text("客户中心甲")
        rows.click()
        expect(chat.locator(".compose textarea")).to_be_enabled()
        expect(chat.locator(".identity h2")).to_have_text("客户中心甲")
        choose("全部")
        choose("筛选会话")
        people.get_by_label("仅有草稿").check()
        expect(rows).to_have_count(1)
        expect(rows).to_contain_text("待关联")
        expect(rows.locator(".draft-label")).to_have_text("草稿")
        choose("清除筛选")
        expect(rows).to_have_count(2)
        people.get_by_label("搜索会话").fill("096-000 1999")
        expect(rows).to_have_count(1)
        expect(rows).to_contain_text("待关联")
        # A full page of recent unlinked chats must not displace the older CRM thread forever.
        with workspace(home) as peer:
            for i in range(52):
                peer("assistant.import", account="A", privateConfirmed=True, phone=f"09600100{i:02d}",
                     rows=[dict(stamp=f"2026-01-02 13:{i:02d}", external=f"page-{i}", body=f"待匹配{i}", direction="来信")])
        people.get_by_label("搜索会话").fill("")
        expect(rows.first).to_contain_text("待匹配51")
        expect(rows).to_have_count(50)
        first = set(rows.evaluate_all("items=>items.map(x=>x.title)"))
        choose("下一页")
        expect(rows).to_have_count(4)
        expect(rows.last).to_contain_text("客户中心甲")
        assert first.isdisjoint(rows.evaluate_all("items=>items.map(x=>x.title)"))
        choose("所有客户")
        page.locator("nav [data-page=chat]").click()
        expect(rows).to_have_count(4)
        expect(rows.last).to_contain_text("客户中心甲")
        choose("上一页")
        expect(rows.first).to_contain_text("待匹配51")
        # Freeze the older page across both a new message and an interleaved backfill.
        with workspace(home) as peer:
            def receive(rows):
                peer("assistant.import", account="A", phone="0960010051", privateConfirmed=True, rows=rows)
            receive([dict(stamp=f"2026-01-03 12:{i:02d}", external=f"msg-{i}",
                          body=f"已收{i}", direction="来信") for i in range(55)])
            expect(rows.first).to_contain_text("已收54")
            rows.first.click()
            chat.get_by_role("button", name="更早的消息").click()
            expect(messages.locator(".message")).to_have_count(6)
            before = messages.locator(".message").all_text_contents()
            receive([dict(stamp="2026-01-03 12:03", external="older", body="补收", direction="来信"),
                     dict(stamp="2026-01-03 12:56", external="new", body="最新来信", direction="来信")])
            latest = chat.get_by_role("button", name="有新增消息 · 查看最新")
            expect(latest).to_be_visible()
            assert messages.locator(".message").all_text_contents() == before
            latest.click()
            expect(messages).to_contain_text("最新来信")
            messages.evaluate("el=>el.scrollTop=0")
            page.wait_for_function("document.querySelector('.messages.scrolled-away') !== null")
            receive([dict(stamp="2026-01-03 12:57", external="question", body="您的职业是什么？", direction="回复"),
                     dict(stamp="2026-01-03 12:58", external="answer", body="教师", direction="来信")])
            expect(latest).to_be_visible()
            expect(messages).not_to_contain_text("教师")
            latest.click()
            expect(messages).to_contain_text("教师")
            group_customer(peer, "后续匹配", "0960010051")
            chat.get_by_role("button", name="检查本会话补档").click()
            review = page.locator("[data-screen=enrich] tbody tr")
            expect(review).to_have_count(1)
            expect(review).to_contain_text("后续匹配")
            expect(review).to_contain_text("教师")
            assert peer("workspace.snapshot")["customerCount"] == 2
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as tmp, sync_playwright() as pw:
        seed(tmp)
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1250, "height": 800}), tmp)
        browser.close()
    print("Private inbox verified: list, jump to latest, context menu, pinning, keyboard, direction, profile filters, offline pending drafts.")
