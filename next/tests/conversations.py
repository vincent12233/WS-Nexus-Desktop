"""Offline conversation flows with synthetic contacts, role-specific seats and encrypted restart."""
import shutil
import tempfile
from playwright.sync_api import expect, sync_playwright
from desktop import connect, shots
from capture import PASSWORD, workspace, group_chat


def click(scope, label):
    scope.get_by_role("button", name=label, exact=True).click()


def check(context, home, create):
    page, process, errors = connect(context, home)
    page.set_default_timeout(15000)
    find = page.locator
    chat = find('[data-screen="chat"]')
    dialog = find("dialog[open]").last
    seats = {"support": "S", "vip": "V", "third": "T"}
    current = chat.get_by_label("当前账号")

    def select_box(key):
        page.keyboard.press("Alt+" + str(key))

    def customer(name, number):
        choose_contact(name)
        click(chat, "记录来信")
        chat.get_by_label("客户来信").fill("合成来信 " + str(number))
        click(chat, "保存来信")
        expect(chat.locator(".message")).to_contain_text("合成来信 " + str(number))
        expect(chat.locator('.person[aria-current=true] i')).to_have_count(0)

    def choose_contact(name):
        chat.locator(".person").filter(has_text=name).click()
        expect(chat.locator(".identity h2")).to_have_text(name)

    try:
        find("input[name=password]").fill(PASSWORD)
        click(page, "解锁并进入")
        expect(find(".demo-label")).to_have_text("本机加密")
        if create:
            find('[data-tab="chat"]').click()
            for index, name in enumerate(contacts, 1):
                customer(name, index)
            expect(chat.get_by_role("button", name="新建客户")).to_have_count(0)
            click(chat, "筛选会话")
            chat.get_by_label("助理账号").select_option("B")
            expect(chat.locator(".compose")).to_have_count(0)
            choose_contact("另一账号")
            expect(chat.locator(".sender")).to_have_text("助理 B")
            chat.get_by_label("助理账号").select_option("A")
            expect(chat.locator(".compose")).to_have_count(0)
            choose_contact("发起会话")
            expect(chat.locator(".chat-summary")).to_contain_text("测试群 · 在群")
            click(chat, "客户中心")
            click(dialog, "返回来源")
            expect(chat.locator(".identity h2")).to_have_text("发起会话")
            click(chat, "所有客户")
            click(find("[data-screen=customers]"), "文件")
            expect(dialog).to_contain_text("客户文件")
            if shots:
                page.screenshot(path=shots / "customer-files.png")
            page.keyboard.press("Escape")
            find('[data-tab="chat"]').click()
            click(chat, "会话工具")
            click(dialog, "批量准备草稿")
            dialog.locator("input[type=file]").set_input_files(
                dict(name="资料.txt", mimeType="text/plain", buffer=b"offline only"))
            expect(dialog).to_contain_text("资料.txt")
            expect(dialog.locator(".chat-results button")).to_have_count(2)
            for name in ("附件甲", "附件乙"):
                dialog.locator(".chat-results button").filter(has_text=name).click()
            click(dialog, "预览 2 个草稿")
            for row in dialog.locator(".chat-plan").all():
                click(row, "确认保存草稿")
                expect(row).to_contain_text("已存为草稿")
            if shots:
                page.screenshot(path=shots / "batch-attachments.png")
            page.keyboard.press("Escape")
            choose_contact("附件甲")
            expect(chat.locator(".message")).to_have_count(1)
            chat.locator(".chat-pending-file").click()
            with page.expect_download() as transfer:
                click(dialog, "导出本机附件")
            assert transfer.value.path().read_bytes() == b"offline only"
            page.keyboard.press("Escape")
            click(chat, "核对回复")
            expect(dialog).to_contain_text("0962000002")
            expect(dialog.get_by_role("button", name="导出附件", exact=True)).to_be_disabled()
            dialog.get_by_label("我已核对助理账号和收件号码").check()
            with page.expect_download() as reviewed:
                click(dialog, "导出附件")
            assert reviewed.value.path().read_bytes() == b"offline only"
            expect(dialog.get_by_role("button", name="记为人工核对")).to_be_disabled()
            click(dialog, "保留草稿")
            expect(chat.locator(".chat-pending-file")).to_have_count(1)
            expect(chat.locator(".message")).to_have_count(1)
            click(chat, "记录回复")
            expect(chat.locator(".chat-pending-file")).to_have_count(0)
            expect(chat.locator(".message")).to_have_count(2)
            expect(chat.locator(".chat-attachment")).to_have_count(1)
            click(page, "客户资料分屏")
            dock = find(".desk-dock")
            expect(dock).to_contain_text("附件甲")
            select_box(4)
            expect(dock).to_contain_text("请选择客户")
            select_box(1)
            expect(dock).to_contain_text("附件甲")
            dock.get_by_title("收起资料").click()
            chat.get_by_title("切换收件箱").click()
            click(dialog, "管理账号")
            for role, prefix in seats.items():
                for index in (1, 2):
                    code = prefix + str(index)
                    click(page, "新增账号")
                    dialog.get_by_label("用途").select_option(role)
                    dialog.get_by_label("独立账号编号").fill(code)
                    dialog.get_by_label("绑定名称").fill("本机" + code)
                    dialog.get_by_label("授权接收范围").select_option("all")
                    click(dialog, "登记本机绑定")
                    expect(find("dialog[open]")).to_have_count(0)
            find('[data-tab="chat"]').click()
            for i, prefix in enumerate(seats.values(), 2):
                select_box(i)
                current.select_option(prefix+"2")
                expect(current).to_have_value(prefix+"2")
            click(chat, "新建联系人")
            dialog.locator("input").fill("本机联系人")
            click(dialog, "保存会话")
            chat.locator(".compose textarea").fill("三方草稿")
            current.select_option("T1")
            expect(chat.locator(".person")).to_have_count(0)
            expect(chat.locator(".compose")).to_have_count(0)
            current.select_option("T2")
            expect(chat.locator(".person")).to_have_count(1)
            page.keyboard.press("Control+l")
            expect(find("input[name=password]")).to_be_visible()
        else:
            find('[data-tab="chat"]').click()
            expect(current).to_have_value("T2")
            chat.locator(".person").click()
            expect(chat.locator(".compose textarea")).to_have_value("三方草稿")
            for i, prefix in enumerate(seats.values(), 2):
                select_box(i)
                expect(current).to_have_value(prefix+"2")
            select_box(1)
            expect(chat.get_by_label("助理账号")).to_have_value("A")
            expect(chat.locator(".person")).to_have_count(3)
            choose_contact("附件乙")
            expect(chat.locator(".message")).to_have_count(1)
            chat.locator(".chat-pending-file").click()
            click(dialog, "从草稿移除附件")
            expect(chat.locator(".chat-pending-file")).to_have_count(0)
            expect(chat.locator(".message")).to_have_count(1)
        assert not errors, errors
    except Exception:
        print(errors, find("body").inner_text()[-720:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


with tempfile.TemporaryDirectory() as root, sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
    ctx = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
    contacts = ["另一账号", "附件甲", "附件乙", "发起会话"]
    with workspace(root, create=True) as call:
        for index, name in enumerate(contacts, 1):
            group_chat(call, name, f"096200000{index}", account="B" if index == 1 else "A")
    check(ctx, root, True)
    check(ctx, root, False)
    browser.close()
    print("Account selection, customer records, local attachment drafts and encrypted restart passed")
