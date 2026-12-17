"""Run only the loopback model double, with an offline browser and disposable workspace."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import group_chat, PASSWORD, workspace
from desktop import connect
from model import service


def check(context, home, mock, peer):
    thread = group_chat(peer, account="A", name="合成会话", phone="+12025550188")["threadId"]
    peer("assistant.authorize", account="A", model=True)
    peer("workspace.record", threadId=thread, text="incoming text", outgoing=False)
    peer("workspace.draft", threadId=thread, text="原始草稿")
    original = peer("workspace.thread", threadId=thread)

    def prepare(prompt, **args):
        req = dict(model="本机模型 / local-demo:1", mode="翻译" if args else "通用问答",
                   threadId=thread if args else 0, prompt=prompt, **args)
        preview = peer("assistant.preview", **req)
        return peer("assistant.request", **req, confirmed=True, preview=preview)["id"]

    draft = prepare("翻译为英语\n原始草稿", useDraft=True)
    received = prepare("翻译为中文", messageId=original["messages"][0]["id"])
    a, b, c, d = [prepare(f"问题{i}") for i in range(4)]
    online = dict(model="TeamoRouter 在线 / test", mode="翻译", threadId=thread, prompt="翻译为法语\n原始草稿", useDraft=True)
    remote = peer("assistant.request", **online, confirmed=True, preview=peer("assistant.preview", **online))["id"]
    page, process, errors = connect(context, home)
    page.set_default_timeout(30000)
    queue = page.locator("[data-screen=assistant] .as-history")
    modal = page.locator("dialog[open]")

    def button(name, scope=modal):
        return scope.get_by_role("button", name=name, exact=True)

    def box(task):
        return queue.get_by_label(f"选择本机请求 #{task}", exact=True)

    def review(first, second, text, other, retry=False):
        before = len(mock.posts)
        box(first).check()
        expect(button("逐条预览", queue)).to_be_disabled()
        box(second).check()
        button("逐条预览", queue).click()
        expect(modal.locator(".as-preview")).to_contain_text(text)
        expect(button("依次调用 2 项")).to_have_count(0)
        button("已核对，下一项").click()
        expect(modal.locator(".as-preview")).to_contain_text(other)
        button("已核对，查看清单").click()
        run = button("依次调用 2 项")
        expect(run).to_be_disabled()
        allow = modal.get_by_label("我已核实本机服务")
        modal.get_by_label("本机端口").fill("")
        allow.check()
        modal.get_by_label("本机端口").fill(str(mock.server_port))
        expect(allow).not_to_be_checked()
        allow.check()
        automatic = modal.get_by_label("本机服务暂时不可用时")
        expect(automatic).not_to_be_checked()
        if retry:
            automatic.check()
            expect(allow).not_to_be_checked()
            allow.check()
        assert len(mock.posts) == before
        run.click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        button("解锁并进入", page).click()
        button("更多模块", page).click()
        page.locator("[data-launch=assistant]").click()
        button("全部助手任务", queue).click()
        # The external provider is never part of a batch. Preview and cancel without submitting.
        queue.get_by_label("处理渠道").select_option("remote")
        button("核对在线请求", queue).click()
        expect(modal.locator(".as-preview")).to_contain_text("原始草稿")
        key = modal.get_by_label("本次 API 密钥")
        expect(key).to_have_attribute("type", "password")
        key.fill("synthetic")
        expect(button("仅提交这一项")).to_be_disabled()
        modal.get_by_label("我有权提交这段会话").check()
        key.fill("changed")
        expect(button("仅提交这一项")).to_be_disabled()
        button("取消").click()
        button("核对在线请求", queue).click()
        expect(key).to_have_value("")
        button("取消").click()
        assert not mock.posts
        queue.get_by_label("处理渠道").select_option("")
        for task in (a, b, c, d, draft):
            box(task).check()
        expect(box(received)).to_be_disabled()
        queue.get_by_label("处理渠道").select_option("local")
        mock.answer = [502, "合成答复", "合成答复"]
        review(draft, received, "原始草稿", "incoming text", retry=True)
        expect(modal.get_by_role("status")).to_contain_text("第 1 次重试")
        expect(modal).to_have_count(0)
        expect(queue.locator("summary .status").filter(has_text="待核对")).to_have_count(2)
        assert ["原始草稿" in p["messages"][1]["content"] for p in mock.posts] == [True, True, False]
        assert mock.posts[0] == mock.posts[1]
        assert "incoming text" in mock.posts[-1]["messages"][1]["content"]
        after = peer("workspace.thread", threadId=thread)
        assert after["draft"] == original["draft"] and after["messages"] == original["messages"]

        mock.answer = 429
        review(b, a, "问题1", "问题0")
        expect(modal.get_by_role("alert")).to_contain_text("HTTP 429")
        expect(button("依次调用 2 项")).to_have_count(0)
        page.keyboard.press("Escape")
        expect(box(b)).to_have_count(0)
        mock.answer = "停止后不能保存"
        mock.started.clear()
        mock.wait.clear()
        review(c, d, "问题2", "问题3")
        assert mock.started.wait(10)
        button("停止处理").click()
        mock.wait.set()
        expect(modal).to_have_count(0)
        assert len(mock.posts) == 5 and not mock.gets
        states = {r["id"]: r["status"] for r in peer("assistant.requests", queue=True)["rows"]}
        assert states == {remote:"待接入", draft:"待核对", received:"待核对", a:"待接入", b:"处理失败", c:"待接入", d:"待接入"}
        assert not errors, errors
    finally:
        mock.wait.set()
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=30000)
    with TemporaryDirectory() as home, service() as mock, workspace(home, create=True) as peer, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1280, "height": 800}), home, mock, peer)
        browser.close()
    print("Local batch: preview, confirmation, order, review-only results, failure and cancellation passed")
