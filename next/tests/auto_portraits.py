"""Automatic private chat portraits in SQLCipher, using an isolated helper and loopback WAHA only."""
from tempfile import TemporaryDirectory
from time import time

from capture import group_chat, group_customer, workspace
from chat_cards import flat_png
from device import CONTACT, OTHER, SELF, account, grant, jid, poll, probe, rejected, server, solid_png
from device_archive_limited import progress
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from pending_customer import messages
from seat_online import wait
from waha_portraits import Portraits


# Keep each response under test control, including when access changes while it is outstanding.
HELPER = FAKE.replace("['send','desktop-retry-sync']", "['send','desktop-retry-sync','desktop-contact']")
PHOTO = "data:image/png;base64," + solid_png()


def inbox(call):
    return {r["phone"]: r for r in call("assistant.coverage", kind="inbox", account="A")["rows"]}


def check_pending(call, phone):
    row = inbox(call)[phone]
    page = call("assistant.pending", account="A", phone=phone)
    identity = row["portraitId"]
    assert identity > 0 and page["portraitId"] == identity
    assert call("web.peer", account="A", generation=1, phone=phone) == dict(status="waiting", portraitId=identity)
    assert PHOTO not in str(row) and PHOTO not in str(page)
    proof = dict(account="A", phone=phone, portraitId=identity)
    assert call("workspace.waitingPortrait", **proof)["photo"] == PHOTO
    for changed in (dict(account="B"), dict(phone=CONTACT), dict(portraitId=identity+1)):
        assert not call("workspace.waitingPortrait", **(proof | changed))["photo"]
    return proof


def check_customer(call, phone, name, photo):
    customer, = call("customers.list", q=phone)["rows"]
    assert customer["name"] == name and customer["phone"] == phone
    assert call("customers.detail", id=customer["id"])["photo"] == photo
    thread, = [r for r in call("workspace.snapshot")["contacts"] if r["phone"] == phone and r["account"] == "A"]
    match = call("web.peer", account="A", generation=1, phone=phone)
    assert match["threadId"] == thread["threadId"] and match["version"] == customer["version"]
    assert match["hasPhoto"] == bool(photo) and PHOTO not in str(match)
    assert thread["id"] == customer["id"]
    assert call("workspace.portrait", account="A", customerId=customer["id"],
                threadId=thread["threadId"], version=customer["version"])["photo"] == photo
    return customer


def lookup(device, index):
    def requests():
        return [r for r in device.commands("desktop-contact") if r.get("capture") and not r.get("cancel")]

    q = wait(requests, lambda rows: len(rows) > index)[index]
    assert q["thumbnail"] is True and q["capture"] is True and q["photo"] is True
    return q


def respond(device, command, **changes):
    reply = dict(request=command["request"], connectionId=command["connectionId"], phone=command["phone"],
                 capture=True, thumbnail=True, result="ok", data=solid_png())
    device.emit("desktop-contact", **(reply | changes))


def connect(call, runtime, portraits, ready=True, profile_names=False, media=True):
    device = HistoryDevice(runtime).profile(SELF)
    args = dict(scope="all", media=media)
    ticket = call("device.probe", **grant(call), **args, me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, **args, background=True, confirm=True, portraits=portraits, profileNames=profile_names)
    until(lambda: device.commands("sync-settings"))
    if ready:
        device.emit("archive-ready")
    assert progress(call)["portraits"] == portraits
    return device, ticket


