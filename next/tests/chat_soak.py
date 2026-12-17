"""Loopback WAHA, real Bridge and disposable SQLCipher data. Use --seconds 3600 for a long run."""
from argparse import ArgumentParser
import sys
from tempfile import TemporaryDirectory
from time import monotonic, time

from capture import group_chat, workspace
from device import CONTACT, OTHER, SELF, account, grant, jid, message, probe, server
from send_live import Replies, wait_for_result, wait_for_round


def connect(call, mock):
    ticket, ready = probe(call, mock, grant(call))
    assert ready["phase"] == "ready" and ready["phone"] == SELF, ready
    call("device.start", ticket=ticket, scope="all", confirm=True, background=True, send=True, interval=5)
    wait_for_round(call, 1)
    return ticket


def receive(call, ticket, fresh):
    previous = call("device.now", ticket=ticket)
    wait_for_round(call, previous["rounds"] + 1)
    result = call("device.poll", ticket=ticket)
    assert (result["linked"], result["pending"]) == (fresh, fresh), result
    assert not result["invalid"] and not result["skipped"], result
    if not fresh:
        assert result["duplicate"] == 3, result


def exchange(call, mock, ticket, target, n):
    stamp = int(time())
    original = message(CONTACT, f"I{n}", f"来信 {n}", stamp=stamp)
    incoming = original
    if n % 2:
        lid = "789456123456@lid"
        key = dict(remoteJid=lid, remoteJidAlt=jid(CONTACT), id=f"I{n}", fromMe=False)
        incoming = {**original, "from": lid, "id": original["id"].replace(jid(CONTACT), lid), "_data": dict(key=key)}
    mock.messages = {jid(CONTACT): [incoming], jid(OTHER): [message(OTHER, f"U{n}", f"陌生 {n}", stamp=stamp)]}
    receive(call, ticket, 1)
    snapshot = call("workspace.snapshot")
    assert snapshot["customerCount"] == 1 and snapshot["waitingCount"] == n
    row, = snapshot["contacts"]
    assert not row["outgoing"] and not row["delivery"] and row["preview"] == incoming["body"], row
    call("workspace.read", threadId=row["threadId"], lastId=row["lastId"])
    reply = f"reply {n}"
    call("workspace.draft", **target, text=reply)
    proof = dict(target, lastId=row["lastId"], expectedDraft=reply, expectedFile="")
    if n % 2:
        proof["quoteId"] = row["lastId"]
    approval = call("send.prepare", **proof)
    assert approval["phone"] == CONTACT and approval["text"] == reply
    request = call("send.start", **proof, operation=approval["operation"], confirm=True)
    wait_for_result(call, request, "sent")
    assert len(mock.posts) == n and mock.posts[-1][1]["text"] == reply
    assert mock.posts[-1][1].get("reply_to") == (original["id"] if n % 2 else None)
    sent = call("workspace.thread", **target)
    assert not sent["draft"] and sent["messages"][-1]["delivery"] == "服务器已接收"

    # Replay both inbound messages and the outbound echo, then replay with a stale receipt.
    for ack in (3, 1):
        mock.messages[jid(CONTACT)] = [dict(mock.reply, ack=ack), original]
        receive(call, ticket, 0)
        row, = call("workspace.snapshot", contactsOnly=True)["contacts"]
        assert row["outgoing"] and row["preview"] == reply and row["delivery"] == "已读", row
        assert row["lastId"] == sent["lastId"]
    mock.requests.clear()
    mock.pages.clear()


def verify(call, target, cycles):
    snapshot = call("workspace.snapshot")
    assert snapshot["customerCount"] == snapshot["total"] == 1 and snapshot["waitingCount"] == cycles
    pending, = call("assistant.coverage", kind="inbox")["rows"]
    assert pending["phone"] == OTHER and pending["waiting"] == cycles and pending["preview"] == f"陌生 {cycles}"
    # Read back every page from the reopened database, including messages outside the last 100.
    before, n = 0, cycles
    while True:
        page = call("workspace.thread", **target, before=before)
        messages = page["messages"]
        assert not page["draft"] and not page["deliveryWarning"]
        pairs = iter(reversed(messages))
        for sent, received in zip(pairs, pairs, strict=True):
            assert sent["text"] == f"reply {n}" and sent["outgoing"] and sent["delivery"] == "已读", sent
            assert received["text"] == f"来信 {n}" and not received["outgoing"], received
            n -= 1
        if not page["hasMore"]:
            break
        before = messages[0]["id"]
    assert n == 0, n
    for offset in range(0, cycles, 50):
        page = call("assistant.pending", account="A", phone=OTHER, offset=offset)
        assert page["total"] == cycles
        expected = [f"陌生 {cycles-i}" for i in range(offset, min(cycles, offset+50))]
        assert [r["body"] for r in page["rows"]] == expected


def soak(home, mock, seconds):
    mock.RequestHandlerClass = Replies
    mock.posts, mock.code, mock.delay = [], 200, False
    mock.chats = [dict(id=jid(CONTACT), archived=True), dict(id=jid(OTHER), archived=False)]
    mock.messages = {jid(CONTACT): [], jid(OTHER): []}
    with workspace(home, create=True) as call:
        auth = account(call)
        customer = group_chat(call, "回环测试", CONTACT)
        target = dict(account="A", generation=auth["generation"], phone=CONTACT, version=customer["version"],
                      customerId=customer["id"], threadId=customer["threadId"])
        ticket = connect(call, mock)
        start = monotonic()
        cycles = restarts = 0
        while monotonic() - start < seconds:
            cycles += 1
            exchange(call, mock, ticket, target, cycles)
            if cycles == 1 or cycles % 10 == 0:
                call("device.stop", ticket=ticket)
                assert not call("send.available", account="A", peer=CONTACT)["available"]
                ticket = connect(call, mock)
                assert call("device.poll", ticket=ticket)["duplicate"] == 3
                restarts += 1
                print(f"elapsed={monotonic()-start:.1f}s cycles={cycles} reconnects={restarts}", flush=True)
        elapsed = monotonic() - start
        call("device.stop", ticket=ticket)
    # This script has launched exactly one child, the real Bridge. The mock runs on a thread.
    if sys.platform in ("linux", "darwin"):
        import resource
        usage = resource.getrusage(resource.RUSAGE_CHILDREN)
        peak = usage.ru_maxrss / (1024 if sys.platform == "linux" else 1048576)
        print(f"Bridge peak RSS={peak:.1f} MiB CPU={usage.ru_utime+usage.ru_stime:.2f}s")
    with workspace(home) as call:
        verify(call, target, cycles)
    print(f"PASS {elapsed:.1f}s, {cycles} replies, {cycles} linked inbound, {cycles} pending, {restarts} reconnects")


if __name__ == "__main__":
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("shots", nargs="?", help="optional regression screenshot directory")
    parser.add_argument("--seconds", type=int, default=4)
    parser.add_argument("--http10", action="store_true", help="use a non-persistent HTTP/1.0 bridge")
    args = parser.parse_args()
    if args.http10:
        Replies.protocol_version = "HTTP/1.0"
    if args.seconds < 1:
        parser.error("--seconds must be positive")
    with TemporaryDirectory() as home, server() as mock:
        soak(home, mock, args.seconds)
