"""Synthetic WhatsApp exports only. Exercise the UI, native command channel and encrypted storage."""
import shutil
import tempfile

from roster_ui import group_chat_ui
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots


def check(context, home):
    page, process, errors = connect(context, home)
    page.set_default_timeout(18000)
    expect.set_options(timeout=18000)
    find = page.locator
    dialog = find("dialog[open]")
    panel = find("[data-screen=enrich]")
    phone = panel.get_by_label("对方号码")
    peer = panel.get_by_label("文件中哪位是客户")
    date = panel.get_by_label("原文件日期顺序")
    confirm = panel.get_by_label("我已确认这是助理")
    table = panel.locator("tbody")

    def click(name, within=panel):
        within.get_by_role("button", name=name, exact=True).click()

    def upload(data):
        panel.get_by_label("选择 WhatsApp TXT 文件").set_input_files(
            dict(name="合成私聊.txt", mimeType="text/plain", buffer=data.encode("utf-8")))

    def android(chosen):
        upload(sample)
        peer.select_option(label=chosen)
        phone.fill("0962000010")
        expect(panel.get_by_role("button", name="预览归档")).to_be_disabled()
        date.select_option("dmy")
        click("预览归档")
        expect(table.locator("tr")).to_have_count(4)
        expect(panel.get_by_role("button", name="保存 4 条")).to_be_disabled()
        confirm.check()

    try:
        find("input[name=password]").fill("synthetic-only")
        find("input[name=confirm]").fill("synthetic-only")
        click("创建并进入", page)
        group_chat_ui(page, "合成客户", "0962000010")
        click("会话工具", page)
        click("导入历史", dialog)
        click("WhatsApp 私聊 TXT")
        expect(panel.get_by_role("button", name="预览归档")).to_have_count(0)
        click("开启私聊归档")
        expect(dialog.get_by_label("授权账号")).to_have_value("A")
        dialog.get_by_label("允许导入一对一聊天记录").check()
        click("保存设置", dialog)
        sample = (
            "03/04/25, 9:00 AM - Messages and calls are end-to-end encrypted.\n"
            "03/04/25, 9:01 AM - 本人: How old are you?\n"
            "03/04/25, 9:02 AM - 客户甲: ३५ साल\n"
            "03/04/25, 1:04 PM - 本人: <Media omitted>\n"
            "03/04/25, 1:05 PM - 本人:  第一行  \n 第二行  \n"
            "03/04/25, 1:06 PM - 客户甲: 收到")
        upload(sample+"\n03/04/25, 1:07 PM - You created this group")
        expect(panel.get_by_role("alert")).to_contain_text("群组")
        upload(sample+"\n03/04/25, 1:07 PM - 第三位: hello")
        expect(panel.get_by_role("alert")).to_contain_text("第三位")
        upload(sample.replace("客户甲", "客户乙"))
        peer.select_option(label="客户乙")
        phone.fill("0962000020")
        upload(sample)
        peer.select_option(label="客户甲")
        expect(phone).to_have_value("")
        android("客户甲")
        expect(panel).to_contain_text("将归入客户 · 合成客户")
        expect(table).to_contain_text("2025-04-03 13:05")
        expect(table.locator("tr").first).to_contain_text("回复")
        expect(table.locator("tr").last).to_contain_text("来信")
        assert table.locator("tr").nth(2).locator("td").last.text_content() == " 第一行  \n 第二行  "
        expect(panel.get_by_role("status")).to_contain_text("跳过系统项 1 条、媒体 1 条")
        if shots:
            page.screenshot(path=shots / "private-txt.png")
        click("保存 4 条")
        expect(find(".notice")).to_contain_text("已关联 4 条")
        expect(find(".sidebar [data-page=chat]")).not_to_contain_text("1")
        android("本人")
        click("保存 4 条")
        expect(panel.get_by_role("alert")).to_contain_text("方向不同")
        click("返回修改")
        peer.select_option(label="客户甲")
        date.select_option("mdy")
        click("预览归档")
        expect(panel.get_by_role("status")).to_contain_text("合成私聊.txt")
        expect(panel.get_by_role("status")).to_contain_text("2025-03-04 09:01")
        confirm.check()
        click("保存 4 条")
        expect(panel.get_by_role("alert")).to_contain_text("时间、原文或方向不同")
        click("返回修改")
        android("客户甲")
        click("保存 4 条")
        expect(find(".notice")).to_contain_text("重复 4 条")
        click("归档记录")
        expect(table.locator("tr")).to_have_count(4)
        expect(table).to_contain_text("txt:")
        expect(table).to_contain_text("0962000010")
        panel.locator(".module-tabs button").first.click()
        click("检查私聊问答")
        click("核对")
        expect(dialog).to_contain_text("How old are you?")
        expect(dialog).to_contain_text("३५ साल")
        click("关闭", dialog)
        click("导入私聊")
        click("WhatsApp 私聊 TXT")
        ios = "\n".join(
            f"\u200e[2025/6/12 下午2:{i//60:02}:{i%60:02}] {'我' if i % 2 == 0 else '0962000021'}: 合成行 {i}"
            for i in range(1001))
        upload(ios)
        peer.select_option(label="0962000021")
        expect(phone).to_have_value("0962000021")
        expect(date).to_have_count(0)
        click("预览归档")
        expect(panel).to_contain_text("暂未匹配客户，将存入待关联")
        expect(table.locator("tr")).to_have_count(50)
        click("下一页")
        expect(table.locator("tr").first).to_contain_text("2025-06-12 14:00:50")
        confirm.check()
        click("保存 1001 条")
        expect(find(".notice")).to_contain_text("待关联 1001 条")
        click("待关联")
        expect(panel.locator(".module-pager")).to_contain_text("/ 1001")
        expect(panel.locator("tbody tr").first).to_contain_text("0962000021")
        assert not errors, errors
    except Exception:
        print(errors, find("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as folder, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), folder)
        browser.close()
    print("WhatsApp import, direction checks, replay, review and automatic batch boundaries passed.")
