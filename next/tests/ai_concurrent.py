"""Automatic filing and inbox advice share the serial model lease. No external network."""
import json
from tempfile import TemporaryDirectory
from time import monotonic, sleep

from capture import group_chat, workspace
from model import service


def check(call, filing, inbox):
    call("maintenance.account", operation="bind", code="A", role="assistant", binding="测试助理", scope="all")
    call("assistant.authorize", account="A", archive=True, model=True)
    contacts = [group_chat(call, f"测试客户{i}", f"+1202555018{i}") for i in range(4)]
    cities = ["Delhi", "Mumbai"]
    questions = ["明天几点开始营业？", "下周有什么活动？"]
    reply = dict(summary="询问安排", priority="普通", followUp="核对具体时间", reply="我来确认时间。")
    filing.answer = "[1]"
    inbox.answer = json.dumps(reply, ensure_ascii=False)

    def start(action, server, name, **options):
        endpoint = dict(provider="local", port=server.server_port)
        plan = call(action, op="preview", account="A", generation=1, model=name, limit=2, **endpoint, **options)
        return call(action, op="start", token=plan["token"], confirm=True, confirmHost=plan["host"],
                    confirmFill=options.get("fill", False), **endpoint)["job"]["id"]

    def status(action, job_id):
        job = call(action, op="status")["job"]
        assert job["id"] == job_id and not job["error"], job
        return job

    for contact, city in zip(contacts, cities):
        call("workspace.record", threadId=contact["threadId"], outgoing=True, text="Which city?")
        call("workspace.record", threadId=contact["threadId"], outgoing=False, text=city)

    # Keep the first model busy while the second task starts and new letters arrive.
    filing.wait.clear()
    inbox.wait.clear()
    try:
        auto_id = start("model.auto", filing, "filing-test", history=True, fill=True)
        assert filing.started.wait(10)
        advice_id = start("model.inbox", inbox, "advice-test")
        for contact, question in zip(contacts[2:], questions):
            call("workspace.record", threadId=contact["threadId"], outgoing=False, text=question)
            call("workspace.draft", threadId=contact["threadId"], text="原草稿")

        # Both queues have two requests ready. Neither may exhaust its budget
        # before the other gets the lease, or try to send while the lease is held.
        assert not inbox.started.wait(0.5)
        assert status("model.inbox", advice_id)["requests"] == 0
        filing.started.clear()
        filing.wait.set()
        assert inbox.started.wait(10)
        assert status("model.auto", auto_id)["filled"] == 1
        assert not filing.started.is_set()
        filing.wait.clear()
        inbox.wait.set()
        assert filing.started.wait(10)
        assert status("model.inbox", advice_id)["completed"] == 1
        assert len(inbox.posts) == 1
    finally:
        filing.wait.set()
        inbox.wait.set()

    deadline = monotonic() + 10
    while True:
        a = status("model.auto", auto_id)
        b = status("model.inbox", advice_id)
        if a["phase"] == b["phase"] == "limit":
            break
        assert monotonic() < deadline, (a, b)
        sleep(0.05)

    assert a["requests"] == a["filled"] == b["requests"] == b["completed"] == 2
    assert [post["model"] for post in filing.posts] == ["filing-test"] * 2
    assert [post["model"] for post in inbox.posts] == ["advice-test"] * 2
    assert [json.loads(p["messages"][1]["content"])[0]["answer"] for p in filing.posts] == cities
    assert [json.loads(p["messages"][1]["content"]) for p in inbox.posts] == [dict(text=q) for q in questions]
    stored = {r["id"]: r["city"] for r in call("customers.list")["rows"]}
    assert [stored[c["id"]] for c in contacts] == cities + ["", ""]
    reviews = call("model.inbox", op="list", account="A")["rows"]
    assert {r["threadId"] for r in reviews} == {c["threadId"] for c in contacts[2:]}
    assert all(r["status"] == "待核对" and r["reply"] == reply["reply"] for r in reviews)
    for contact in contacts[2:]:
        chat = call("workspace.thread", threadId=contact["threadId"])
        assert chat["draft"] == "原草稿" and len(chat["messages"]) == 1
    assert call("business.tasks")["total"] == 0


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as client, service() as filing, service() as inbox:
        check(client, filing, inbox)
    print("Shared lease, fair scheduling, independent model budgets, evidence and draft isolation passed.")
