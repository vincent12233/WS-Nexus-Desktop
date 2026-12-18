"""Late CRM batch matching with messages, Q&A, or just a device directory and a draft."""
from tempfile import TemporaryDirectory

from capture import workspace
from device import CONTACT, OTHER, SELF, account, grant, jid, message, poll, probe, server
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from seat_online import wait


def import_rows():
    return [dict(name=f"已有档案 {i}", phone=f"+120255502{i:02}") for i in range(50)] + [
        dict(name="同一位客户", phone=CONTACT, city="已有城市")]


def transcript(call, thread):
    rows, before = [], 0
    while True:
        page = call("workspace.thread", threadId=thread, before=before)
        rows[:0] = page["messages"]
        if not page["hasMore"]:
            return rows
        before = rows[0]["id"]


def check(home, mock):
    scope = dict(account="A", phone=CONTACT)
    with workspace(home, create=True) as call:
        # Identical timestamps and external IDs across accounts must stay independent.
        for code, count in (("A", 130), ("B", 125)):
            account(call, code)
            early = [dict(external=str(i), direction="来信", stamp="2024-04-01 09:00:00",
                          body=f"{code}-{i}") for i in range(count)]
            assert call("assistant.import", account=code, phone=CONTACT, rows=early,
                        privateConfirmed=True)["pending"] == count
            call("assistant.waitingDraft", account=code, phone=CONTACT, generation=1,
                 expectedDraft="", expectedFile="", text=f"草稿 {code}")

        # These two original device messages will be #256 and #257 after chronological sorting.
        mock.messages[jid(CONTACT)] = [
            message(CONTACT, "answer", "教师", stamp=1730000010),
            dict(message(CONTACT, "question", "您的职业是什么？", outgoing=True), ack=3),
        ]
        ticket, _ = probe(call, mock, grant(call))
        call("device.start", ticket=ticket, scope="single", peer=CONTACT, confirm=True,
             suggestFill=True, fillWhenLinked=True)
        assert poll(call, ticket)["pending"] == 2
        cursor = call("assistant.pending", **scope)["latestPendingId"]
        assert call("workspace.snapshot")["customerCount"] == 0
        assert call("assistant.facts")["total"] == 0

    with workspace(home) as call:
        # A failed CRM commit must leave the entire waiting history and both drafts untouched.
        rows = import_rows()
        revision = call("customers.preview", rows=rows)["revision"]
        call("customers.apply", rows=rows, revision="stale", expect_error="已变动")
        assert call("workspace.snapshot")["waitingCount"] == 257
        assert call("assistant.pending", **scope)["composer"]["draft"] == "草稿 A"
        assert not call("assistant.fill", op="history")["total"]

        assert call("customers.apply", rows=rows, revision=revision)["count"] == len(rows)
        state = call("workspace.snapshot")
        assert state["customerCount"] == len(rows) and state["waitingCount"] == 0
        a, b = sorted(state["contacts"], key=lambda row: row["account"])
        assert a["id"] == b["id"] and a["threadId"] != b["threadId"]
        assert call("assistant.pending", **scope, lastPendingId=cursor)["linkedThread"] == a["threadId"]
        profile = call("customers.detail", id=a["id"])["row"]
        assert (profile["job"], profile["city"]) == ("教师", "已有城市")
        assert call("assistant.fill", op="history")["total"] == 1
        for thread, count in ((a, 130), (b, 125)):
            code = thread["account"]
            assert call("workspace.thread", threadId=thread["threadId"])["draft"] == f"草稿 {code}"
            history = transcript(call, thread["threadId"])
            expected = [f"{code}-{i}" for i in range(count)]
            if code == "A":
                expected += ["您的职业是什么？", "教师"]
                assert history[-2]["delivery"] == "已读"
            assert [m["text"] for m in history] == expected
            assert thread["preview"] == expected[-1] and thread["unreadMessages"] == count

        ticket, _ = probe(call, mock, grant(call))
        call("device.start", ticket=ticket, scope="single", peer=CONTACT, confirm=True,
             suggestFill=True, fillWhenLinked=True)
        assert poll(call, ticket)["duplicate"] == 2
        assert call("assistant.fill", op="history")["total"] == 1
        assert call("workspace.snapshot")["customerCount"] == len(rows)


def check_directory(call, runtime):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True)
    device = HistoryDevice(runtime).profile(SELF)
    args = dict(scope="all", includeArchived=True)
    ticket = call("device.probe", **grant(call), **args, me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, **args, background=True, confirm=True)
    until(lambda: device.commands("sync-settings"))
    device.emit("archive-ready")
    device.emit("private-directory", chats=[dict(phone=CONTACT, at=0), dict(phone=OTHER, at=0)])
    state = wait(lambda: call("workspace.snapshot"), lambda page: page["directoryOnlyCount"] == 2)
    assert not state["customerCount"] and not state["waitingCount"]
    scope = dict(account="A", phone=CONTACT, directoryGeneration=1)
    call("assistant.waitingDraft", **scope, generation=1, expectedDraft="", expectedFile="", text="待发")
    call("device.stop", ticket=ticket)

    rows = import_rows()
    revision = call("customers.preview", rows=rows)["revision"]
    assert call("customers.apply", rows=rows, revision=revision)["count"] == len(rows)
    state = call("workspace.snapshot")
    assert state["directoryOnlyCount"] == 1 and state["customerCount"] == len(rows)
    owner, = state["contacts"]
    assert call("assistant.pending", **scope)["linkedThread"] == owner["threadId"]
    thread = call("workspace.thread", threadId=owner["threadId"])
    assert thread["draft"] == "待发" and not thread["messages"]

    # A revoked grant must defer matching until reauthorized, even with no message body.
    scope["phone"] = OTHER
    call("assistant.authorize", account="A", archive=False)
    call("customers.save", name="后续关联", phone=OTHER)
    assert not call("assistant.pending", **scope)["linkedThread"]
    call("assistant.authorize", account="A", archive=True)
    assert call("assistant.pending", **scope)["linkedThread"]
    state = call("workspace.snapshot")
    assert not state["directoryOnlyCount"] and state["customerCount"] == len(rows) + 1
    assert not state["waitingCount"] and not call("assistant.fill", op="history")["total"]


if __name__ == "__main__":
    with TemporaryDirectory() as home, server() as mock:
        check(home, mock)
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check_directory(call, runtime)
    print("PASS CRM batch matching across messages and directory-only chats, drafts and one-time autofill")
