"""Frozen private threads and opt-in customer enrollment, using loopback WAHA and a fake device."""
from shutil import which
from tempfile import TemporaryDirectory
from time import time
from uuid import uuid4

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_chat, group_customer
from desktop import connect, shots
from device import CHATS, CONTACT, OTHER, SELF, account, grant, jid, message, poll, probe, rejected, server
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from online_sync import status, wait

SECOND, PROFILE, OTHER_SEAT = "+12025550125", "+12025550126", "+12025550127"
BLOCKED, LOCAL = "+12025550128", "+12025550129"
OUTSIDE = (PROFILE, OTHER_SEAT, OTHER, BLOCKED, LOCAL, SELF)


def seed(call, direct=False):
    if direct:
        bind(call, "A", "assistant")
        call("assistant.authorize", account="A", archive=True)
    else:
        account(call)
    profile = call("customers.save", name="仅有档案", phone=PROFILE)["id"]
    group_chat(call, account="B", name="另一位助理", phone=OTHER_SEAT)
    call("registry.save", row=dict(phone=OTHER, device="独立登记", slot="001"))
    group_chat(call, account="A", name="排除号码", phone=BLOCKED)
    call("maintenance.exclude", phone=BLOCKED[1:], reason="合成排除")
    group_chat(call, account="A", name="未确认国家区号", phone=LOCAL[1:])
    group_chat(call, account="A", name="本人", phone=SELF)
    return profile


def authorize_threads(call):
    group_chat(call, account="A", name="客户甲", phone=CONTACT)
    return group_chat(call, account="A", name="客户乙", phone=SECOND)


def received(call):
    rows = call("assistant.pending", account="A", all=True)["rows"]
    assert all(r["threadId"] for r in rows), rows
    return {r["body"] for r in rows}


def check_scope(call, row):
    assert row["knownOnly"] and not row["peer"]
    call("device.book", account="A", ticket=row["ticket"], approval=row["approval"], confirm=True,
         expect_error="全部私聊")
    assert call("send.available", account="A", peer=CONTACT)["available"]
    assert not any(call("send.available", account="A", peer=p)["available"] for p in OUTSIDE)
    assert not call("assistant.pending", account="B", all=True)["total"]


def fixture(mock):
    phones = (CONTACT, SECOND, *OUTSIDE)
    mock.chats = [dict(id=jid(p), archived=p == CONTACT) for p in phones]
    mock.messages = {jid(p): [message(p, "M1", p)] for p in phones}


def requested(mock):
    # The WAHA chat directory includes archive flags. Only authorized message endpoints may be read.
    return {path.split("/")[-2] for path, _ in mock.pages if path.endswith("/messages")}


def waha(call, mock):
    profile = seed(call)
    fixture(mock)
    registry = call("registry.list")

    def start():
        ticket, ready = probe(call, mock, grant(call))
        assert ready["phase"] == "ready"
        return call("device.start", ticket=ticket, confirm=True, scope="known", background=True,
                    send=True, interval=5)["ticket"]

    rejected(start, "已有私聊")
    assert not mock.pages
    old = authorize_threads(call)
    mock.pause_on = f"{CHATS}/{jid(SECOND)}/messages"
    ticket = start()
    try:
        assert mock.blocked.wait(10), mock.requests
        # The number is reassigned between the GET and the commit. Neither owner should receive the page.
        call("workspace.save", id=old["id"], version=old["version"], name="已改号", account="A", phone="+12025550130")
        replacement = call("customers.save", name="新的持有人", phone=SECOND)
        call("workspace.start", customerId=replacement["id"], account="A")
    finally:
        mock.release.set()
    first = status(call, "A", "waiting", 1)
    assert requested(mock) == {jid(CONTACT), jid(SECOND)} and received(call) == {CONTACT}
    call("workspace.start", account="A", customerId=profile)
    check_scope(call, first)
    assert not call("send.available", account="A", peer=SECOND)["available"]
    mock.pages.clear()
    call("device.now", ticket=ticket)
    status(call, "A", "waiting", 2)
    assert requested(mock) == {jid(CONTACT)} and received(call) == {CONTACT}
    call("device.stop", ticket=ticket)
    ticket = start()
    status(call, "A", "waiting", 1)
    assert received(call) == {CONTACT, SECOND, PROFILE} and call("registry.list") == registry
    call("device.stop", ticket=ticket)

    # A fresh grant still cannot resolve a conflict with the old owner of archived messages.
    original, = call("workspace.directory", account="A", query="客户甲")["rows"]
    call("workspace.save", id=original["customerId"], version=original["version"], name="客户甲",
         phone="+12025550131", account="A")
    replacement = call("customers.save", name="旧号码的新客户", phone=CONTACT)
    call("workspace.start", customerId=replacement["id"], account="A")
    mock.messages[jid(CONTACT)].insert(0, message(CONTACT, "M2", "归属冲突", stamp=1730000010))
    mock.pages.clear()
    ticket = start()
    status(call, "A", "waiting", 1)
    assert jid(CONTACT) not in requested(mock)
    assert received(call) == {CONTACT, SECOND, PROFILE}
    call("device.stop", ticket=ticket)


