"""Private device mutations against the Release Bridge, a local SDK double and an independent UI."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time
from playwright.sync_api import sync_playwright, expect
from capture import workspace, PASSWORD, group_customer
from desktop import connect, shots
from device import CONTACT, OTHER, SELF, grant, jid, poll
from direct_groups import FAKE
from device_direct import temporary_device, until
from device_history import HistoryDevice, seed_private
from online_sync import wait
from send_live import wait_for_result


def start(call, runtime):
    target = seed_private(call)
    device = HistoryDevice(runtime).profile(SELF)
    scope = dict(scope="all", includeArchived=True)
    ticket = call("device.probe", **grant(call), **scope, me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", **scope, ticket=ticket, background=True, send=True, confirm=True)
    until(lambda: device.commands("sync-settings"))
    device.emit("archive-ready")
    return target, device, ticket


def change(device, key, text="", **args):
    device.emit("desktop-change", **(dict(id=key, phone=CONTACT, outgoing=False, body=text,
                at=int(time()), change="edit" if text else "revoke") | args))


def screen(home, call, runtime, browser):
    target, device, ticket = start(call, runtime)
    stamp = int(time()) - 60
    device.private("周五下午两点见。", key="PLAN", at=stamp)
    device.private("好的，我会准时到。", key="REPLY", outgoing=True, at=stamp+1, ack=3)
    read = lambda: call("workspace.thread", **target)["messages"]
    originals = wait(read, lambda rows: len(rows) == 2)
    page, process, errors = connect(browser.new_context(offline=True, viewport=dict(width=1366, height=768)), home)
    try:
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入").click()
        page.locator("nav [data-page=chat]").click()
        messages = page.locator(".chat-private .message")
        expect(messages).to_have_count(2)
        draft = page.get_by_label("回复草稿", exact=True)
        draft.fill("我来确认新的时间。")
        change(device, "PLAN", "改到周五下午三点见。", archived=True)
        change(device, "REPLY", outgoing=True)
        page.wait_for_timeout(3000)
        if shots:
            page.screenshot(path=shots/"changes.png")
        expect(messages.first).to_contain_text("改到周五下午三点见。")
        expect(messages.first).to_contain_text("已编辑")
        expect(messages.last).to_contain_text("消息已撤回")
        expect(draft).to_be_focused()
        expect(draft).to_have_value("我来确认新的时间。")
        assert not errors and not device.commands("send")
        saved = read()
        assert [m["id"] for m in saved] == [m["id"] for m in originals]
        assert [m["change"] for m in saved] == ["edit","revoke"]
        assert saved[0]["canQuote"] and not saved[1]["canQuote"]
        contact = call("workspace.snapshot")["contacts"][0]
        assert contact["preview"] == "[消息已撤回]" and contact["change"] == "revoke"
        expect(page.locator(".chat-person .chat-receipt")).to_have_count(0)
        expect(messages.last.locator("button")).to_have_count(0)
        if shots:
            page.get_by_role("button", name="切换至深色").click()
            page.set_viewport_size(dict(width=780,height=650))
            expect(page.locator(".shell.dark")).to_be_visible()
            page.wait_for_timeout(240)
            page.screenshot(path=shots/"changes-dark.png")
            page.set_viewport_size(dict(width=1366,height=768))
        device.private("上海",key="PROOF")
        expect(messages).to_have_count(3)
        messages.last.get_by_role("button",name="标记资料").click()
        field=page.get_by_label("建议值")
        field.fill("上海")
        change(device,"PROOF","杭州")
        expect(field).not_to_be_visible(timeout=8000)
        expect(messages.last).to_contain_text("杭州")
        source=read()[-1]["id"]
        call("workspace.suggest",threadId=target["threadId"],messageId=source,field="city",suggestion="杭州")
        change(device,"PROOF")
        expect(messages.last).to_contain_text("已撤回 · 保留证据原文",timeout=8000)
        expect(messages.last).to_contain_text("杭州")
        expect(page.locator(".details .source-link")).to_contain_text("已撤回 · 保留证据原文")
        expect(draft).to_have_value("我来确认新的时间。")
        if shots:
            expect(page.get_by_text("来信已变更，请核对后重新标记资料。",exact=True)).not_to_be_visible(timeout=10000)
            page.screenshot(path=shots/"changes-proof.png")
        assert not errors
        call("device.stop", ticket=ticket)
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


def replay(home, runtime):
    with workspace(home, create=True) as call:
        target, device, ticket = start(call, runtime)
        read = lambda: call("workspace.thread", **target)["messages"]
        stamp = int(time()) - 120
        change(device, "IN", "第二版", at=stamp+30)
        change(device, "IN", "第一版", at=stamp+10)
        change(device, "EARLY")
        device.private("原文", key="IN", at=stamp)
        device.private("撤回原文", key="EARLY", at=stamp+1)
        wait(read, lambda rows: len(rows)==2 and rows[1]["text"]=="[消息已撤回]", timeout=5)
        assert read()[0]["text"] == "第二版"
        device.private("原文", key="IN", at=stamp)
        device.private("撤回原文", key="EARLY", at=stamp+1)
        change(device, "IN", "方向不符", outgoing=True)
        change(device, "IN", "连接已过期", connectionId="old")
        change(device, "IN", "其他客户", phone=OTHER)
        change(device, "EARLY", "不能还原")
        change(device, "ABSENT", "不能建档")
        device.private("原文", key="IN", phone=OTHER, at=stamp)
        device.private("结束", key="END")
        rows = wait(read, lambda rows: len(rows)==3, timeout=6)
        assert [m["text"] for m in rows] == ["第二版","[消息已撤回]","结束"]
        assert call("workspace.snapshot")["customerCount"] == 1
        pending, = call("assistant.pending",account="A",phone=OTHER)["rows"]
        assert pending["body"]=="其他客户"
        customer = group_customer(call,"新成员",OTHER)
        new = call("workspace.start",customerId=customer["id"],account="A")
        linked, = call("workspace.thread",threadId=new["threadId"])["messages"]
        assert linked["text"] == "其他客户" and linked["change"] == "edit"
        protect(call, target, device)
        call("device.stop", ticket=ticket)
    with workspace(home) as call:
        rows=read()
        assert [m["text"] for m in rows] == ["第二版","[消息已撤回]","结束","上海"]
        assert rows[-1]["preserved"] and rows[-1]["change"] == "revoke"
        assert call("workspace.snapshot")["customerCount"] == 2
        assert call("maintenance.health")["integrity"]


def protect(call, target, device):
    read = lambda: call("workspace.thread", **target)
    device.private("杭州", key="CITY", at=int(time())+5)
    page = wait(read, lambda p: len(p["messages"])==4)
    source = page["lastId"]
    call("workspace.read", **target, lastId=source, latestInsert=page["latestInsert"])
    call("assistant.message", **target, op="translate", ids=[source], value="Hangzhou")
    call("workspace.draft", **target, text="保留草稿")
    proof = dict(target, generation=page["generation"], expectedDraft="保留草稿",
                 expectedFile="", lastId=source, quoteId=source)
    op = call("send.prepare", **proof)["operation"]
    change(device,"CITY","上海",at=int(time())+10)
    updated = wait(read, lambda p: p["messages"][-1]["text"]=="上海")
    assert not updated["messages"][-1]["translation"] and updated["draft"]=="保留草稿"
    call("send.start", **proof, confirm=True, operation=op, expect_error="已变化")
    mark = dict(threadId=target["threadId"], messageId=source, field="city", suggestion="上海")
    call("workspace.suggest", **mark, expectedText="杭州", expect_error="来信作为证据")
    call("business.proof", customer=target["customerId"], message=source, kind="报名",
         expectedText="杭州", expect_error="不匹配")
    call("workspace.suggest", **mark, expectedText="上海")
    change(device,"CITY")
    row = wait(read,lambda p: p["messages"][-1]["change"]=="revoke")["messages"][-1]
    assert row["preserved"] and row["text"]=="上海" and not row["canQuote"]
    found, = call("assistant.history", **target, query="上海")["rows"]
    assert found["preserved"] and found["change"]=="revoke" and not found["canQuote"]
    call("send.prepare", **proof, expect_error="已变化")
    call("workspace.suggest", **mark, expect_error="来信作为证据")
    assert not call("business.messages", customer=target["customerId"], q="上海")["rows"]
    assert not device.commands("send")


def sending(call,runtime):
    target, device, ticket = start(call,runtime)
    read = lambda: call("workspace.thread", **target)
    call("workspace.draft", **target, text="已确认")
    proof = dict(target, generation=read()["generation"], expectedDraft="已确认", expectedFile="", lastId=0)
    op = call("send.prepare", **proof)["operation"]
    result = call("send.start", **proof, confirm=True, operation=op)
    key = until(lambda: device.commands("send"))[0]["id"]
    change(device,key,"手机修改",outgoing=True)
    device.private("同时收到来信",key="IN")
    wait(read,lambda p:len(p["messages"])==1)
    device.private("已确认",key=key,outgoing=True)
    device.emit("private-sent",id=key)
    wait_for_result(call,result,"sent")
    row, = [m for m in read()["messages"] if m["outgoing"]]
    assert row["text"]=="手机修改" and row["change"]=="edit",row
    assert not read()["draft"] and len(device.commands("send"))==1
    # Ambiguous legacy IDs must not choose a victim or interrupt the next message.
    legacy=["BOTH",f"true_{jid(CONTACT)}_BOTH","UNVERIFIED"]
    call("assistant.import",account="A",phone=CONTACT,privateConfirmed=True,
         rows=[dict(stamp="2025-01-01 12:00",direction="回复",body=k,external=k) for k in legacy])
    change(device,"BOTH",outgoing=True)
    change(device,"UNVERIFIED",outgoing=True)
    device.private("仍可接收",key="NEXT")
    page=wait(read,lambda p:len(p["messages"])==6,timeout=6)
    assert [m["text"] for m in page["messages"][:3]]==legacy
    assert not call("device.list")["errors"]
    call("device.stop",ticket=ticket)


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime:
        with TemporaryDirectory() as home, workspace(home,create=True) as call, sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=which("chromium"))
            screen(home,call,runtime,browser)
            browser.close()
    with TemporaryDirectory() as home, temporary_device(FAKE) as runtime:
        replay(home,runtime)
        with TemporaryDirectory() as other, workspace(other,create=True) as call:
            sending(call,runtime)
    print("PASS private edits, revocation, live draft, early changes, replay, isolation, linkage and restart")