def private_names(call, runtime):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True, media=False)
    device, ticket = connect(call, runtime, False, profile_names=True, media=False)
    # Neither inbound nor outgoing private traffic can create customers.
    device.private("新号码")
    device.private("已回复", outgoing=True)
    wait(lambda: call("assistant.pending", account="A", phone=CONTACT), lambda r: r["total"] == 2)
    assert call("workspace.snapshot")["customerCount"] == 0
    assert not device.commands("desktop-contact")

    # CRM creates the customer independently. No further message or reconnect.
    owner = call("customers.save", phone=CONTACT, name=CONTACT, channel="客户中心")
    command = until(lambda: device.commands("desktop-contact"))[0]
    assert command["phone"] == CONTACT and command["capture"] and command["publicName"]
    assert not command["photo"] and not command["thumbnail"]
    respond(device, command, thumbnail=False, publicName=True, data="", name="私人备注", pushname="公开昵称")
    wait(lambda: progress(call), lambda r: r["namesSaved"] == 1)
    linked = check_customer(call, CONTACT, "公开昵称", "")
    assert linked["id"] == owner["id"] and linked["channel"] == "客户中心" and linked["version"] == 2
    assert call("workspace.snapshot")["customerCount"] == 1
    call("device.stop", ticket=ticket)

    # Reconnecting with media cannot override a deliberately reset name or a lock.
    call("customers.save", id=owner["id"], version=2, name=CONTACT, photo="")
    locked = "+12025550167"
    call("customers.save", phone=locked, name=locked, locked=True)
    call("customers.save", phone=OTHER, name=OTHER)
    call("assistant.authorize", account="A", archive=True, media=True)
    device, ticket = connect(call, runtime, True, profile_names=True)
    device.private("保持锁定", phone=locked)
    device.private("有头像和姓名", phone=OTHER)
    command = lookup(device, 0)
    assert command["phone"] == OTHER and command["publicName"]
    respond(device, command, publicName=True, pushname="会话昵称")
    wait(lambda: progress(call), lambda r: r["namesSaved"] == r["portraitsSaved"] == 1)
    assert check_customer(call, OTHER, "会话昵称", PHOTO)["version"] == 2
    check_customer(call, CONTACT, CONTACT, "")
    check_customer(call, locked, locked, "")
    assert call("workspace.snapshot")["customerCount"] == 3
    call("device.stop", ticket=ticket)


def direct(home, runtime):
    locked, manual, cleared, live, late = [f"+120255501{i}" for i in range(44, 49)]
    with workspace(home, create=True) as call:
        bind(call, "A", "assistant")
        call("assistant.authorize", account="A", archive=True, media=True)
        original = call("customers.save", phone=CONTACT, name="原档")
        call("customers.save", phone=locked, name="锁定", locked=True)
        call("customers.save", phone=manual, name="手工头像", photo=flat_png())
        row = call("customers.save", phone=cleared, name="已清除", photo=flat_png())
        call("customers.save", id=row["id"], version=1, photo="")

        # Media consent alone must not fetch or persist avatars.
        device, ticket = connect(call, runtime, False)
        history = [dict(phone=p, key="H"+str(i), at=int(time())-10, body="旧消息", outgoing=False)
                   for i, p in enumerate((CONTACT, OTHER, locked, manual, cleared))]
        device.emit("private-batch", texts=history)
        wait(lambda: progress(call), lambda row: row["historyReceived"] == len(history))
        assert inbox(call)[OTHER]["portraitId"] == 0
        call("device.stop", ticket=ticket)
        assert not device.commands("desktop-contact")

        # No new packets. Both kinds of existing conversations must be discovered on login.
        device, ticket = connect(call, runtime, True)
        first = lookup(device, 0)
        respond(device, first)
        second = lookup(device, 1)
        assert {first["phone"], second["phone"]} == {CONTACT, OTHER}
        # A slow photo must not block the arrival of a new private message.
        device.private("新来信", phone=live)
        wait(lambda: inbox(call), lambda rows: live in rows)
        respond(device, second)
        third = lookup(device, 2)
        assert third["phone"] == live
        respond(device, third)
        wait(lambda: progress(call), lambda row: row["portraitsSaved"] == 3)
        assert call("workspace.snapshot")["customerCount"] == 4
        assert check_customer(call, CONTACT, "原档", PHOTO)["id"] == original["id"]
        check_customer(call, locked, "锁定", "")
        check_customer(call, manual, "手工头像", flat_png())
        check_customer(call, cleared, "已清除", "")
        past = check_pending(call, OTHER)
        recent = check_pending(call, live)

        # A late response cannot restore media authorization.
        device.private("撤权期间", phone=late)
        issued = lookup(device, 3)
        assert issued["phone"] == late
        with workspace(home) as peer:
            peer("assistant.authorize", account="A", archive=True, media=False)
        respond(device, issued)
        wait(lambda: call("device.list"), lambda state: not state["rows"])
        assert not inbox(call)[late]["portraitId"]
        call("assistant.authorize", account="A", archive=True, media=True)

    with workspace(home) as call:
        # Cached thumbnails survive restart and follow a real CRM match without another login.
        assert check_pending(call, OTHER) == past
        assert check_pending(call, live) == recent
        saved = call("customers.save", phone=OTHER, name="后续手工录入")
        linked = group_customer(call, "后来进群", live)
        assert check_customer(call, OTHER, "后续手工录入", PHOTO)["id"] == saved["id"]
        assert check_customer(call, live, "后来进群", PHOTO)["id"] == linked["id"]
        for proof in (past, recent):
            assert not call("workspace.waitingPortrait", **proof)["photo"]
        assert set(inbox(call)) == {late}
        assert call("workspace.snapshot")["customerCount"] == 6


