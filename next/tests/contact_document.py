"""Stage a synthetic document from an empty inbox without sending it or replacing a draft."""
from base64 import b64decode, b64encode
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots

PHONE = "+12025550101"
FILE = dict(filename="合成清单.txt", data=b64encode(b"synthetic").decode())


def seed(call):
    for account in ("A", "B"):
        call("maintenance.account", operation="bind", role="assistant", code=account,
             binding=f"合成-{account}", scope="all")
    customer = call("customers.save", name="合成甲", phone=PHONE)
    call("registry.save", row=dict(phone="+12025550109", device="独立登记", slot="001"))
    row, = call("workspace.directory", view="new", account="A")["rows"]
    proof = {key: row[key] for key in ("account", "customerId", "version", "phone", "lastId", "generation")}
    assert proof["customerId"] == customer["id"] and proof["generation"]
    call("workspace.start", **proof, document=dict(FILE, data=""), expect_error="非空")
    call("workspace.start", **dict(proof, generation=0), document=FILE, expect_error="变化")
    call("workspace.start", **dict(proof, phone="+12025550109"), document=FILE, expect_error="变化")
    assert not call("workspace.snapshot")["contacts"]
    return proof


def verify(call, account, body):
    row, = call("workspace.directory", view="contacts", account=account)["rows"]
    identity = {key: row[key] for key in ("account", "threadId", "customerId")}
    history = call("workspace.thread", **identity)
    assert not history["messages"] and not history["draft"]
    token = history["draftFile"]["token"]
    saved = call("assistant.file", **identity, draft=True, expectedFile=token)
    assert b64decode(saved["data"]) == body
    return token


def check(context, home, peer, proof):
    page, process, errors = connect(context, home)
    page.set_default_timeout(15000)
    chat = page.locator("[data-screen=chat]")
    dialog = page.locator("dialog[open]").last
    rows = dialog.locator(".chat-book-list article")
    confirm = "加入草稿并打开会话"

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    def choose(name, body):
        dialog.get_by_label("选择文档", exact=True).set_input_files(
            dict(name=name, mimeType="text/plain", buffer=body))

    def pick(account):
        click("选为收件人", rows.filter(has_text=f"助理 {account}"))
        expect(dialog).to_contain_text("核对文档收件人")
        for label in ("合成甲", PHONE, f"助理 {account}"):
            expect(dialog).to_contain_text(label)

    def staged(account, name):
        expect(chat.locator(".sender")).to_have_text(f"助理 {account}")
        expect(chat.locator(".chat-pending-file")).to_contain_text(name)
        expect(chat.get_by_role("button", name="在线发送")).to_be_enabled()

    try:
        page.evaluate("""() => {
          const dispatch=window.dispatch
          window.attempts=[]
          window.dispatch=req=>{
            if(req.action.startsWith('send.')||req.action==='workspace.record'){
              window.attempts.push(req.action)
              return Promise.resolve({id:req.id,error:'离线测试禁止发送'})
            }
            return dispatch(req)
          }
        }""")
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("[data-tab=chat]").click()
        click("助理通讯录", chat)
        choose("空白.txt", b"")
        expect(dialog).to_contain_text("非空文档")
        choose(FILE["filename"], b"synthetic")
        click("新建会话")
        dialog.get_by_label("通讯录助理").select_option("A")
        expect(rows).to_have_count(1)
        pick("A")
        click("重新选择")
        assert not peer("workspace.snapshot")["contacts"]
        pick("A")
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 760})
            assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
            expect(dialog.get_by_role("button", name=confirm)).to_be_in_viewport()
            if shots:
                page.screenshot(path=shots / f"document-confirm-{width}.png")
        click(confirm)
        staged("A", FILE["filename"])
        first = verify(peer, "A", b"synthetic")
        peer("workspace.start", **proof, document=FILE, expect_error="已有")
        other = peer("workspace.start", customerId=proof["customerId"], account="B")
        click("助理通讯录", chat)
        choose("第二份.txt", b"second")
        expect(rows.filter(has_text="助理 A").get_by_role("button", name="选为收件人")).to_be_disabled()
        pick("B")
        peer("workspace.draft", **other, text="来自另一窗口")
        click(confirm)
        expect(dialog.get_by_role("alert")).to_contain_text("变化")
        current = peer("workspace.thread", **other)
        assert current["draft"] == "来自另一窗口" and not current["draftFile"]
        peer("workspace.draft", **other, expectedDraft=current["draft"], text="")
        click("重新选择")
        click("刷新")
        pick("B")
        click(confirm)
        staged("B", "第二份.txt")
        verify(peer, "B", b"second")

        # Selecting the already open conversation must update its composer, too.
        click("草稿附件 · 第二份.txt", chat)
        click("从草稿移除附件")
        click("助理通讯录", chat)
        click("新建会话")
        dialog.get_by_label("通讯录助理").select_option("B")
        dialog.get_by_label("按完整号码查找，包含已有会话").check()
        dialog.get_by_label("查找通讯录").fill(PHONE)
        choose("保留.txt", b"kept")
        pick("B")
        click(confirm)
        staged("B", "保留.txt")
        assert verify(peer, "A", b"synthetic") == first
        click("助理通讯录", chat)
        choose("未确认.txt", b"discard")
        page.evaluate("window.dispatchEvent(new Event('nexus-lock'))")
        expect(dialog).not_to_contain_text("未确认.txt")
        assert not page.evaluate("window.attempts") and not errors, errors
    except Exception:
        if shots:
            page.screenshot(path=shots / "document-failed.png")
        print(errors, page.locator("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=15000)
    with TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"))
        with workspace(home, create=True) as peer:
            proof = seed(peer)
            check(browser.new_context(offline=True, viewport={"width": 1280, "height": 760}), home, peer, proof)
        browser.close()
        with workspace(home) as call:
            verify(call, "A", b"synthetic")
            verify(call, "B", b"kept")
            assert call("registry.list")["total"] == 1
    print("Contact document selection, new and existing drafts, conflicts, isolation and restart passed.")
