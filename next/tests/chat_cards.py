"""Synthetic phone contacts, account isolation and local portrait checks."""
import base64
import shutil
import tempfile
import zlib
from struct import pack

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace, group_chat
from desktop import connect, shots


def flat_png():
    def chunk(kind, data):
        return pack(">I", len(data)) + kind + data + pack(">I", zlib.crc32(kind + data))
    png = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", pack(">IIBBBBB", 1200, 900, 8, 2, 0, 0, 0)) +
           chunk(b"IDAT", zlib.compress((b"\0" + b"\x45\x5f\xdb"*1200)*900)) + chunk(b"IEND", b""))
    return "data:image/png;base64," + base64.b64encode(png).decode()


def run(context, root):
    phone = "+12025550101"
    with workspace(root, create=True) as call:
        saved = group_chat(call, account="A", name="客户甲", phone=phone)
        customer = saved["id"]
        call("customers.save", id=customer, version=1, photo=flat_png())
        call("workspace.start", account="B", customerId=customer)
        call("registry.save", row=dict(phone="0960123456", slot="1", device="仅号码", role="助理", channel="", note=""))
        registry = call("registry.list")
    page, process, errors = connect(context, root)
    page.set_default_timeout(20000)
    chat = page.locator('[data-screen="chat"]')
    dialog = page.locator("dialog[open]").last
    rows = dialog.locator(".chat-book-list article")

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    def upload(text):
        dialog.get_by_label("选择 VCF 文件").set_input_files(
            dict(name="测试名片.vcf", mimeType="text/vcard", buffer=text.encode()))

    def card(i, raw):
        return f"BEGIN:VCARD\nVERSION:3.0\nUID:contact-{i}\nFN:联系人{i}\nTEL:{raw}\nEND:VCARD\n"

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("[data-tab=chat]").click()
        click("助理通讯录", chat)
        click("核对名片")
        upload("BEGIN:VCARD\nTEL:12345")
        expect(dialog.get_by_role("alert")).to_contain_text("完整名片")
        data = card(1, "+1 (202) 555-0101")+card(2, phone)+card(3, "0960123456")+card(4, "12025550101")
        upload(data + card(5, "缺失") + "".join(card(i, str(10000000+i)) for i in range(6, 42)))
        expect(rows).to_have_count(40)
        click("下一页")
        expect(rows).to_have_count(1)
        query = dialog.get_by_label("搜索名片")
        query.fill("contact-3")
        expect(rows.first).to_contain_text("0960123456")
        expect(rows.first).to_contain_text("未匹配客户")
        query.fill("")
        status = dialog.get_by_label("名片核对结果")
        status.select_option("invalid")
        expect(rows).to_have_count(1)
        status.select_option("missing")
        expect(rows).to_have_count(38)
        status.select_option("duplicate")
        expect(rows).to_have_count(2)
        expect(rows.first).to_contain_text("重复 2 条")
        expect(rows.first).to_contain_text("客户甲")
        if shots:
            page.screenshot(path=shots/"contact-cards.png")
        page.set_viewport_size({"width": 390, "height": 844})
        dialog.get_by_label("名片所属助理").select_option("B")
        expect(rows.first).to_contain_text("客户甲")
        assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth+1")
        with workspace(root) as peer:
            peer("customers.save", id=customer, version=2, name="客户甲更新")
        click("打开会话", rows.first)
        expect(dialog.get_by_role("alert")).to_contain_text("重新核对")
        click("重新核对")
        expect(rows.first).to_contain_text("客户甲更新")
        expect(dialog.get_by_role("alert")).to_have_count(0)
        click("打开会话", rows.first)
        expect(chat.locator(".sender")).to_have_text("助理 B")
        click("查看会话头像", chat)
        image = dialog.locator(".crm-photo img")
        expect(image).to_be_visible()
        click("原始尺寸")
        expect(dialog.locator(".crm-photo.zoom")).to_have_count(1)
        assert image.evaluate("el=>el.clientWidth") == 1200
        canvas = dialog.locator(".crm-photo")
        bounds = canvas.bounding_box()
        x, y = bounds["x"] + 180, bounds["y"] + 180
        page.mouse.move(x, y)
        page.mouse.down()
        page.mouse.move(x - 100, y - 100)
        page.mouse.up()
        assert canvas.evaluate("e=>e.scrollTop>0&&e.scrollLeft>0")
        click("适合窗口")
        click("全屏")
        click("退出全屏")
        expect(dialog.locator(".crm-photo.expanded")).to_have_count(0)
        click("重载")
        expect(image).to_be_visible()
        page.keyboard.press("Escape")
        expect(dialog).to_have_count(0)
        with workspace(root) as peer:
            assert peer("registry.list") == registry
            assert peer("workspace.snapshot")["customerCount"] == 1
            peer("assistant.authorize", account="B", block=True)
        composer = chat.get_by_label("回复草稿")
        composer.fill("𠮷")
        click("记录回复", chat)
        expect(chat.locator(".chat-write")).to_contain_text("已拦截中文")
        expect(composer).to_have_value("𠮷")
        composer.fill("local only")
        composer.press("Shift+Enter")
        expect(composer).to_have_value("local only\n")
        composer.fill("local only")
        for modifier in ["altKey", "repeat", "isComposing"]:
            composer.dispatch_event("keydown", dict(key="Enter", **{modifier:True}))
        composer.press("Control+Enter")
        expect(dialog).to_contain_text("请在账号管理为此助理开启在线连接")
        expect(chat.locator(".messages")).not_to_contain_text("local only")
        click("返回会话")
        expect(composer).to_have_value("local only")
        composer.press("Enter")
        expect(chat.locator(".messages")).to_contain_text("local only")
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1000:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, sync_playwright() as pw:
        expect.set_options(timeout=20000)
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        run(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home)
        browser.close()
    print("vCard matching, duplicate review, stale profile protection, mobile portrait and account checks passed")
