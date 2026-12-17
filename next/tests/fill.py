"""Batch filing from synthetic conversations through the encrypted desktop bridge."""
from tempfile import TemporaryDirectory

from capture import workspace, group_chat
from device import grant


def exchange(call, thread, question, answer):
    call("workspace.record", threadId=thread, text=question, outgoing=True)
    call("workspace.record", threadId=thread, text=answer, outgoing=False)


def customer(call, name, phone, account="A", **fields):
    data = dict(name=name, phone=phone, account=account)
    row = group_chat(call, **data)
    if fields:
        call("customers.save", id=row["id"], version=row["version"], **fields)
        row["version"] += 1
    return dict(row, **data)


def seed(call):
    for code in ("A", "B"):
        call("maintenance.account", operation="bind", code=code, role="assistant", scope="all", binding="测试"+code)
        call("assistant.authorize", account=code, archive=True)
    ready = customer(call, "待补甲", "0910000001")
    locked = customer(call, "锁定乙", "0910000002", locked=True)
    existing = customer(call, "已有丙", "0910000003", city="新德里")
    conflict = customer(call, "冲突丁", "0910000004")
    other = call("workspace.start", customerId=conflict["id"], account="B")
    exchange(call, ready["threadId"], "How long have you been investing?", "3 saal")
    exchange(call, ready["threadId"], "您今年几岁？", "35岁")
    exchange(call, locked["threadId"], "您的职业是什么？", "教师")
    exchange(call, existing["threadId"], "आप कहाँ रहते हैं?", "मुंबई")
    exchange(call, conflict["threadId"], "Which city?", "Delhi")
    exchange(call, other["threadId"], "Which city?", "Pune")
    assert call("assistant.analyze")["added"] == 6
    return dict(ready=ready, locked=locked, existing=existing, conflict=conflict)


def extended(call):
    # A second customer has a repeated answer, a clear negative and unrelated messages.
    person = customer(call, "待补戊", "0910000005", account="B")
    for question, answer in [
        ("What do you do?", "工程师"), ("Are you an investor?", "no"), ("What do you do?", "工程师"),
        ("Which city?", "Pune"), ("Which city? What is your age?", "36"), ("Which city?", "My friend lives in LA"),
        ("Your age?", "121"), ("What do you do?", "A"*121),
    ]:
        exchange(call, person["threadId"], question, answer)
    assert call("assistant.analyze")["added"] == 5
    return person


def preview(call, ids):
    rows = call("assistant.fill", op="preview", ids=ids)["rows"]
    assert {r["id"] for r in rows} == set(ids)
    assert all(bool(r["token"]) != bool(r["blocked"]) for r in rows)
    return rows


def selected(call, ids):
    return [dict(id=r["id"], token=r["token"]) for r in preview(call, ids) if not r["blocked"]]


def apply(call, rows, error=""):
    return call("assistant.fill", op="apply", rows=rows, confirm=True, expect_error=error)


def profile(call, person):
    return call("customers.detail", id=person["id"])["row"]


def review(call):
    before = call("assistant.facts")
    ids = [r["id"] for r in before["rows"]]
    call("assistant.fill", op="preview", ids=list(range(1, 52)), expect_error="50")
    profiles = call("customers.list")
    rows = preview(call, ids)
    assert call("customers.list") == profiles and call("assistant.facts") == before
    assert not call("assistant.fill", op="history")["rows"]
    assert sorted((r["field"], r["suggestion"]) for r in rows if not r["blocked"]) == [
        ("age", "35"), ("city", "Pune"), ("investor", "否"), ("job", "工程师"), ("years", "3 年")]
    blocked = {r["answer"]: r for r in rows if r["blocked"]}
    assert blocked["मुंबई"]["current"] == "新德里"
    for key, reason in [("教师", "锁定"), ("मुंबई", "已有"), ("工程师", "重复"), ("36", "明确"),
                        ("Delhi", "冲突"), ("Pune", "冲突")]:
        assert reason in blocked[key]["blocked"], blocked[key]
    # Filtering out the second assistant must not hide conflicting evidence.
    assert "冲突" in preview(call, [blocked["Delhi"]["id"]])[0]["blocked"]
    return [r["id"] for r in rows if not r["blocked"]]


