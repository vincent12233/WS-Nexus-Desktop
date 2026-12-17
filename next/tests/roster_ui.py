"""Create profiles from a synthetic monitored roster, then open their existing CRM records."""
import re

from playwright.sync_api import expect


def click(scope, name):
    scope.get_by_role("button", name=name, exact=True).click()


def open_chat_ui(page, name, phone, account="A", city=""):
    page.locator("nav [data-page=customers]").click()
    number = re.compile(r"[\s()-]*".join(re.findall(r"\d", phone)))
    row = page.locator("[data-screen=customers] tbody tr").filter(has_text=name).filter(has_text=number)
    row.locator(".crm-name").click()
    dialog = page.locator("dialog[open]").last
    expect(dialog.locator(".crm-person")).to_contain_text(name)
    if city:
        click(dialog, "编辑资料")
        dialog.locator("input[name=city]").fill(city)
        click(dialog, "保存档案")
        expect(dialog.locator(".crm-grid")).to_contain_text(city)
    click(dialog, "会话")
    dialog.get_by_label("所属会话").select_option(account)
    click(dialog, "打开本地会话")
    expect(page.locator(".chat-private .chat-center h2")).to_have_text(name)
    expect(page.locator(".chat-private .sender")).to_have_text("助理 " + account)


def group_chat_ui(page, name, phone, account="A", channel="测试群", city=""):
    page.locator("nav [data-page=groups]").click()
    click(page.locator("[data-screen=groups]"), "导入群表")
    dialog = page.locator("dialog[open]").last
    dialog.get_by_label("群组资料").fill(
        "群标识\t群名称\t建档渠道\t姓名\t手机号\n"
        f"ui-roster\t测试群\t{channel}\t{name}\t{phone}")
    click(dialog, "预览")
    expect(dialog).to_contain_text("新建档案 1")
    click(dialog, "确认写入 1 行")
    expect(dialog).not_to_be_visible()
    open_chat_ui(page, name, phone, account, city)
