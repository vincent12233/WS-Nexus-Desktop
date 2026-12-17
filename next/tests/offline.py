"""Offline assistant file exchange, evidence and draft safety with a disposable SQLCipher workspace."""
import json
import shutil
import tempfile

from playwright.sync_api import expect, sync_playwright
from roster_ui import group_chat_ui

from desktop import connect, shots


def check(context, home):
    page, process, errors = connect(context, home)
    page.set_default_timeout(12000)
    expect.set_options(timeout=12000)
    find = page.locator
    dialog = find("dialog[open]")
    assistant = find("[data-screen=assistant]")
    first = assistant.locator(".as-history > details").first
    enrich = find("[data-screen=enrich]")

    def click(name, within=page):
        within.get_by_role("button", name=name, exact=True).click()

    def download(button):
        with page.expect_download() as saved:
            click(button, dialog)
        return json.loads(saved.value.path().read_bytes())

    def upload(data, label="读取答复文件"):
        dialog.get_by_label(label).set_input_files(dict(name="offline.json", mimeType="application/json",
                                                       buffer=json.dumps(data, ensure_ascii=False).encode()))

    def preview():
        assistant.get_by_placeholder("按服务商名称填写").fill("offline-test")
        click("外发预览", assistant)

    def save():
        click("确认保存待处理请求", dialog)
        expect(first).to_contain_text("待接入")
        click("离线文件", first)
        return download("导出请求文件")

    try:
        find("input[name=password]").fill("synthetic-only")
        find("input[name=confirm]").fill("synthetic-only")
        click("创建并进入")
        group_chat_ui(page, "离线核对", "0962000021")
        click("会话工具")
        click("导入历史", dialog)
        click("开启私聊归档", enrich)
        dialog.get_by_label("允许导入一对一聊天记录").check()
        dialog.get_by_label("允许 AI 分析当前助理的私聊").check()
        click("保存设置", dialog)
        expect(dialog).to_have_count(0)
        enrich.get_by_label("对方号码").fill("0962000021")
        entries = ["早期内容", "How long have you been investing?", "३ साल"] + ["合成来信"+str(i) for i in range(11)]
        enrich.locator("textarea").fill("\n".join(
            f"2026-04-06 09:{i:02d},{'回复' if i == 1 else '来信'},m{i},{line}" for i, line in enumerate(entries)))
        click("预览归档", enrich)
        enrich.get_by_label("我已确认这是助理").check()
        click("保存 14 条", enrich)
        expect(enrich.locator("textarea")).to_have_value("")
        click("更多模块")
        find("[data-launch=assistant]").click()
        click("资料提取", assistant)
        preview()
        expect(dialog).to_contain_text("跨段提问")
        expect(dialog).not_to_contain_text("早期内容")
        click("更早一段", dialog)
        expect(dialog).to_contain_text("早期内容")
        click("较新一段", dialog)
        expect(dialog).to_contain_text("跨段提问")
        request = save()
        assert "早期内容" not in request["context"] and "0962000021" not in json.dumps(request)
        upload({**request, "context": "修改原文", "answer": "错误内容"})
        expect(dialog.get_by_role("alert")).to_contain_text("不匹配")
        upload({**request, "error": "合成失败原因"})
        expect(first).to_contain_text("处理失败")
        click("全部助手任务", assistant)
        assistant.get_by_label("任务状态").select_option("处理失败")
        assistant.get_by_label("任务账号").select_option("A")
        expect(first).to_contain_text("合成失败原因")
        click("重新准备请求", first)
        expect(first).to_contain_text("待接入")
        click("离线文件", first)
        upload({**request, "answer": "过期结果"})
        expect(dialog.get_by_role("alert")).to_contain_text("不匹配")
        fresh = download("导出请求文件")
        assert fresh["ticket"] != request["ticket"]
        dialog.locator("summary").click()
        upload(fresh, "选择刚导出的请求文件")
        expect(dialog).to_contain_text("投资年限 · 3 年")
        dialog.locator(".as-choice input").check()
        if shots:
            page.screenshot(path=shots / "offline-evidence.png")
        answer = download("生成答复文件")
        assert answer["fields"] == [dict(question=1, reply=2, field="years", value="3 年")]
        upload(answer)
        expect(first).to_contain_text("待核对")
        click("转入智能补档核对", first)
        expect(first).to_contain_text("已转核对")
        click("继续核对更早一段", first)
        expect(assistant).to_contain_text("接续请求 #")
        click("外发预览", assistant)
        expect(dialog).to_contain_text("早期内容")
        expect(dialog).not_to_contain_text("合成来信")
        click("返回修改", dialog)
        click("查看问答证据", first)
        click("核对", enrich)
        expect(dialog).to_contain_text("离线请求 #")
        expect(dialog).to_contain_text("३ साल")
        expect(dialog).to_contain_text("当前为空")
        click("采纳并更新", dialog)
        expect(dialog).to_have_count(0)
        find("[data-tab=assistant]").click()
        click("翻译", assistant)
        click("检查空白译文", assistant)
        click("准备离线翻译", dialog.locator("form").first)
        preview()
        selected = save()
        upload({**selected, "answer": "合成译文"})
        expect(first).to_contain_text("待核对")
        click("标记已核对", first)
        click("写入原消息译文", first)
        expect(first).to_contain_text("已写译文")
        click("查看原会话", first)
        expect(find(".messages")).to_contain_text("合成译文")
        page.get_by_label("回复草稿").fill("Draft only")
        click("会话工具")
        click("翻译草稿", dialog)
        expect(assistant.get_by_label("助手输入")).to_have_value("Draft only")
        preview()
        draft = save()
        assert draft["context"] == "" and "Draft only" in draft["prompt"]
        upload({**draft, "answer": "草稿译文"})
        click("标记已核对", first)
        click("用译文替换原草稿", first)
        expect(first).to_contain_text("已写草稿")
        click("还原原草稿", first)
        expect(first).to_contain_text("已还原")
        click("查看原会话", first)
        expect(page.get_by_label("回复草稿")).to_have_value("Draft only")
        expect(find(".message")).to_have_count(14)
        assert not errors, errors
    except Exception:
        print(errors, find("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home)
        browser.close()
    print("Offline request transfer, retry, evidence, original translation and draft restoration passed.")