def late_evidence(call, peer, valid):
    # An earlier question arrives after the preview. The answer now has ambiguous provenance.
    person = customer(call, "补收己", "0910000006", account="B")
    source = dict(phone=person["phone"], privateConfirmed=True, account="B", archived=True)
    question = dict(external="Q", direction="回复", stamp="2026-01-03 10:00", body="Which city?")
    answer = dict(external="A", direction="来信", stamp="2026-01-03 10:04", body="Beijing")
    count = call("workspace.snapshot")["customerCount"]
    assert peer("assistant.import", phone="0910000007", account="B", privateConfirmed=True,
                rows=[question, answer])["pending"] == 2
    assert call("workspace.snapshot")["customerCount"] == count
    assert peer("assistant.import", **source, rows=[question, answer])["linked"] == 2
    assert call("assistant.analyze")["added"] == 1
    fact, = call("assistant.facts", threadId=person["threadId"])["rows"]
    ids = [fact["id"]]
    accepted, = selected(call, ids)
    # A direct chat suggestion from the other assistant conflicts even across review queues.
    thread = peer("workspace.start", customerId=person["id"], account="A")["threadId"]
    message = peer("workspace.record", threadId=thread, text="Shanghai", outgoing=False)
    pending = peer("workspace.suggest", threadId=thread, messageId=message["id"], field="city", suggestion="Shanghai")
    assert "冲突" in preview(call, ids)[0]["blocked"]
    apply(call, [accepted], "重新预览")
    peer("workspace.decide", **pending, result="keep", version=person["version"])
    accepted, = selected(call, ids)
    peer("assistant.authorize", account="B", archive=False)
    assert "授权" in preview(call, ids)[0]["blocked"]
    apply(call, [accepted], "重新预览")
    peer("assistant.authorize", account="B", archive=True)
    accepted, = selected(call, ids)
    earlier = dict(question, external="Q2", stamp="2026-01-03 10:02", body="Your age?")
    assert peer("assistant.import", **source, rows=[earlier])["linked"] == 1
    apply(call, [valid, accepted], "重新预览")
    assert "证据" in preview(call, ids)[0]["blocked"]
    assert profile(call, person)["city"] == ""


def reassigned(call, peer):
    # Single review permits a manual field choice. Undo must never make a city eligible as a job.
    person = customer(call, "改列庚", "0910000008")
    exchange(call, person["threadId"], "Which city?", "Hangzhou")
    assert call("assistant.analyze")["added"] == 1
    fact, = call("assistant.facts", threadId=person["threadId"])["rows"]
    ids = [fact["id"]]
    accepted = selected(call, ids)
    for result in ("keep", "undo"):
        peer("assistant.resolve", id=fact["id"], customerId=person["id"], version=fact["version"], result=result, field="job")
    row, = preview(call, ids)
    assert row["blocked"] or row["field"] == "city"
    apply(call, accepted, "重新预览")


def stale(call, peer, ids, ready, other):
    chosen = selected(call, ids)
    assert len(chosen) == 5
    call("assistant.fill", op="apply", rows=chosen, expect_error="确认")
    apply(call, [chosen[0], chosen[0]], "重新预览")
    apply(call, [chosen[0], dict(chosen[1], token=chosen[0]["token"])], "重新预览")
    reassigned(call, peer)
    same = customer(call, "同号辛", "0810000123")
    exchange(call, same["threadId"], "Which city?", "Tokyo")
    assert call("assistant.analyze")["added"] == 1
    fact, = call("assistant.facts", threadId=same["threadId"])["rows"]
    approved = selected(call, [fact["id"]])
    assert len(approved) == 1
    customer(peer, "带加号壬", "+0810000123")
    apply(call, approved, "重新预览")
    assert "归属" in preview(call, [fact["id"]])[0]["blocked"]
    late_evidence(call, peer, chosen[0])
    chosen = selected(call, ids)
    peer("maintenance.exclude", phone="+"+other["phone"])
    apply(call, chosen, "重新预览")
    assert all("排除" in r["blocked"] for r in preview(call, ids) if r["account"] == "B")
    peer("maintenance.exclude", phone="+"+other["phone"], remove=True)

    # Revoking then restoring access must not revive an old approval.
    chosen = selected(call, ids)
    for op in ("pause", "resume"):
        peer("maintenance.account", operation=op, code="B", role="assistant", revision=grant(peer, "B")["revision"])
        if op == "pause":
            assert all("授权" in r["blocked"] for r in preview(call, ids) if r["account"] == "B")
            apply(call, chosen, "重新预览")
    peer("assistant.authorize", account="B", archive=True)
    apply(call, chosen, "重新预览")
    chosen = selected(call, ids)
    peer("customers.save", id=ready["id"], version=ready["version"], note="人工备注")
    apply(call, chosen, "重新预览")
    assert not call("assistant.fill", op="history")["rows"]
    assert not call("assistant.facts", done=True)["total"]
    assert profile(call, other)["version"] == other["version"]