def follow(call, mock):
    fixture(mock)
    ticket, _ = probe(call, mock, account(call))
    call("device.start", scope="customers", ticket=ticket, background=True, confirm=True, send=True)
    row = status(call, "A", "waiting", 1)
    assert row["followCustomers"] and row["customerCount"] == 0 and not requested(mock)
    call("registry.save", row=dict(phone=OTHER, device="独立登记", slot="001"))
    group_customer(call, "新入群", CONTACT)
    # No workspace.start, reconnect or manual refresh.
    wait(lambda: received(call), lambda texts: texts == {CONTACT}, timeout=10)
    assert requested(mock) == {jid(CONTACT)}
    assert call("send.available", account="A", peer=CONTACT)["available"]
    assert not call("send.available", account="A", peer=OTHER)["available"]
    call("maintenance.exclude", phone=CONTACT[1:], reason="不再接收")
    assert not call("send.available", account="A", peer=CONTACT)["available"]
    call("device.stop", ticket=ticket)

    # Foreground timers retain their schedule but update their authorized list.
    ticket, _ = probe(call, mock, grant(call))
    call("device.start", scope="customers", ticket=ticket, interval=5, confirm=True)
    assert poll(call, ticket)["customerCount"] == 0
    group_customer(call, "前台建档", SECOND)
    assert poll(call, ticket)["customerCount"] == 1
    assert jid(SECOND) not in requested(mock)
    call("device.stop", ticket=ticket)


def direct(call, runtime):
    profile = seed(call, direct=True)
    registry = call("registry.list")
    device = HistoryDevice(runtime)
    scope = dict(scope="known", includeArchived=True)

    def verify():
        device.profile(SELF)
        ticket = call("device.probe", **grant(call), **scope, me=SELF, consent=True)["ticket"]
        assert poll(call, ticket)["phase"] == "ready" and not device.commands("sync-settings")
        return ticket

    def settings(peers, index=0):
        cmd = until(lambda: device.commands("sync-settings")[index:] or None)[0]
        assert not any(cmd[k] for k in ("directory", "discover", "automatic"))
        assert cmd["includeArchived"] and set(cmd["known"]) == peers
        device.emit("archive-ready")
        return cmd["connectionId"]

    rejected(verify, "已有私聊")
    authorize_threads(call)
    ticket = verify()
    rejected(lambda: call("device.start", ticket=ticket, scope="all", includeArchived=True,
                          background=True, confirm=True), "授权|核对|范围")
    call("device.forget", **grant(call), confirm=True)
    ticket = verify()
    call("device.start", **scope, ticket=ticket, confirm=True, background=True, send=True)
    first = settings({CONTACT, SECOND})
    call("workspace.start", account="A", customerId=profile)
    device.emit("private-batch", texts=[dict(phone=p, key="K1", body=p, at=int(time()), archived=True,
                                             outgoing=False) for p in (CONTACT, SECOND, *OUTSIDE)])
    device.private("通过")
    saved = wait(lambda: received(call), lambda rows: "通过" in rows)
    assert saved == {CONTACT, SECOND, "通过"}, saved
    row = status(call, "A", "online", 0)
    check_scope(call, row)
    assert row["archivedReceived"] == 2 and not row["canRetryArchive"]
    assert not device.commands("desktop-book")
    # Automatic recovery retains the approved list. Only explicit reauthorization can expand it.
    device.emit("reconnecting")
    device.emit("online")
    assert settings({CONTACT, SECOND}, 1) != first
    device.private("未重新授权", phone=PROFILE)
    device.private("恢复")
    assert wait(lambda: received(call), lambda rows: "恢复" in rows) == saved | {"恢复"}
    call("device.stop", ticket=ticket)
    ticket = verify()
    call("device.start", ticket=ticket, **scope, confirm=True, background=True)
    settings({CONTACT, SECOND, PROFILE})
    device.private("已重新授权", phone=PROFILE)
    assert wait(lambda: received(call), lambda rows: "已重新授权" in rows) == saved | {"恢复", "已重新授权"}
    assert call("registry.list") == registry
    call("device.stop", ticket=ticket)

    scope["scope"] = "customers"
    ticket = verify()
    call("device.start", **scope, ticket=ticket, confirm=True, background=True)
    customers = {CONTACT, SECOND, PROFILE, OTHER_SEAT}
    settings(customers)
    # The device may see a first message before the periodic customer check.
    def refresh():
        request = str(uuid4())
        device.emit("customer-refresh", request=request)
        return wait(lambda: [cmd for action in ("sync-settings", "customer-checked")
                             for cmd in device.commands(action) if cmd.get("request") == request], bool, timeout=4)[0]

    assert refresh()["action"] == "customer-checked"
    group_customer(call, "新入群", OTHER)
    refresh()
    settings(customers | {OTHER}, 1)
    device.private("已自动纳入", phone=OTHER)
    wait(lambda: received(call), lambda rows: "已自动纳入" in rows)
    call("maintenance.exclude", phone=OTHER[1:], reason="移出范围")
    refresh()
    settings(customers, 2)
    device.private("排除后", phone=OTHER)
    device.private("核验完成")
    assert "排除后" not in wait(lambda: received(call), lambda rows: "核验完成" in rows)
    call("device.stop", ticket=ticket)