def isolation(call, runtime):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True, media=True)
    account(call, "B")
    messages(call, "B", OTHER)
    card = group_chat(call, "原姓名", CONTACT)
    device, ticket = connect(call, runtime, True, ready=False)
    # The linked socket is online before the archive index has settled. A contact
    # read would be refused here, wasting the first attempt for this peer.
    device.private("归档就绪前的来信")
    wait(lambda: progress(call), lambda row: row["liveReceived"] == 1)
    assert not device.commands("desktop-contact")
    device.emit("archive-ready")
    first = lookup(device, 0)
    assert first["phone"] == CONTACT

    # A visible preview runs concurrently but cannot authorize a background write.
    preview = call("device.contact", account="A", peer=CONTACT, threadId=card["threadId"],
                   customerId=card["id"], version=card["version"], thumbnail=True, photo=True,
                   connection=ticket, approval=progress(call)["approval"], confirm=True)
    visible = until(lambda: device.commands("desktop-contact")[1:])[0]
    assert visible["thumbnail"] and not visible["capture"]
    respond(device, visible, capture=False)
    assert until(lambda: call("device.contactPoll", **preview).get("photo")) == PHOTO
    check_customer(call, CONTACT, "原姓名", "")

    # Protect a customer manually updated while the remote thumbnail was in flight.
    call("customers.save", id=card["id"], version=card["version"], photo=flat_png())
    respond(device, first)
    wrong = [dict(capture=False), dict(thumbnail=False), dict(phone=OTHER), dict(data="bm90YW5pbWFnZQ==")]
    for i, changed in enumerate(wrong, 1):
        phone = f"+1202555015{i}"
        device.private("合成消息", phone=phone)
        issued = lookup(device, i)
        assert issued["phone"] == phone
        respond(device, issued, **changed)

    # Same peer on two assistants. Only A approved this directory-only thumbnail.
    device.emit("private-directory", chats=[dict(phone=OTHER, at=0)])
    command = lookup(device, len(wrong)+1)
    assert command["phone"] == OTHER
    respond(device, command)
    wait(lambda: progress(call), lambda row: row["portraitsSaved"] == 1)
    assert inbox(call)[OTHER]["directoryOnly"]
    assert not any(r["portraitId"] for phone, r in inbox(call).items() if phone != OTHER)
    assert not call("assistant.pending", account="B", phone=OTHER)["portraitId"]
    check_pending(call, OTHER)
    check_customer(call, CONTACT, "原姓名", flat_png())
    call("device.stop", ticket=ticket)


def waha(call, mock):
    mock.RequestHandlerClass = Portraits
    mock.lookups, mock.busy, mock.avatar = [], False, PHOTO
    account(call)
    call("assistant.authorize", account="A", archive=True, media=True)
    mock.profile = dict(name="通讯录私有备注", pushname="公开显示名")
    group_customer(call, CONTACT, CONTACT)
    mock.chats[0]["archived"] = False

    def start(**options):
        ticket, state = probe(call, mock, grant(call))
        assert state["phase"] == "ready"
        args = dict(scope="all", background=True, confirm=True, media=True, portraits=True)
        call("device.start", ticket=ticket, **(args | options))
        return ticket

    for bad in (dict(media=False), dict(background=False)):
        rejected(lambda: start(**bad), "授权|媒体|后台|头像")
    assert not mock.lookups
    ticket = start(profileNames=True)
    row = wait(lambda: progress(call), lambda row: row["portraitsSaved"] == 2)
    assert row["portraits"] and sorted(mock.lookups) == [jid(CONTACT), jid(OTHER)]
    assert row["namesSaved"] == 1
    check_customer(call, CONTACT, "公开显示名", PHOTO)
    check_pending(call, OTHER)
    assert call("workspace.snapshot")["customerCount"] == 1
    call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with temporary_device(HELPER) as runtime, TemporaryDirectory() as home:
        with TemporaryDirectory() as test, workspace(test, create=True) as call:
            private_names(call, runtime)
        direct(home, runtime)
        with TemporaryDirectory() as other, workspace(other, create=True) as call:
            isolation(call, runtime)
    with TemporaryDirectory() as home, workspace(home, create=True) as call, server() as mock:
        waha(call, mock)
    print("Automatic private portraits, live receipt, grants, CRM safeguards and delayed linkage passed.")
