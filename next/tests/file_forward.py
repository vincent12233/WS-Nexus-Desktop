"""Copy one message attachment to one blank draft, using only disposable local data."""
from base64 import b64encode
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, group_chat, workspace
from desktop import connect, shots


FILE = dict(filename="清单.txt", data=b64encode(b"synthetic local data").decode())


def seed(call):
    def conversation(name, n, account="A"):
        saved = group_chat(call, name, f"+120255501{n:02d}", account)
        return dict(account=account, threadId=saved["threadId"], customerId=saved["id"])

    call("maintenance.account", operation="bind", role="assistant", code="A", binding="合成账号", scope="all")
    call("assistant.authorize", account="A", archive=True, media=True)
    target = conversation("目标甲", 1)
    busy = conversation("已有草稿乙", 2)
    unread = conversation("未读丙", 3)
    other = conversation("其他账号丁", 4, "B")
    source = conversation("附件来源", 5)
    for identity in (target, busy, unread, other):
        call("workspace.record", **identity, outgoing=identity != unread, text="old message")
    call("workspace.draft", **busy, text="keep me")
    message = call("assistant.file", **source, **FILE, outgoing=False)["id"]
    history = call("workspace.thread", **source)
    file = dict(id=message, filename=FILE["filename"], version=1, lastId=message, generation=history["generation"])

    def destination(identity):
        return dict(target=identity["threadId"], targetCustomer=identity["customerId"], targetVersion=1,
                    lastId=call("workspace.thread", **identity)["lastId"])

    def reject(reason="会话已变化", **changes):
        request = dict(**source, op="stage", sourceFile=file, value="no partial writes", **destination(target))
        call("assistant.message", **(request | changes), expect_error=reason)

    for identity in (busy, unread, other, source):
        reject(**destination(identity))
    reject(targetVersion=2)
    reject("重新核对", targetVersion=0)
    reject("重新核对", file=FILE)
    reject("重新核对", sourceFile=dict(file, generation=99))
    reject("附件说明", value="x" * 1025)
    reject("不支持", sourceFile=dict(file, filename="test.ogg"))
    for change in (dict(version=2), dict(lastId=0), dict(id=1), dict(filename="other.txt")):
        reject("原消息", sourceFile=file | change)
    for number, reason in (("12025550101", "会话已变化"), ("12025550105", "原消息")):
        call("maintenance.exclude", phone=number)
        reject(reason)
        call("maintenance.exclude", phone=number, remove=True)
    for archive in (True, False):
        call("assistant.authorize", account="A", archive=archive, media=not archive)
        reject("附件接收")
    call("assistant.authorize", account="A", archive=True, media=True)
    assert call("workspace.thread", **busy)["draft"] == "keep me"
    empty = call("workspace.thread", **target)
    assert not empty["draftFile"] and not empty["draft"]
    return source, target, file


def exercise(context, home, peer, source, target, file):
    page, process, errors = connect(context, home)
    chat = page.locator("[data-screen=chat]")
    dialog = page.locator("dialog[open]").last
    choose = dialog.locator(".chat-results button")

    def click(label):
        dialog.get_by_role("button", name=label, exact=True).click()

    try:
        page.evaluate("""()=>{
          const dispatch=window.dispatch
          window.attempts=[]
          window.dispatch=req=>{
            if(req.action.startsWith('send.')||req.action==='workspace.record'||
              req.action==='assistant.message'&&req.args.file){
                window.attempts.push(req.action)
                return Promise.resolve({id:req.id,error:'offline'})
            }
            return dispatch(req)
          }
        }""")
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入").click()
        page.locator("[data-tab=chat]").click()
        chat.get_by_title("附件来源 · 助理 A", exact=True).click()
        chat.get_by_role("button", name="查看附件", exact=True).click()
        click("转存附件为草稿")
        expect(choose).to_have_count(3)
        expect(choose.filter(has_text="已有草稿乙")).to_be_disabled()
        expect(choose.filter(has_text="未读丙")).to_be_disabled()
        choose.filter(has_text="目标甲").click()
        expect(dialog).to_contain_text("+12025550101")
        dialog.get_by_label("附件说明（选填）").fill("说明")
        if shots:
            page.screenshot(path=shots / "copy-attachment.png")
        peer("workspace.record", **target, outgoing=True, text="new message")
        click("确认转存草稿")
        expect(dialog.get_by_role("alert")).to_contain_text("会话已变化")
        click("重选会话")
        choose.filter(has_text="目标甲").click()
        expect(dialog.get_by_label("附件说明（选填）")).to_have_value("")
        dialog.get_by_label("附件说明（选填）").fill("说明")
        click("确认转存草稿")
        expect(chat.locator(".chat-pending-file")).to_contain_text(FILE["filename"])
        expect(chat.get_by_label("回复草稿", exact=True)).to_have_value("说明")
        expect(chat.locator(".identity h2")).to_have_text("目标甲")
        assert not page.evaluate("attempts")
        history = peer("workspace.thread", **target)
        assert len(history["messages"]) == 2 and history["draft"] == "说明"
        token = history["draftFile"]["token"]
        assert peer("assistant.file", **target, draft=True, expectedFile=token) == FILE
        assert peer("assistant.file", **source, id=file["id"]) == FILE
        request = dict(**source, op="stage", sourceFile=file, target=target["threadId"],
                       targetCustomer=target["customerId"], lastId=history["lastId"], targetVersion=1)
        peer("workspace.draft", **target, expectedDraft="说明", expectedFile=token, text="")
        peer("assistant.message", **request, expect_error="会话已变化")
        peer("assistant.file", **target, draft=True, expectedFile=token, remove=True)
        peer("assistant.message", **request)
        draft = peer("workspace.thread", **target)
        assert not draft["draft"] and draft["draftFile"]["token"] != token
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, sync_playwright() as pw, workspace(home, create=True) as call:
        data = seed(call)
        browser = pw.chromium.launch(executable_path=which("chromium"))
        exercise(browser.new_context(offline=True, viewport={"width": 1250, "height": 800}), home, call, *data)
        browser.close()
    print("Attachment draft transfer, scope, version, authorization, file ownership and no delivery verified.")
