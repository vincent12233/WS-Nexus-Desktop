"""The WhatsApp Web sidebar can only look up an existing, unambiguous CRM owner."""
from tempfile import TemporaryDirectory

from capture import workspace
from device import CONTACT, OTHER, account, grant
from pending_customer import messages


def check(call):
    for code in ("A", "B"):
        account(call, code)
    call("maintenance.account", operation="bind", role="support", code="S", binding="客服", scope="all")
    query = dict(account="A", generation=1, phone=CONTACT)

    def lookup(**changes):
        return call("web.peer", **(query | changes))

    def change(operation, **options):
        call("maintenance.account", operation=operation, role="assistant", code="A",
             revision=grant(call)["revision"], **options)

    phrase, = call("web.phrases", account="A", generation=1, operation="add", body="常用问候")
    assert not call("web.phrases", account="B", generation=1, operation="remove", id=phrase["id"])
    assert call("web.phrases", account="A", generation=1) == [phrase]
    call("web.phrases", account="A", generation=2, expect_error="授权")
    assert not call("web.phrases", account="A", generation=1, operation="remove", id=phrase["id"])

    # Native profile identifiers must never be available through the local page.
    call("web.profile", **query, expect_error="没有这项操作")
    for invalid in ("", " A", "S", "unknown", "A\0B"):
        call("web.peer", **dict(query, account=invalid), expect_error="授权")
    for generation in (-1, 0, 2):
        call("web.peer", **dict(query, generation=generation), expect_error="授权")
    for phone in (CONTACT[1:], CONTACT+" ", "+0123456789", "+1234", CONTACT+"@lid", "+١٢٣٤٥٦٧٨٩", None):
        call("web.peer", **dict(query, phone=phone), expect_error="国家区号")

    assert lookup() == {"status": "waiting", "portraitId": 0}
    assert not call("workspace.snapshot")["customerCount"]
    assert not call("assistant.pending", account="A")["total"]
    assert messages(call, "A", CONTACT)["pending"] == 2
    assert lookup() == {"status": "waiting", "portraitId": 0}
    assert not call("workspace.snapshot")["customerCount"]
    assert lookup(details=True)["pending"] == 2
    assert lookup(account="B", details=True)["pending"] == 0
    # The CRM write performs linkage. The sidebar never opens a thread for B.
    customer = call("customers.save", name="同号原档", phone=CONTACT, city="广州", job="教师", years="5", channel="已有渠道")
    before = call("workspace.snapshot")
    row, = before["contacts"]
    expected = dict(status="matched", customerId=customer["id"], name="同号原档", city="广州", job="教师", years="5", channel="已有渠道",
                    version=row["version"], hasPhoto=False, groupName="")
    assert lookup() == dict(expected, threadId=row["threadId"])
    assert lookup(account="B") == dict(expected, threadId=0)
    assert len(call("workspace.thread", threadId=row["threadId"])["messages"]) == 2
    assert before["customerCount"] == 1 and before["waitingCount"] == 0
    assert call("workspace.snapshot")["contacts"] == before["contacts"]

    call("customers.save", name="区号待核对", phone=OTHER[1:])
    assert lookup(phone=OTHER) == {"status": "blocked"}
    assert lookup(phone=OTHER, details=True)["reason"] == "ownership"
    exact = call("customers.save", name="国际号码", phone=OTHER)
    assert lookup(phone=OTHER)["customerId"] == exact["id"]
    call("maintenance.exclude", phone=CONTACT[1:])
    assert lookup() == {"status": "blocked"}
    assert lookup(details=True)["reason"] == "excluded"
    call("maintenance.exclude", phone=CONTACT[1:], remove=True)
    assert lookup()["customerId"] == customer["id"]
    call("customers.archive", id=customer["id"], version=1, reason="合成归档")
    assert lookup() == {"status": "blocked"}
    assert lookup(details=True)["reason"] == "archived"
    for operation, args in (("pause", {}), ("scope", {"scope": "none"}), ("delete", {"confirm": True})):
        change(operation, **args)
        call("web.peer", **query, expect_error="授权")
        if operation == "pause":
            change("resume")
        elif operation == "scope":
            change("scope", scope="all")
    call("maintenance.account", operation="bind", role="assistant", code="A", binding="重用",
         scope="all", confirm=True, expect_error="已删除")
    call("session.lock")
    call("web.peer", **query, expect_error="锁定")


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call)
    print("Read-only web CRM lookup, delayed matching, account isolation and access revocation passed.")
