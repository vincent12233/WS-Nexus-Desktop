"""Offline provider picker and review. Network operations end at the test's in-page mock."""
import shutil
from tempfile import TemporaryDirectory
from playwright.sync_api import expect, sync_playwright
from capture import group_chat, PASSWORD, workspace
from desktop import connect, shots


def check(context, home, peer):
    thread = group_chat(peer, account="A", name="合成会话", phone="+12025550125")["threadId"]
    peer("assistant.authorize", account="A", model=True)
    peer("workspace.record", threadId=thread, text="Sample for review", outgoing=False)
    page, process, errors = connect(context, home)
    page.set_default_timeout(18000)
    area = page.locator("[data-screen=assistant]")
    modal = page.locator("dialog[open]")

    def click(name, scope=area):
        scope.get_by_role("button", name=name, exact=True).click()

    try:
        # Even on a UI regression, no discovery or completion reaches a provider.
        page.evaluate("""() => {
          const local=window.dispatch
          window.attempts=[]
          window.dispatch=async req=>{
            if(!['model.discover','model.start'].includes(req.action))return local(req)
            const {provider,confirmRemote,confirm,confirmHost}=req.args
            window.attempts.push([req.action,provider,confirmRemote,confirm,confirmHost])
            return req.action==='model.discover'
              ?{id:req.id,result:{phase:'done',models:['synthetic-test']}}
              :{id:req.id,error:'测试已拦截'}
          }
        }""")
        page.locator(".entry input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=assistant]").click()
        click("通用问答")
        expect(area.locator('option[value="remote"]')).to_have_count(0)
        click("会话摘要")
        area.get_by_label("处理方式").select_option("remote")
        provider = area.get_by_label("在线服务商")
        expect(provider.locator("option")).to_have_count(5)
        provider.select_option("Gemini")
        expect(area).to_contain_text("generativelanguage.googleapis.com")
        click("查询模型列表")
        lookup = area.get_by_label("查询用 API 密钥")
        lookup.fill("synthetic-only")
        provider.select_option("OpenAI")
        expect(area).to_contain_text("api.openai.com")
        click("查询模型列表")
        expect(lookup).to_have_value("")
        lookup.fill("sk-fixture")
        destination = area.get_by_label("密钥属于 OpenAI")
        expect(destination).not_to_be_checked()
        expect(area.get_by_role("button", name="只查模型列表")).to_be_disabled()
        destination.check()
        lookup.fill("sk-changed")
        expect(destination).not_to_be_checked()
        destination.check()
        click("只查模型列表")
        area.get_by_label("可用模型").select_option(label="synthetic-test")
        expect(area.get_by_label("模型名称")).to_have_value("synthetic-test")
        expected = [["model.discover", "OpenAI", True, True, "api.openai.com"]]
        assert page.evaluate("window.attempts") == expected
        provider.select_option("Groq")
        expect(area.get_by_label("可用模型")).to_have_count(0)
        expect(area.get_by_label("模型名称")).to_have_value("")
        area.get_by_label("模型名称").fill("openai/gpt-oss-20b")
        if shots:
            page.screenshot(path=shots / "model-providers.png")
        click("外发预览")
        expect(modal).to_contain_text("Groq 在线 / openai/gpt-oss-20b")
        click("确认保存待处理请求", modal)
        click("核对在线请求")
        expect(modal).to_contain_text("api.groq.com")
        expect(modal).to_contain_text("Sample for review")
        expect(modal).not_to_contain_text("+12025550125")
        if shots:
            page.screenshot(path=shots / "model-provider-confirm.png")
        key = modal.get_by_label("本次 API 密钥")
        key.fill("not-a-key")
        expect(modal.get_by_role("button", name="仅提交这一项")).to_be_disabled()
        modal.get_by_label("我有权提交这段会话").check()
        click("仅提交这一项", modal)
        expect(modal.get_by_role("alert")).to_contain_text("测试已拦截")
        expect(key).to_have_value("")
        expect(modal.get_by_label("我有权提交这段会话")).not_to_be_checked()
        expected.append(["model.start", "Groq", True, True, ""])
        assert page.evaluate("window.attempts") == expected
        click("取消", modal)
        row = peer("assistant.requests", channel="remote", queue=True)["rows"][0]
        assert row["model"] == "Groq 在线 / openai/gpt-oss-20b" and row["status"] == "待接入"

        provider.select_option("DeepSeek")
        area.get_by_label("模型名称").fill("synthetic-model")
        click("外发预览")
        click("确认保存待处理请求", modal)
        click("核对在线请求", area.locator(".as-history > details").filter(has_text="DeepSeek 在线"))
        key.fill("sk-fixture")
        confirm = modal.get_by_label("我有权提交这段会话")
        destination = modal.get_by_label("密钥属于 DeepSeek")
        confirm.check()
        expect(modal.get_by_role("button", name="仅提交这一项")).to_be_disabled()
        destination.check()
        key.fill("sk-updated")
        expect(destination).not_to_be_checked()
        expect(confirm).not_to_be_checked()
        expect(modal).to_contain_text("仅本次发往 api.deepseek.com")
        destination.check()
        confirm.check()
        click("仅提交这一项", modal)
        expect(modal.get_by_role("alert")).to_contain_text("测试已拦截")
        expected.append(["model.start", "DeepSeek", True, True, "api.deepseek.com"])
        assert page.evaluate("window.attempts") == expected
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as call, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1360, "height": 860}), home, call)
        browser.close()
        print("Provider choices, key isolation, offline catalogue and explicit destination review passed.")
