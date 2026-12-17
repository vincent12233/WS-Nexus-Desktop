"""Offline private translations with two synthetic accounts, a second writer and a failed file task."""
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_chat
from desktop import connect

ACTION = "assistant.inlineTranslation"
LONG = "Latest message " * 17 + "原文末尾"


def seed(home):
    with workspace(home, create=True) as call:
        customer = group_chat(call, account="A", name="双语客户", phone="+12025550187")
        tid = customer["threadId"]
        plan_target = group_chat(call, account="A", name="批量草稿目标", phone="+12025550188")
        call("workspace.record", threadId=plan_target["threadId"], outgoing=True, text="已读测试")
        identity = dict(threadId=tid, account="A", customerId=customer["id"])
        other = call("workspace.start", customerId=customer["id"], account="B")["threadId"]
        call("workspace.record", threadId=other, outgoing=False, text="Same text")
        call("assistant.authorize", account="A", model=True)
        for text in ["Failed task", "Same text", "Same text", LONG]:
            call("workspace.record", threadId=tid, outgoing=False, text=text)
        first, previous, same, latest = call("workspace.thread", **identity)["messages"]
        call(ACTION, **identity, messageId=first["id"], latest=True, expect_error="最新消息")
        row = dict(identity, messageId=previous["id"])
        proof = call(ACTION, **row)["token"]
        call(ACTION, **row, op="save", token=proof, value="同一句")
        call(ACTION, **row, op="save", token=proof, value="不覆盖", expect_error="未覆盖")
        assert call(ACTION, **identity, messageId=same["id"])["suggestion"] == "同一句"
        bid = call("workspace.thread", threadId=other)["messages"][0]["id"]
        assert not call(ACTION, threadId=other, messageId=bid)["suggestion"]
        call(ACTION, **identity, messageId=bid, expect_error="原文")
        call("workspace.draft", threadId=tid, text="Same text")
        original = call(ACTION, **identity)
        assert not original["suggestion"]
        call("workspace.draft", threadId=tid, text="新稿", expectedDraft="Same text")
        call(ACTION, **identity, op="save", token=original["token"], value="旧稿", expect_error="未覆盖")
        call("assistant.authorize", account="A", model=True, mode="只收")
        call(ACTION, **identity, expect_error="已关闭")
        call("assistant.authorize", account="A", model=True)
        call("workspace.read", **identity, lastId=latest["id"])
        before_file = call(ACTION, **identity)
        attached = call("workspace.attachDraft", **identity, lastId=latest["id"], version=1, phone="+12025550187",
                        generation=call("workspace.thread", **identity)["generation"], expectedDraft="新稿",
                        filename="保留.txt", data="YQ==")["draftFile"]
        call(ACTION, **identity, op="save", token=before_file["token"], value="草稿", expect_error="未覆盖")
        call(ACTION, **identity, op="save", token=call(ACTION, **identity)["token"], value="草稿")
        assert attached == call("workspace.thread", **identity)["draftFile"]
        call("assistant.file", **identity, draft=True, remove=True, expectedFile=attached["token"])
        call("workspace.draft", threadId=tid, text="", expectedDraft="草稿")
        req = dict(identity, mode="翻译", model="TeamoRouter / offline-test", prompt="翻译为中文", messageId=first["id"])
        ticket = call("assistant.request", **req, confirmed=True, preview=call("assistant.preview", **req))
        item = dict(threadId=tid, id=ticket["id"])
        data = call("assistant.replyFile", **item, op="export")
        call("assistant.replyFile", **item, op="import", file=dict(data, error="合成测试失败"))
        another = dict(req, messageId=0, prompt="翻译为中文\nAnother request")
        call("assistant.request", **another, confirmed=True, preview=call("assistant.preview", **another))
        failed = call(ACTION, **identity, op="states")
        assert len(failed) == 1 and failed[0]["status"] == "处理失败"
        return identity, item, data