def check(home):
    with workspace(home, create=True) as call, workspace(home) as peer:
        original = seed(call)
        ready = original["ready"]
        other = extended(call)
        call("registry.save", row=dict(phone=ready["phone"], slot="007", device="独立登记", role="助理", channel="", note=""))
        call("business.save", kind="开户", customer=ready["id"], title="合成记录", day="2025-10-03")
        registry, entries = call("registry.list"), call("business.entries")
        protected = [profile(call, original[key]) for key in ("locked", "existing", "conflict")]
        ids = review(call)
        stale(call, peer, ids, ready, other)
        first, second = profile(call, ready), profile(call, other)
        accepted = selected(call, ids)
        result = apply(call, accepted)
        batch = result["batch"]
        assert result["count"] == 5 and result["customers"] == 2
        assert profile(peer, ready) == dict(first, age="35", years="3 年", version=first["version"]+1)
        assert profile(peer, other) == dict(second, city="Pune", job="工程师", investor="否", version=second["version"]+1)
        assert peer("registry.list") == registry and peer("business.entries") == entries
        apply(call, accepted, "重新预览")
        done = peer("assistant.facts", done=True)["rows"]
        assert {r["id"] for r in done} == set(ids)
        assert all(r["result"] == "accept" and r["chosen"] == r["suggestion"] and r["batched"] and not r["canUndo"] for r in done)
        assert all("已处理" in r["blocked"] for r in preview(call, ids))
        fact = done[0]
        peer("assistant.resolve", id=fact["id"], customerId=fact["customerId"], version=fact["version"],
             result="undo", expect_error="变更")
        peer("customers.undo", batch=batch, expect_error="补档")

    with workspace(home) as call:
        history, = call("assistant.fill", op="history")["rows"]
        assert history["batch"] == batch and not history["undone"]
        assert {(r["name"], r["account"], r["field"]) for r in history["items"]} == {
            (r["name"], r["account"], r["field"]) for r in done}
        call("assistant.fill", op="undo", batch=batch, expect_error="确认")
        call("maintenance.exclude", phone=ready["phone"])
        call("assistant.fill", op="undo", batch=batch, confirm=True, expect_error="撤销")
        assert profile(call, other)["job"] == "工程师"
        call("maintenance.exclude", phone=ready["phone"], remove=True)
        call("assistant.fill", op="undo", batch=batch, confirm=True)
        assert profile(call, ready) == dict(first, version=first["version"]+2)
        assert profile(call, other) == dict(second, version=second["version"]+2)
        assert not call("assistant.facts", done=True)["total"]
        assert call("assistant.fill", op="history")["rows"][0]["undone"]
        call("assistant.fill", op="undo", batch=batch, confirm=True, expect_error="撤销")
        apply(call, accepted, "重新预览")

        # A correction on one profile blocks undo of the entire second batch.
        again = apply(call, selected(call, ids))
        assert again["batch"] != batch and again["count"] == 5
        previous = call("assistant.fill", op="history", offset=1)
        assert previous["total"] == 2 and [r["batch"] for r in previous["rows"]] == [batch]
        call("customers.save", id=other["id"], version=profile(call, other)["version"], job="人工更正")
        call("assistant.fill", op="undo", batch=again["batch"], confirm=True, expect_error="撤销")
        assert profile(call, ready)["years"] == "3 年" and profile(call, other)["job"] == "人工更正"
        assert call("assistant.facts", done=True)["total"] == 5
        assert [profile(call, original[k]) for k in ("locked", "existing", "conflict")] == protected
        assert call("registry.list") == registry and call("business.entries") == entries


if __name__ == "__main__":
    with TemporaryDirectory() as home:
        check(home)
    print("Batch filing preview, consent, conflict checks, source freshness, atomic undo and isolation passed.")
