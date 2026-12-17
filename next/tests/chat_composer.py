"""Compose offline in a disposable desktop workspace. Never allow an outbound send."""
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, group_chat, workspace
from desktop import connect, shots
from device import solid_png


def transfer(draft, action, names):
    return draft.evaluate("""(editor,[action,names,png])=>{
        const data=new DataTransfer()
        for(const name of names){
            const file=name.endsWith('.png')
              ?new File([Uint8Array.from(atob(png),c=>c.charCodeAt(0))],name,{type:'image/png'})
              :new File(['local'],name,{type:'text/plain'})
            data.items.add(file)
        }
        const opts={bubbles:true,cancelable:true,dataTransfer:data,clipboardData:data}
        if(action==='drop')editor.dispatchEvent(new DragEvent('dragover',opts))
        return editor.dispatchEvent(action==='paste'?new ClipboardEvent(action,opts):new DragEvent(action,opts))
    }""", [action, names, solid_png()])


def check(context, home):
    page, process, errors = connect(context, home)
    chat = page.locator("[data-screen=chat]")
    draft = chat.get_by_label("回复草稿", exact=True)
    attachment = chat.locator(".chat-pending-file")

    def button(name):
        return chat.get_by_role("button", name=name, exact=True)

    try:
        page.evaluate("""()=>{
            const dispatch=window.dispatch
            window.calls=[]
            window.dispatch=req=>{
                if(req.action.startsWith('send.')||req.action==='workspace.record')calls.push(req.action)
                if(req.action==='send.start')return Promise.resolve({id:req.id,error:'offline'})
                return dispatch(req)
            }
        }""")
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入").click()
        page.locator("[data-tab=chat]").click()
        draft.fill("sample")
        with page.expect_file_chooser() as chooser:
            button("添加草稿附件").click()
        chooser.value.set_files(dict(name="资料.txt", mimeType="text/plain", buffer=b"test"))
        expect(attachment).to_contain_text("资料.txt")
        expect(draft).to_have_value("sample")
        assert not transfer(draft, "paste", ["禁止替换.png"])
        expect(attachment).to_contain_text("资料.txt")
        button("移除草稿附件").click()
        expect(attachment).to_have_count(0)
        assert transfer(draft, "paste", [])  # Do not intercept ordinary clipboard text.
        assert not transfer(draft, "drop", ["1.txt", "2.txt"])
        page.get_by_text("每份草稿只能添加一个附件。", exact=True).click()
        assert not transfer(draft, "drop", ["拖放.txt"])
        expect(attachment).to_contain_text("拖放.txt")
        assert not chat.locator(".chat-center[data-drop]").count()
        button("移除草稿附件").click()
        expect(attachment).to_have_count(0)
        assert not transfer(draft, "paste", ["图片.png"])
        expect(attachment).to_contain_text("图片.png")
        attachment.click()
        preview = page.get_by_alt_text("图片.png")
        expect(preview).to_be_visible()
        src = preview.get_attribute("src")
        assert src.startswith("blob:")
        page.keyboard.press("Escape")

        caption = "x" * 1022 + "🌟"
        draft.fill(caption + "!")
        expect(button("在线发送")).to_be_disabled()
        expect(chat.locator(".chat-draft-attachment")).to_contain_text("1025 / 1024")
        draft.press("Control+Enter")
        assert not page.evaluate("calls")
        draft.fill("  " + caption + "  ")
        expect(chat.locator(".chat-draft-attachment")).to_contain_text("1024 / 1024")
        expect(button("在线发送")).to_be_enabled()
        draft.press("Meta+Enter")
        page.get_by_role("button", name="返回会话", exact=True).click()
        assert page.evaluate("calls") == ["send.available"]
        draft.fill("sample")
        if shots:
            page.screenshot(path=shots / "private-desktop.png")
        page.set_viewport_size({"width": 375, "height": 740})
        expect(button("在线发送")).to_be_in_viewport()
        for row in (chat.locator(".compose"), chat.locator(".chat-draft-attachment")):
            assert row.evaluate("el=>el.scrollWidth<=el.clientWidth")
        if shots:
            page.screenshot(path=shots / "private-composer.png")
        draft.press("Enter")
        expect(chat.locator(".message")).to_contain_text("sample")
        expect(attachment).to_have_count(0)
        expect(chat.locator(".chat-connection")).to_have_text("未连接")
        button("就地预览").click()
        photo = chat.locator(".message img.chat-image")
        expect(photo).to_be_visible()
        inline = photo.get_attribute("src")
        assert inline.startswith("blob:")
        assert chat.locator(".messages").evaluate("el=>el.scrollWidth<=el.clientWidth")
        if shots:
            page.screenshot(path=shots / "inline-media.png")
        button("收起预览").click()
        expect(photo).to_have_count(0)
        assert page.evaluate("calls") == ["send.available", "workspace.record"]
        # desktop.connect also collects local requests, including the image preview URL.
        assert errors == [src, inline], errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, sync_playwright() as pw:
        with workspace(home, create=True) as call:
            group_chat(call, "收件人甲", "+12025550101")
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1280, "height": 820}), home)
        browser.close()
    print("Private attachment picker, drop, paste, caption limits and local/online shortcuts passed")
