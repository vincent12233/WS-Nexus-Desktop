"""Search and preview real encrypted attachments without sending or staging a file."""
import shutil
from base64 import b64encode
from pathlib import Path
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, group_chat, workspace
from desktop import connect, shots


def seed(home):
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", role="assistant", code="A", binding="附件测试", scope="all")
        call("assistant.authorize", account="A", archive=True, media=True)
        other = group_chat(call, "其他会话", "+12025550102")["threadId"]
        thread = group_chat(call, "附件会话", "+12025550101")["threadId"]

        def store(name, content, target=thread):
            call("assistant.file", threadId=target, filename=name, data=b64encode(content).decode(), outgoing=False)

        png = (Path(__file__).resolve().parents[2] / "Assets/NotificationLogo.png").read_bytes()
        store("另一会话.png", png, other)
        store("活动图标.PNG", png)
        store("活动录像.mp4", b"\0\0\0\x14ftypisom")
        store("活动录音.wav", b"RIFF")
        for i in range(52):
            store(f"资料{i}.txt", f"文档内容 {i}".encode())
        call("workspace.draft", threadId=thread, text="保留的草稿")

        def history(**filters):
            return call("assistant.history", threadId=thread, kind="file", **filters)

        assert history()["total"] == 55 and len(history(offset=50)["rows"]) == 5
        assert history(media="document")["total"] == 52
        assert history(media="image", to="2000-01-01")["total"] == 0
        hit = history(media="image", query="图标")["rows"][0]
        assert hit["size"] == len(png) and "data" not in hit and "attachment" not in hit


def check(page):
    def button(label):
        return page.get_by_role("button", name=label, exact=True)

    def snap(name):
        if shots:
            page.mouse.move(1, 1)
            page.screenshot(path=shots / f"media-{name}.png", animations="disabled")

    page.locator("input[name=password]").fill(PASSWORD)
    button("解锁并进入").click()
    page.locator("[data-tab=chat]").click()
    draft = page.locator(".chat-private").get_by_label("回复草稿")
    expect(draft).to_have_value("保留的草稿")
    page.evaluate("""() => {
        const dispatch = window.dispatch
        window.actions = []
        window.dispatch = req => { actions.push(req.action); return dispatch(req) }
    }""")
    button("会话工具").click()
    button("媒体与文件").click()
    results = page.locator(".chat-actions .chat-results button")
    expect(results).to_have_count(50)
    button("下一页").click()
    expect(results).to_have_count(5)
    for label, filename in [("视频", "活动录像.mp4"), ("音频", "活动录音.wav"), ("图片", "活动图标.PNG")]:
        button(label).click()
        expect(results).to_have_count(1)
        expect(results).to_contain_text(filename)
        assert results.inner_text().count(filename) == 1
    field = page.get_by_role("searchbox", name="查找原文、译文或附件名")
    field.fill("图标")
    expect(results.locator("mark")).to_have_text("图标")
    assert "assistant.file" not in page.evaluate("actions")
    snap("filtered")
    field.press("Enter")
    zoom = button("放大查看 · 活动图标.PNG")
    zoom.click()
    button("原始尺寸").click()
    expect(page.locator(".crm-photo.zoom img")).to_be_visible()
    snap("zoom")
    page.keyboard.press("Escape")
    expect(zoom).to_be_focused()
    button("返回查找结果").click()
    expect(results).to_be_focused()
    expect(field).to_have_value("图标")
    button("清空查找文字").click()
    button("文档").click()
    button("下一页").click()
    expect(results).to_have_count(2)
    results.last.click()
    expect(page.locator(".chat-actions pre")).to_have_text("文档内容 0")
    button("返回查找结果").click()
    expect(results).to_have_count(2)
    expect(results.last).to_be_focused()
    button("图片").click()
    expect(results).to_have_count(1)
    results.click()
    button("定位原消息").click()
    page.locator(".message").filter(has_text="活动图标.PNG").get_by_role("button", name="就地预览").click()
    expect(zoom.locator("img")).to_be_in_viewport(ratio=1)
    zoom.press("Enter")
    expect(page.locator(".crm-photo img")).to_be_visible()
    page.keyboard.press("Escape")
    expect(zoom).to_be_focused()
    expect(button("添加草稿附件")).to_be_disabled()
    button("当前为历史上下文 · 返回最新消息").click()
    expect(button("添加草稿附件")).to_be_enabled()
    button("插入常用语或附件").click()
    chooser = page.locator(".chat-actions input[type=file]")
    chooser.set_input_files(dict(name="未提交.txt", mimeType="text/plain", buffer=b"private"))
    add = button("加入当前回复草稿")
    expect(add).to_be_enabled()
    button("常用工具").click()
    button("常用语和附件").click()
    expect(chooser).to_have_value("")
    expect(add).to_be_disabled()
    expect(button("确认记录回复附件")).to_be_disabled()
    page.keyboard.press("Escape")
    expect(draft).to_have_value("保留的草稿")
    assert "send.start" not in page.evaluate("actions")


if __name__ == "__main__":
    with TemporaryDirectory() as home, sync_playwright() as pw:
        seed(home)
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        page, process, errors = connect(browser.new_context(offline=True, locale="zh-CN"), home)
        try:
            check(page)
            assert not [error for error in errors if not error.startswith("blob:")], errors
        finally:
            process.stdin.close()
            process.wait(timeout=10)
            browser.close()
    print("Attachment filters, pagination, preview, focus and draft isolation passed")