def check_ui(context, home, mock):
    with workspace(home, create=True) as call:
        seed(call)
        authorize_threads(call)
    fixture(mock)
    page, process, errors = connect(context, home)
    page.set_default_timeout(20000)
    dialog = page.get_by_role("dialog", name="接收私聊 · A", exact=True)
    connection = page.locator(".device-list")

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        click("接收私聊", page.locator("[data-screen=accounts] tbody tr").filter(has_text="测试-A"))
        dialog.get_by_label("本机端口").fill(str(mock.port))
        dialog.get_by_label("会话名称").fill("default")
        dialog.get_by_label("访问密钥").fill("test")
        dialog.get_by_label("我允许检查此会话的登录身份").check()
        click("核对身份")
        picker = dialog.get_by_label("接收范围")
        expect(picker).to_have_value("single")
        dialog.get_by_label("测试联系人号码").fill(OTHER)
        dialog.get_by_label("保持在线连接").check()
        dialog.get_by_label("允许逐条发送").check()
        dialog.get_by_label("同意读取指定号码的私聊文字").check()
        picker.select_option("customers")
        expect(dialog.get_by_label("同意读取客户中心当前及后续建档")).not_to_be_checked()
        live = dialog.get_by_label("接收 WAHA 实时通知")
        expect(live).not_to_be_checked(timeout=2500)
        live.check()
        expect(dialog).to_contain_text("整个账号")
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 760})
            assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
            if shots:
                page.screenshot(path=shots / f"device-follow-{width}.png")
        picker.select_option("known")
        expect(live).not_to_be_checked()
        expect(dialog.get_by_label("测试联系人号码")).to_have_count(0)
        expect(dialog.get_by_label("允许逐条发送")).not_to_be_checked()
        permission = dialog.get_by_label("我确认这是助理 A 的账号，同意读取本机已有私聊文字")
        expect(permission).not_to_be_checked()
        expect(dialog.get_by_role("button", name="开始接收")).to_be_disabled()
        expect(dialog).to_contain_text("不会自动收录新号码")
        assert not mock.pages
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 760})
            assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
            if shots:
                page.screenshot(path=shots / f"device-known-{width}.png")
        permission.check()
        click("开始接收")
        expect(connection).to_contain_text("仅本机已有私聊")
        expect(connection).to_contain_text("等待下轮")
        expect(connection).to_contain_text("新增 2 条")
        assert requested(mock) == {jid(CONTACT), jid(SECOND)}
        click("查看会话", connection)
        click("助理通讯录", page.locator("[data-screen=chat]"))
        book = page.get_by_role("dialog", name="助理通讯录")
        click("核对名片", book)
        expect(book).to_contain_text("开启全部私聊")
        expect(book.get_by_role("button", name="同步通讯录")).to_have_count(0)
        click("关闭", book)
        click("查看在线连接", page)
        click("停止连接", connection)
        expect(connection).to_have_count(0)
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1100:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)
    with workspace(home) as call:
        assert received(call) == {CONTACT, SECOND}


if __name__ == "__main__":
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        follow(call, mock)
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        waha(call, mock)
    with TemporaryDirectory() as home, temporary_device(FAKE) as runtime, workspace(home, create=True) as call:
        direct(call, runtime)
    with TemporaryDirectory() as home, server() as mock, sync_playwright() as pw:
        expect.set_options(timeout=20000)
        browser = pw.chromium.launch(executable_path=which("chromium"))
        check_ui(browser.new_context(offline=True, viewport={"width": 1280, "height": 760}), home, mock)
        browser.close()
    print("Known private conversations, WAHA and direct scope, reassignment, reconnect and desktop checks passed.")
