"""Explicit, single-message read receipts on a disposable local linked device."""
from tempfile import TemporaryDirectory
from time import time

from capture import workspace
from device import CONTACT, OTHER, SELF, grant, jid, poll
from device_direct import temporary_device, until
from online_sync import wait
from private_changes import change, start
from private_reactions import REACTION_DEVICE
from send_live import wait_for_result

SEEN_DEVICE = REACTION_DEVICE.replace("'desktop-react'", "'desktop-react','desktop-read'")


def check(home, runtime):
    with workspace(home, create=True) as call:
        target, device, ticket = start(call, runtime)
        thread = lambda: call("workspace.thread", **target)
        unread = lambda: call("workspace.snapshot", threadId=target["threadId"])["contacts"][0]["unreadMessages"]
        state = lambda: call("device.poll", ticket=ticket)
        commands = lambda: device.commands("desktop-read")
        now = int(time())
        device.private("回复", key="OUT", outgoing=True, ack=3, at=now-30)
        device.private("来信", key="IN", at=now-20)
        device.private("另一条", key="NEXT", at=now-10)
        page = wait(thread, lambda p: len(p["messages"]) == 3)
        reply, incoming, other = page["messages"]
        assert unread() > 0
        call("workspace.read", **target, lastId=page["lastId"], latestInsert=page["latestInsert"])
        call("workspace.draft", **target, text="保留草稿")
        assert unread() == 0 and not commands()

        def source(row):
            return dict(target, generation=page["generation"], messageId=row["id"], expectedText=row["text"])

        def proof(row):
            return dict(source(row), change="read", text="", connection=ticket, approval=state()["approval"])

        def approve(row):
            data = proof(row)
            preview = call("send.changePrepare", **data)
            assert preview["change"] == "read" and preview["peer"] == CONTACT and preview["body"] == row["text"]
            return dict(data, confirm=True, operation=preview["operation"])

        def submit():
            count = len(commands())
            result = call("send.changeStart", **approve(incoming))
            cmd = wait(commands, lambda rows: len(rows) > count)[-1]
            assert cmd["phone"] == CONTACT and cmd["originalId"] == "IN" and cmd["connectionId"]
            assert set(cmd) == {"action", "id", "phone", "originalId", "connectionId"}
            return result, {key: cmd[key] for key in ("id", "phone", "originalId")}

        assert call("send.changeStatus", **source(incoming))["read"]
        assert not call("send.changeStatus", **source(reply))["read"]
        for invalid in (proof(reply), proof(incoming) | dict(connection="old"),
                        proof(incoming) | dict(expectedText="旧内容"), proof(incoming) | dict(text="其他内容")):
            call("send.changePrepare", **invalid, expect_error="已变化")
        call("send.changeStart", **(approve(incoming) | dict(confirm=False)), expect_error="已变化")
        previous = approve(other)
        change(device, "NEXT")
        wait(thread, lambda p: p["messages"][-1]["change"] == "revoke")
        call("send.changeStart", **previous, expect_error="原消息")

        previous = approve(incoming)
        device.emit("archive-wait")
        wait(state, lambda row: row["archiveWaiting"])
        call("send.changeStart", **previous, expect_error="归档")
        device.emit("archive-ready")
        wait(state, lambda row: not row["archiveWaiting"])
        call("send.changeStart", **previous, expect_error="已变化")
        assert not commands()

        before = thread()
        result, ack = submit()
        device.emit("private-read", **ack)
        wait_for_result(call, result, "sent")
        after = thread()
        assert before["messages"] == after["messages"] and after["draft"] == "保留草稿" and unread() == 0
        result, ack = submit()
        device.emit("private-command-error", id=ack["id"], dispatched=False)
        wait_for_result(call, result, "failed")

        # Wrong receipts and a disconnect must not report success, replay or block a fresh operation.
        result, ack = submit()
        device.emit("private-reacted", **ack, outgoing=False, emoji="", at=now*1000)
        for wrong in (dict(phone=OTHER), dict(originalId="NEXT"), dict(connectionId="old"), dict(id="OTHER")):
            device.emit("private-read", **(ack | wrong))
        old = proof(incoming)
        device.emit("reconnecting")
        wait_for_result(call, result, "unknown")
        call("send.changePrepare", **old, expect_error="在线连接")
        device.emit("online")
        until(lambda: len(device.commands("sync-settings")) >= 2)
        device.emit("archive-ready")
        wait(state, lambda row: row["phase"] == "online" and not row["archiveWaiting"])
        assert old["approval"] != state()["approval"]
        call("send.changePrepare", **old, expect_error="已变化")
        assert not call("send.changeStatus", **source(incoming))["pending"]
        call("assistant.import", account="A", phone=CONTACT, privateConfirmed=True, rows=[
            dict(direction="来信", stamp="2025-01-01 12:00:00", body="导入", external=f"wa:false_{jid(CONTACT)}_FAKE")])
        imported = next(m for m in thread()["messages"] if m["text"] == "导入")
        call("send.changePrepare", **proof(imported), expect_error="原消息")
        previous = approve(incoming)
        call("maintenance.exclude", phone=CONTACT, reason="移出范围")
        call("send.changeStart", **previous, expect_error="排除")
        call("maintenance.exclude", phone=CONTACT, remove=True)
        call("device.stop", ticket=ticket)

        scope = dict(scope="all", includeArchived=True)
        ticket = call("device.probe", **grant(call), **scope, me=SELF, consent=True)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("device.start", **scope, ticket=ticket, background=True, send=False, confirm=True)
        until(lambda: len(device.commands("sync-settings")) >= 3)
        device.emit("archive-ready")
        call("send.changePrepare", **proof(incoming), expect_error="只允许接收")
        assert len(commands()) == 3 and not device.commands("send") and not thread()["deliveryWarning"]
        assert call("maintenance.health")["integrity"] and not call("device.list")["errors"]
        call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with TemporaryDirectory() as home, temporary_device(SEEN_DEVICE) as runtime:
        check(home, runtime)
    print("PASS local read isolation, targeted receipt, stale consent, errors and reconnect")
