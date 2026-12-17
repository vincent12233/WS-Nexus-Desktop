"""Replays against a disposable Bridge. No model dispatch or external messages."""
from tempfile import TemporaryDirectory
from time import time

from capture import group_chat, workspace
from device import OTHER
from fill import apply, selected
from private_changes import FAKE, change, start, temporary_device, wait


def check(call, runtime):
    target, device, ticket = start(call, runtime)
    tid = target["threadId"]
    other = group_chat(call, "客户乙", OTHER)["threadId"]
    call("assistant.authorize", account="A", archive=True, model=True)
    now = int(time())
    device.private("您的职业是什么？", key="Q", outgoing=True, at=now-90)
    device.private("教师", key="A", at=now-60)
    device.private("上海", key="CITY", at=now-30)
    device.private("您的职业是什么？", key="Q2", phone=OTHER, outgoing=True, at=now-90)
    device.private("工程师", key="A2", phone=OTHER, at=now-60)

    def read(thread=tid):
        return call("workspace.thread", threadId=thread)["messages"]

    _, answer, city = wait(read, lambda rows: len(rows) == 3)
    second = wait(lambda: read(other), lambda rows: len(rows) == 2)[1]
    call("assistant.message", **target, op="translate", ids=[answer["id"]], value="Teacher")
    assert call("assistant.memory", threadId=tid, text="教师", outgoing=False)["translation"] == "Teacher"
    mark = call("workspace.suggest", threadId=tid, messageId=city["id"], field="city", suggestion="上海")
    call("assistant.analyze")
    fact, = call("assistant.facts", threadId=tid)["rows"]
    prior, = call("assistant.facts", threadId=other)["rows"]
    batch = apply(call, selected(call, [prior["id"]]))["batch"]
    proposed = selected(call, [fact["id"]])
    assert len(proposed) == 1

    spec = dict(threadId=tid, mode="会话摘要", model="本机模型 / local", prompt="总结")
    call("assistant.preview", **spec, messageId=second["id"], expect_error="找不到可用")
    preview = call("assistant.preview", **spec)
    assert "工程师" not in preview["context"]
    request = call("assistant.request", **spec, preview=preview, confirmed=True)
    task = dict(threadId=tid, id=request["id"])
    before = call("model.preview", **task)["text"]
    assert "教师" in before and "上海" in before

    change(device, "A")
    change(device, "CITY", "南京")
    change(device, "A2", phone=OTHER)
    _, revoked, edited = wait(read, lambda rows: rows[1]["change"] == "revoke" and rows[2]["change"] == "edit")
    assert revoked["preserved"] and revoked["text"] == "教师" and edited["preserved"] and edited["text"] == "上海"
    fresh = call("assistant.preview", **spec)
    assert fresh["count"] == 1 and "教师" not in fresh["context"] and "上海" not in fresh["context"]
    call("model.preview", **task, expect_error="参与分析的原文已变化")
    call("model.start", **task, port=1, token="invalid", confirm=True, expect_error="参与分析的原文已变化")
    assert not call("assistant.memory", threadId=tid, text="教师", outgoing=False)["translation"]
    assert not call("assistant.translations", **target, messageId=city["id"])["rows"]
    call("assistant.message", **target, op="translate", ids=[answer["id"]], value="New", expect_error="原文已变化")
    device.private("教师", key="NEW")
    latest = wait(read, lambda rows: len(rows) == 4)[-1]
    assert not call("assistant.inlineTranslation", **target, messageId=latest["id"])["suggestion"]
    assert not selected(call, [fact["id"]])
    apply(call, proposed, error="已变化")
    call("assistant.resolve", id=fact["id"], customerId=target["customerId"], version=fact["version"],
         result="accept", field="job", value="教师", expect_error="原问答")
    call("workspace.decide", **mark, version=target["version"], result="accept", expect_error="原问答")
    kept = call("workspace.decide", **mark, version=target["version"], result="keep")
    call("workspace.decide", **mark, version=kept["version"], result="undo")
    wait(lambda: read(other), lambda rows: rows[1]["preserved"])
    call("assistant.fill", op="undo", batch=batch, confirm=True)
    assert not selected(call, [prior["id"]])
    assert all(not row["job"] and not row["city"] for row in call("customers.list")["rows"])
    assert not device.commands("send")
    call("device.stop", ticket=ticket)


def changed_phone(call, runtime):
    target, device, ticket = start(call, runtime)
    tid = target["threadId"]
    read = lambda: call("workspace.thread", threadId=tid)["messages"]
    device.private("您好", key="ONE", at=int(time())-10)
    old = wait(read, lambda rows: len(rows) == 1)[0]
    call("assistant.message", **target, op="translate", ids=[old["id"]], value="Hello")
    assert call("assistant.memory", threadId=tid, text="您好", outgoing=False)["translation"] == "Hello"
    call("customers.save", id=target["customerId"], version=target["version"], phone=OTHER)
    target.update(phone=OTHER, version=target["version"]+1)
    device.private("您好", phone=OTHER, key="TWO")
    row = wait(read, lambda rows: len(rows) == 2)[-1]
    assert not call("assistant.memory", threadId=tid, text="您好", outgoing=False)["translation"]
    assert not call("assistant.inlineTranslation", **target, messageId=row["id"])["suggestion"]
    assert not call("assistant.translations", **target, messageId=row["id"])["rows"][0]["suggestion"]
    call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call, runtime)
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        changed_phone(call, runtime)
    print("Context changes passed: edits, revokes, isolated customers, model preview, translation, review, fill and undo.")
