"""Explicit private edits and revocations through the encrypted Bridge and a local device double."""
from datetime import datetime
from tempfile import TemporaryDirectory
from time import time

from capture import workspace
from device import CONTACT, OTHER, SELF, grant, jid, poll
from device_direct import temporary_device, until
from direct_groups import FAKE
from online_sync import wait
from private_changes import start, change
from send_live import wait_for_result


CHANGE_DEVICE = FAKE.replace("'send','desktop-retry-sync'", "'send','desktop-retry-sync','desktop-change'")


def check(home, runtime):
    with workspace(home, create=True) as call:
        target, device, ticket = start(call, runtime)
        read = lambda: call("workspace.thread", **target)
        commands = lambda: device.commands("desktop-change")
        call("workspace.draft", **target, text="工作台回复")
        proof = dict(target, generation=read()["generation"], expectedDraft="工作台回复", expectedFile="", lastId=0)
        op = call("send.prepare", **proof)["operation"]
        response = call("send.start", **proof, operation=op, confirm=True)
        sent = until(lambda: device.commands("send"))[0]["id"]
        device.private("工作台回复", outgoing=True, ack=3, key=sent)
        device.emit("private-sent", id=sent)
        wait_for_result(call, response, "sent")
        now = int(time())
        for key, body, age in [("OLD", "前几天", 49*3600), ("HOUR", "一小时前", 3600),
                               ("QUESTION", "您的职业是什么？", 100), ("PLAN", "周一", 60),
                               ("OTHEREDIT", "另一端", 50), ("RACE", "原消息", 40), ("LOST", "断线前", 30)]:
            device.private(body, key=key, at=now-age, outgoing=True, ack=3)
        device.private("教师", key="ANSWER", at=now-90)
        wait(read, lambda p: len(p["messages"]) == 9)
        assert call("assistant.analyze")["added"] == 1
        call("workspace.record", threadId=target["threadId"], outgoing=True, text="本机")
        call("assistant.import", account="A", phone=CONTACT, privateConfirmed=True, rows=[
            dict(direction="回复", stamp=datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                 body="未验证", external=f"wa:true_{jid(CONTACT)}_FORGED")])
        page = read()
        call("workspace.read", **target, lastId=page["lastId"], latestInsert=page["latestInsert"])
        call("workspace.draft", **target, text="给下一条的草稿")
        ids = {m["text"]:m["id"] for m in page["messages"]}

        def source(text):
            return dict(target, generation=page["generation"], messageId=ids[text], expectedText=text)

        def deny(action, proof, reason="已变化"):
            call(action, expect_error=reason, **proof)

        def approve(proof):
            preview = call("send.changePrepare", **proof)
            return dict(proof, operation=preview["operation"], confirm=True)

        def submit(proof, original):
            count = len(commands())
            response = call("send.changeStart", **approve(proof))
            cmd = wait(commands, lambda rows: len(rows) > count)[-1]
            assert cmd["originalId"] == original and cmd["id"] != original and cmd["phone"] == CONTACT
            assert cmd["text"] == proof["text"] and cmd["connectionId"]
            return response, cmd

        original = source("周一")
        edit = dict(original, change="edit", text="周二")
        status = call("send.changeStatus", **original)
        assert status["edit"] and status["revoke"] and not status["pending"]
        hour = call("send.changeStatus", **source("一小时前"))
        assert not hour["edit"] and hour["revoke"]
        for text, reason in [("教师", "本人发件"), ("本机", "本人发件"), ("未验证", "本人发件"),
                             ("前几天", "时间范围"), ("您的职业是什么？", "资料核对")]:
            deny("send.changePrepare", dict(source(text), change="revoke", text=""), reason)
        deny("send.changePrepare", edit | source("一小时前"), "时间范围")
        deny("send.changePrepare", edit | dict(account="B"), "在线连接")
        for text in ("周一", "  "):
            deny("send.changePrepare", edit | dict(text=text), "不同的消息")
        for fields in (dict(phone=OTHER), dict(expectedText="其他"), dict(generation=page["generation"]+1)):
            deny("send.changePrepare", edit | fields)

        # Reconnecting invalidates previews, including when the other kind of preview is opened next.
        draft = dict(target, generation=page["generation"], expectedDraft="给下一条的草稿", expectedFile="", lastId=page["lastId"])
        draft_op = call("send.prepare", **draft)["operation"]
        available = lambda: call("send.available", account="A", peer=CONTACT)["available"]
        device.emit("reconnecting")
        wait(available, lambda online: not online)
        device.emit("online")
        wait(available, bool)
        device.emit("archive-ready")
        stale = approve(edit)
        deny("send.start", draft | dict(operation=draft_op, confirm=True))
        deny("send.changeStart", stale)

        # Bind confirmation to both the proposed replacement and the exact current original.
        deny("send.changeStart", approve(edit) | dict(text="替换确认内容"))
        deny("send.changeStart", approve(edit) | dict(confirm=False))
        race = approve(dict(source("原消息"), change="revoke", text=""))
        change(device, "RACE", "手机先修改", outgoing=True)
        wait(read, lambda p: any(m["text"] == "手机先修改" for m in p["messages"]))
        deny("send.changeStart", race)
        race = approve(dict(source("原消息"), expectedText="手机先修改", change="revoke", text=""))
        call("assistant.import", account="A", phone=CONTACT, privateConfirmed=True, rows=[
            dict(direction="来信", stamp=datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                 body="另一个方向", external=f"wa:false_{jid(CONTACT)}_RACE")])
        deny("send.changeStart", race)
        assert not commands()

        call("assistant.message", **target, op="translate", ids=[ids["周一"]], value="Monday")
        def current(key):
            return next(m for m in read()["messages"] if m["id"] == ids[key])

        for key, token, request in [
            ("工作台回复", sent, dict(source("工作台回复"), change="edit", text="更新工作台回复")),
            ("周一", "PLAN", edit),
            ("周一", "PLAN", dict(original, expectedText="周二", change="revoke", text="")),
            ("一小时前", "HOUR", dict(source("一小时前"), change="revoke", text="")),
        ]:
            result, cmd = submit(request, token)
            assert current(key)["text"] == request["expectedText"]
            if token == "HOUR":
                # A replayed phone edit between dispatch and ACK cannot override a confirmed revoke.
                change(device, token, "手机旧编辑", outgoing=True, at=now-3590)
                wait(lambda: current(key), lambda m: m["text"] == "手机旧编辑")
            device.emit("private-changed", phone=CONTACT, id=cmd["id"], originalId=token,
                        outgoing=True, change=request["change"], at=int(time()))
            wait_for_result(call, result, "sent")
            saved = current(key)
            assert saved["text"] == (request["text"] or "[消息已撤回]") and saved["change"] == request["change"]
            assert not saved["translation"]
            assert saved["canQuote"] == (request["change"] == "edit")
            assert saved["delivery"] == "已读" and read()["draft"] == "给下一条的草稿"
        deny("send.changePrepare", dict(edit, expectedText="[消息已撤回]"))

        # A different phone edit in the same second is neither our confirmation nor a reason to retry.
        concurrent = dict(source("另一端"), change="edit", text="工作台修改")
        result, cmd = submit(concurrent, "OTHEREDIT")
        at = int(time())
        change(device, "OTHEREDIT", "手机修改", outgoing=True, at=at)
        wait(lambda: current("另一端"), lambda m: m["text"] == "手机修改")
        device.emit("private-changed", phone=CONTACT, id=cmd["id"], originalId="OTHEREDIT",
                    outgoing=True, change="edit", at=at)
        wait_for_result(call, result, "unknown")
        concurrent["expectedText"] = "手机修改"
        assert call("send.changeStatus", **concurrent)["pending"]
        deny("send.changePrepare", concurrent, "阻止重复")
        change(device, "OTHEREDIT", "工作台修改", outgoing=True, at=at+1)
        wait(lambda: current("另一端"), lambda m: m["text"] == "工作台修改")
        concurrent["expectedText"] = "工作台修改"
        assert not call("send.changeStatus", **concurrent)["pending"]

        # Losing the control response must not cause an implicit retry or overwrite the original.
        lost = dict(source("断线前"), change="edit", text="确认未知")
        result, cmd = submit(lost, "LOST")
        for key, peer in [("LOST", OTHER), ("PLAN", CONTACT)]:
            device.emit("private-changed", phone=peer, id=cmd["id"], originalId=key,
                        outgoing=True, change="edit", at=int(time()))
        device.emit("reconnecting")
        wait_for_result(call, result, "unknown")
        call("device.stop", ticket=ticket)
        assert len(commands()) == 6 and len(device.commands("send")) == 1
    with workspace(home) as call:
        scope = dict(scope="all", includeArchived=True)
        ticket = call("device.probe", **grant(call), **scope, me=SELF, consent=True)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("device.start", **scope, ticket=ticket, background=True, send=True, confirm=True)
        until(lambda: len(device.commands("sync-settings")) >= 2)
        device.emit("archive-ready")
        wait(lambda: call("send.available", account="A", peer=CONTACT), lambda r: r["available"])
        pending = call("send.changeStatus", **source("断线前"))["pending"]
        assert pending
        deny("send.changePrepare", lost, "阻止重复")
        resolve = dict(source("断线前"), operation=pending, verified="failed", confirm=True)
        deny("send.changeResolve", resolve | dict(confirm=False))
        call("send.changeResolve", **resolve)
        approve(lost)
        saved = read()
        assert len(saved["messages"]) == len(ids)+1 and current("周一")["change"] == "revoke"
        assert current("工作台回复")["text"] == "更新工作台回复" and current("断线前")["text"] == "断线前"
        assert saved["draft"] == "给下一条的草稿" and not saved["deliveryWarning"]
        assert len(commands()) == 6 and len(device.commands("send")) == 1
        call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with TemporaryDirectory() as home, temporary_device(CHANGE_DEVICE) as runtime:
        check(home, runtime)
    print("PASS private online edit, revoke, identity, evidence, stale confirmation, restart and no automatic retry")
