"""New-message assistant UI, real encrypted desktop sessions and a loopback model only."""
import json
import re
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, group_chat, workspace
from desktop import connect, shots
from device_archive import click
from model import service


def check(context, home, peer, model):
    phone = "+12025550180"
    customer = "合成客户甲"
    draft = "原有草稿，请保留"
    question = "明天几点开始营业？"
    answer = dict(summary="客户询问营业时间", priority="普通",
                  followUp="核实明日营业时间", reply="我来帮您确认。")
    model.answer = json.dumps(answer, ensure_ascii=False)
    peer("maintenance.account", operation="bind", code="A", role="assistant", binding="合成设备", scope="all")
    peer("assistant.authorize", account="A", archive=True, model=True)
    thread = group_chat(peer, customer, phone)["threadId"]
    peer("workspace.draft", threadId=thread, text=draft)
    page, process, errors = connect(context, home, secure=True)
    page.set_default_timeout(20000)
    screen = page.locator("[data-screen=automation]")
    dialog = page.locator("dialog[open]")
    indicator = page.get_by_role("button", name="查看运行中的 AI 任务", exact=True)
    pause = screen.get_by_role("button", name="暂停任务", exact=True)

    def unchanged():
        assert not page.evaluate("window.outboundActions")
        assert peer("workspace.snapshot")["customerCount"] == 1
        assert peer("business.tasks")["total"] == 0
        record = peer("workspace.thread", threadId=thread)
        assert record["draft"] == draft
        assert [(m["text"], m["outgoing"]) for m in record["messages"]] == [(question, False)]
        request, = peer("assistant.requests", threadId=thread)["rows"]
        assert request["status"] == "待核对" and answer["reply"] in request["answer"]
        assert len(model.posts) == 1

    try:
        # Detect attempted sends too, even if the offline account would reject them.
        page.evaluate("""() => {
            const dispatch = window.dispatch
            window.outboundActions = []
            window.dispatch = req => {
                if (['send.prepare','send.start','workspace.record','workspace.draft'].includes(req.action))
                    outboundActions.push(req.action)
                return dispatch(req)
            }
        }""")
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=automation]").click()
        click("AI 自动化", screen)
        click("设置来信助手", screen)
        expect(dialog.get_by_label("模型服务", exact=True)).to_have_value("local")
        dialog.get_by_label("本机端口").fill(str(model.server_port))
        dialog.get_by_label("本机模型名称").fill("local-demo:1")
        dialog.get_by_label("调用上限（次）").fill("2")
        expect(dialog.get_by_label("高优先级来信自动安排当天跟进")).not_to_be_checked()
        if shots:
            page.screenshot(path=shots / "ai-inbox-setup.png")
        click("预览授权范围", dialog)
        expect(dialog).to_contain_text("最多 2 次")
        expect(dialog).to_contain_text(f"127.0.0.1:{model.server_port}")
        expect(dialog.locator('input[type="password"]')).to_have_count(0)
        start = dialog.get_by_role("button", name="授权并启动", exact=True)
        consent = dialog.get_by_role("checkbox", name=re.compile("^我同意"))
        expect(consent).not_to_be_checked()
        expect(start).to_be_disabled()
        if shots:
            page.screenshot(path=shots / "ai-inbox-consent.png")
        consent.check()
        start.click()
        expect(dialog).to_have_count(0)
        expect(pause).to_be_enabled()
        assert not model.posts

        # Only the second Bridge records an incoming message. The UI must detect it on its own.
        peer("workspace.record", threadId=thread, text=question, outgoing=False)
        expect(screen).to_contain_text(answer["summary"])
        expect(screen).to_contain_text(answer["followUp"])
        expect(screen).to_contain_text(answer["reply"])
        expect(screen).to_contain_text("普通优先级")
        expect(screen).to_contain_text("已调用 1 / 2 次")
        post, = model.posts
        assert post["model"] == "local-demo:1" and not post["stream"]
        system, user = post["messages"]
        assert system["role"] == "system" and user["role"] == "user"
        assert json.loads(user["content"]) == {"text": question}
        assert all(value not in str(post) for value in (customer, phone, draft))
        unchanged()
        if shots:
            page.screenshot(path=shots / "ai-inbox-result.png")

        click("核对回复", screen)
        review = page.locator("[data-screen=assistant] .as-history details[open]")
        expect(review).to_be_visible()
        expect(review).to_contain_text("待核对")
        expect(review.locator(".as-answer")).to_contain_text(answer["reply"])
        if shots:
            page.screenshot(path=shots / "ai-inbox-review.png")
        expect(indicator).to_be_visible()
        indicator.click()
        click("安排跟进", screen)
        proposal = page.get_by_role("dialog", name="审核助手跟进建议", exact=True)
        expect(proposal).to_contain_text(customer)
        click("预览任务", proposal)
        expect(proposal).to_contain_text(answer["followUp"])
        expect(proposal).to_contain_text("助理 A · 普通优先级")
        expect(proposal.get_by_role("button", name="确认新增 1 项任务")).to_be_enabled()
        if shots:
            page.screenshot(path=shots / "ai-inbox-task-preview.png")
        click("取消", proposal)
        expect(proposal).to_have_count(0)
        page.locator("[data-tab=automation]").click()
        click("AI 自动化", screen)
        pause.click()
        expect(screen.locator(".ai-run")).to_contain_text("已暂停")
        expect(indicator).to_be_hidden()

        # Preview an online task without starting it. A generic sk- key needs
        # explicit destination confirmation, independent of task creation.
        click("设置来信助手", screen)
        dialog.get_by_label("模型服务", exact=True).select_option("OpenAI")
        dialog.get_by_label("OpenAI 模型名称").fill("synthetic-preview")
        dialog.get_by_label("高优先级来信自动安排当天跟进").check()
        click("预览授权范围", dialog)
        expect(dialog).to_contain_text("api.openai.com")
        key = dialog.locator('input[type="password"]')
        key.fill("sk-synthetic-preview")
        destination = dialog.get_by_label("普通 sk- 密钥无法区分服务商")
        tasks = dialog.get_by_label("允许对高优先级来信自动创建")
        expect(destination).not_to_be_checked()
        expect(tasks).not_to_be_checked()
        destination.check()
        consent.check()
        expect(start).to_be_disabled()
        tasks.check()
        expect(start).to_be_enabled()
        key.fill("sk-changed-preview")
        for grant in (destination, consent, tasks):
            expect(grant).not_to_be_checked()
        expect(start).to_be_disabled()
        click("修改设置", dialog)
        expect(key).to_have_count(0)
        click("取消", dialog)
        unchanged()
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as home, workspace(home, create=True) as peer, service() as model, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home, peer, model)
        browser.close()
    print("Inbox consent, scoped local model request, review without sending and pause passed.")
