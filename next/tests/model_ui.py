"""Explicitly confirmed local-model exchange via the desktop UI and a loopback HTTP double."""
from tempfile import TemporaryDirectory
import shutil

from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots
from model import service


def check(context, home, m):
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    area = page.locator("[data-screen=assistant]")
    modal = page.locator("dialog[open]")
    card = area.locator(".as-history > details").first

    def button(title, scope=area):
        return scope.get_by_role("button", name=title, exact=True)

    def start():
        button("核对并调用", card).click()
        expect(modal).to_contain_text("合成问题")
        expect(modal).to_contain_text("转发到第三方")
        allow = modal.get_by_label("我已核实本机服务")
        expect(allow).not_to_be_checked()
        expect(button("调用一次", modal)).to_be_disabled()
        allow.check()
        expect(button("调用一次", modal)).to_be_enabled()

    try:
        page.locator("input[name=password]").fill("isolated-model")
        page.locator("input[name=confirm]").fill("isolated-model")
        button("创建并进入", page).click()
        button("更多模块", page).click()
        page.locator("[data-launch=assistant]").click()
        button("通用问答").click()
        area.get_by_label("处理方式").select_option(label="本机模型")
        area.get_by_label("本机端口").fill(str(m.server_port))
        assert not m.gets and not m.posts
        button("查看本机模型").click()
        area.get_by_label("可用模型").select_option(label="local-demo:1")
        expect(area.get_by_label("模型名称")).to_have_value("local-demo:1")
        assert m.gets == ["/v1/models"] and not m.posts
        area.get_by_label("助手输入").fill("合成问题")
        button("预览本机请求").click()
        expect(modal).to_contain_text("合成问题")
        button("确认保存待处理请求", modal).click()
        expect(card).to_contain_text("待接入")
        expect(button("离线文件", card)).to_have_count(0)
        start()
        assert not m.posts
        modal.get_by_label("本机端口").fill(str(m.server_port + 1))
        expect(button("调用一次", modal)).to_be_disabled()
        page.keyboard.press("Escape")
        expect(modal).to_have_count(0)
        assert not m.posts
        start()
        modal.get_by_label("本机端口").fill(str(m.server_port))
        modal.get_by_label("我已核实本机服务").check()
        m.wait.clear()
        button("调用一次", modal).click()
        expect(button("停止处理", modal)).to_be_visible()
        assert m.started.wait(10)
        button("停止处理", modal).click()
        m.wait.set()
        expect(modal).to_have_count(0)
        expect(card).to_contain_text("待接入")
        m.answer = 429
        start()
        button("调用一次", modal).click()
        expect(card).to_contain_text("处理失败")
        expect(card).to_contain_text("HTTP 429")
        button("重新准备请求", card).click()
        m.answer = "一份合成答复"
        start()
        if shots:
            page.screenshot(path=shots / "model-confirm.png")
        button("调用一次", modal).click()
        expect(card).to_contain_text("待核对")
        expect(card).to_contain_text(m.answer)
        expect(card).to_contain_text("答复来自本机服务")
        assert len(m.posts) == 3
        if shots:
            page.screenshot(path=shots / "model-review.png")
        button("标记已核对", card).click()
        expect(card).to_contain_text("已核对")
        assert not errors, errors
    finally:
        m.wait.set()
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as home, service() as m, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home, m)
        browser.close()
    print("Local model discovery, second confirmation, cancellation, failure, retry and manual review passed.")