def check(context, home):
    identity, item, old = seed(home)
    page, process, errors = connect(context, home, secure=True)
    page.set_default_timeout(20000)
    expect.set_options(timeout=20000)
    chat = page.locator("[data-screen=chat]")
    dialog = page.locator("dialog[open]")
    messages = chat.locator(".messages .message")
    draft = chat.get_by_label("回复草稿")

    def click(label, area=dialog):
        area.get_by_role("button", name=label, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("[data-tab=chat]").click()
        chat.get_by_title("双语客户 · 助理 A", exact=True).click()
        expect(messages).to_have_count(4)
        click("翻译最新消息 · 双语客户 · 助理 A", chat)
        expect(dialog).to_contain_text("原文末尾")
        dialog.get_by_label("译文").fill("最新译文")
        click("保存译文")
        expect(messages.last.locator(".translation")).to_have_text("最新译文")
        row = chat.locator(".person[aria-current=true] small")
        expect(row).to_contain_text("最新译文")
        click("隐藏译文", chat)
        expect(row).to_contain_text("Latest message")
        expect(messages.last.locator(".translation")).to_have_count(0)
        click("显示译文", chat)
        expect(row).to_contain_text("最新译文")
        click("复制译文", messages.last)
        assert page.evaluate("navigator.clipboard.readText()") == "最新译文"
        click("修订译文", messages.last)
        dialog.get_by_label("译文").fill("更新译文")
        click("保存修订")
        expect(messages.last.locator(".translation")).to_have_text("更新译文")
        click("修订译文", messages.nth(1))
        dialog.get_by_label("译文").fill("")
        click("确认移除译文")
        expect(messages.nth(1).locator(".translation")).to_have_count(0)
        click("翻译", messages.nth(1))
        dialog.get_by_label("译文").fill("同一句")
        click("保存译文")
        expect(messages.nth(1).locator(".translation")).to_have_text("同一句")
        click("翻译", messages.nth(2))
        expect(dialog.get_by_label("译文")).to_have_value("同一句")
        click("保存译文")
        expect(messages.nth(2).locator(".translation")).to_have_text("同一句")
        click("会话工具", chat)
        click("批量准备草稿")
        dialog.locator(".chat-results button").filter(has_text="批量草稿目标").click()
        dialog.get_by_label("原文", exact=True).fill("Old")
        dialog.get_by_label("手工译文").fill("示例译文")
        dialog.get_by_label("原文", exact=True).fill("New")
        preview = dialog.get_by_role("button", name="预览 1 个草稿")
        expect(preview).to_be_disabled()
        click("已核对，沿用译文")
        preview.click()
        expect(dialog).to_contain_text("示例译文")
        click("关闭")
        draft.fill("  Original draft  ")
        click("翻译草稿", chat)
        dialog.get_by_label("译文").fill("翻译后的草稿")
        click("替换草稿")
        expect(draft).to_have_value("翻译后的草稿")
        click("恢复原稿", chat)
        expect(draft).to_have_value("  Original draft  ")
        click("翻译草稿", chat)
        dialog.get_by_label("译文").fill("可编辑译稿")
        click("替换草稿")
        draft.fill("手工修订")
        expect(chat.get_by_text("恢复原稿")).to_have_count(0)
        click("翻译草稿", chat)
        click("选择模型与语言")
        assistant = page.locator("[data-screen=assistant]")
        expect(assistant.get_by_label("助手输入")).to_have_value("手工修订")
        click("回到原会话", assistant)
        page.set_viewport_size({"width": 390, "height": 844})
        click("翻译失败 · 重试", messages.first)
        expect(dialog).to_contain_text("合成测试失败")
        assert dialog.evaluate("el=>el.scrollWidth<=el.clientWidth+1")
        click("重新准备请求")
        history = assistant.locator(".as-history")
        expect(history.locator("details")).to_have_count(1)
        expect(history).to_contain_text("待接入")
        expect(history).to_contain_text("Failed task")
        click("返回最近对话", history)
        expect(history.locator("details")).to_have_count(2)
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)
    with workspace(home) as peer:
        thread = peer("workspace.thread", **identity)
        assert len(thread["messages"]) == 4 and thread["draft"] == "手工修订"
        assert [m["translation"] for m in thread["messages"]] == ["", "同一句", "同一句", "更新译文"]
        peer("assistant.replyFile", **item, op="import", file=dict(old, answer="旧凭证"), expect_error="不匹配")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1360, "height": 900},
                                  permissions=["clipboard-read", "clipboard-write"]), home)
        browser.close()
    print("Inline latest message, manual review, draft restoration, source isolation and retry passed.")
