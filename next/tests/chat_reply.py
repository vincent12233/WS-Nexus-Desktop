"""Group-origin profile, private conversation, real Bridge and a loopback model."""
from tempfile import TemporaryDirectory
import shutil

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, group_chat, workspace
from desktop import connect
from model import service


def check(context, home, model, peer):
    customer = group_chat(peer, "合成会话", "+12025550175")
    thread = customer["threadId"]
    peer("workspace.record", threadId=thread, text="明天几点见？", outgoing=False)
    other = peer("workspace.start", customerId=customer["id"], account="B")["threadId"]
    peer("workspace.record", threadId=other, text="其他助理的内容", outgoing=False)
    page, process, errors = connect(context, home)
    page.set_default_timeout(15000)
    modal = page.locator("dialog[open]").last
    chat = page.locator("[data-screen=chat]")
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入").click()
        page.locator("nav [data-page=chat]").click()
        chat.locator(".person").filter(has_text="明天几点见").click()
        draft = chat.get_by_label("回复草稿", exact=True)
        draft.fill("原有草稿")
        chat.get_by_role("button", name="授权 AI", exact=True).click()
        expect(modal.get_by_label("授权账号")).to_have_value("A")
        modal.get_by_label("允许 AI 分析当前助理的私聊").check()
        modal.get_by_role("button", name="保存设置").click()

        def suggest():
            chat.get_by_role("button", name="AI 回复", exact=True).click()
            modal.get_by_label("处理方式").select_option(label="本机模型")
            modal.get_by_label("本机端口").fill(str(model.server_port))
            modal.get_by_label("模型名称").fill("local-demo:1")
            modal.get_by_role("button", name="预览本机请求").click()
            expect(modal).to_contain_text("明天几点见")
            expect(modal).not_to_contain_text("其他助理的内容")
            modal.get_by_role("button", name="保存并核对调用").click()
            modal.get_by_label("我已核实本机服务").check()
            prior = len(model.posts)
            modal.get_by_role("button", name="调用一次").click()
            expect(modal.get_by_label("核对后的回复")).to_have_value(model.answer)
            assert len(model.posts) == prior + 1

        suggest()
        approve = modal.get_by_role("button", name="核对并追加到草稿")
        peer("workspace.draft", threadId=thread, text="另一窗口", expectedDraft="原有草稿")
        approve.click()
        expect(modal.get_by_role("alert")).to_contain_text("草稿已变化")
        assert peer("workspace.thread", threadId=thread)["draft"] == "另一窗口"
        peer("workspace.draft", threadId=thread, text="原有草稿", expectedDraft="另一窗口")
        approve.click()
        expect(draft).to_have_value("原有草稿\n" + model.answer)
        assert len(model.posts) == 1 and "其他助理的内容" not in str(model.posts)
        stored = peer("workspace.thread", threadId=thread)
        assert len(stored["messages"]) == 1 and stored["draft"] == "原有草稿\n" + model.answer
        assert peer("assistant.requests", threadId=thread)["rows"][0]["status"] == "已写草稿"

        suggest()
        peer("workspace.record", threadId=thread, text="改到后天吧", outgoing=False)
        approve.click()
        expect(modal.get_by_role("alert")).to_contain_text("已有新消息")
        assert peer("workspace.thread", threadId=thread)["draft"] == stored["draft"]
        assert peer("assistant.requests", threadId=thread)["rows"][0]["status"] == "待核对"
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=15000)
    with TemporaryDirectory() as home, workspace(home, create=True) as peer, service() as m, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1280, "height": 820}), home, m, peer)
        browser.close()
    print("Chat AI draft, review and account isolation passed.")
