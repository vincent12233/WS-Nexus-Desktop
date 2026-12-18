"""A busy direct inbox must still receive and reply during history backfill."""
from tempfile import TemporaryDirectory
from time import time
from uuid import uuid4

from capture import group_customer, workspace
from device import CONTACT, OTHER, SELF, grant, poll
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import bind
from reconnect_queue import BURST
from seat_online import wait
from send_live import wait_for_result
from waiting_send import draft, start


# Keep four pages outstanding until the last page. A blocked pipe would hold
# the live packet, outbound echo and send confirmation behind the whole replay.
STREAM = BURST.replace("    if(q.key){", """
    if(q.key)assert.equal(q.privateHistoryWindow,4)
    if(q.action==='desktop-history-drained'){
        assert.equal(q.connectionId,connectionId)
        appendFileSync(path('commands'),JSON.stringify(q)+'\\n')
        if(next<20)history(next++)
        continue
    }
    if(q.key){""").replace("let connectionId,", """
let next=4, when
function history(i){
    const row={phone:'+12025550124',key:'H'+i,at:when+i,body:'history '+i,outgoing:false,notify:true}
    emit('private-batch',{flow:true,texts:[row,{...row,phone:'+12025550126'}]})
}
let connectionId,""").replace("    if(state==='burst'){", """
    if(state==='busy'){
        when=Math.floor(Date.now()/1000)-120
        process.stdout.cork()
        for(let i=0;i<4;i++)history(i)
        emit('private-text',{phone:fields.phone,key:'LIVE',at:when+121,body:'while sending',outgoing:false,notify:true})
        emit('private-text',{phone:fields.phone,key:fields.id,at:when+122,body:'reply',outgoing:true,ack:2})
        emit('private-sent',{id:fields.id})
        process.stdout.uncork()
    }else if(state==='burst'){""")


def check(call, runtime):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True)
    blocked, hidden = "+12025550126", "+12025550127"
    call("maintenance.exclude", phone=blocked[1:], reason="excluded")
    device = HistoryDevice(runtime).profile(SELF)
    args = dict(scope="all", includeArchived=True)
    ticket = call("device.probe", **grant(call), **args, me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    device.emit("private-directory", chats=[dict(phone=hidden, at=0)])
    device.emit("archive-wait")
    wait(lambda: call("device.poll", ticket=ticket), lambda item: item["archiveWaiting"])
    call("device.start", ticket=ticket, **args, send=True, background=True, confirm=True)
    until(lambda: device.commands("sync-settings"))

    def state():
        current = call("device.list")
        assert not current["errors"], current
        row, = current["rows"]
        return row

    def inbox():
        return call("assistant.coverage", kind="inbox", account="A")["rows"]

    before = call("device.list")["revision"]
    at = int(time()) - 60
    page = dict(state="private-directory", chats=[dict(phone=hidden, at=0)])
    device.emit("burst", rows=[
        page, dict(state="archive-limited"), dict(page, connectionId=str(uuid4())),
        dict(page, chats=page["chats"]*101), dict(page, chats=[
            dict(phone=hidden, at=0, archived=True), dict(phone=hidden, at="malformed"),
            dict(phone=hidden, at=at, jid="12025550127@g.us"), dict(phone=blocked, at=0),
            dict(phone=SELF, at=0), dict(phone="  "+hidden, at=at), dict(phone=OTHER, at=0),
            dict(phone=CONTACT, at=at), dict(phone=CONTACT, at=at)])])
    ready = wait(state, lambda row: row["directoryCount"] >= 2)
    assert ready["discovered"] == ready["directoryCount"] == 2
    assert call("device.list")["revision"] > before
    assert ready["added"] == 0 and ready["archiveLimited"]
    rows = inbox()
    assert {r["phone"] for r in rows} == {CONTACT, OTHER}, rows
    assert all(r["directoryOnly"] and not r["preview"] and not r["unread"] for r in rows)
    assert not call("assistant.pending", account="A", all=True)["total"]
    assert call("workspace.snapshot")["customerCount"] == 0

    device.private("first")
    wait(state, lambda row: row["liveReceived"] == 1)
    response = start(call, draft(call, "reply"))
    command, = until(lambda: device.commands("send"))
    device.emit("busy", id=command["id"], phone=CONTACT)
    wait_for_result(call, response, "sent")
    racing = wait(state, lambda row: row["liveReceived"] == 2)
    assert racing["historyReceived"] < 20 and racing["historyQueued"] > 0, racing
    assert len(device.commands("send")) == 1
    final = wait(state, lambda row: row["historyReceived"] == 20)
    assert final["historyQueued"] == 0 and final["added"] == 22 and final["directoryCount"] == 2
    wait(lambda: device.commands("desktop-history-drained"), lambda entries: len(entries) == 20)
    records = {r["phone"]: r for r in inbox()}
    assert set(records) == {CONTACT, OTHER}
    assert records[CONTACT]["waiting"] == 3 and records[CONTACT]["delivery"] == "已送达"
    assert records[OTHER]["waiting"] == 20 and not records[OTHER]["unread"]
    assert call("workspace.snapshot")["customerCount"] == 0

    # A bad replay for a pending or a linked recipient cannot invalidate
    # another message or replace an existing one. Neither should malformed JSON rows.
    group_customer(call, "existing customer", OTHER)
    conflict = dict(phone=CONTACT, key="LIVE", at=at, outgoing=False, body="corrupt replay")
    device.emit("private-batch", texts=[None, dict(conflict, at="bad"), conflict,
                                       dict(conflict, phone=OTHER, key="H0"),
                                       dict(conflict, phone=OTHER, key="LAST", body="valid after conflict")])
    result = wait(state, lambda row: row["historyReceived"] == 21)
    assert result["invalid"] == 4 and result["skipped"] >= 20, result
    assert "corrupt replay" not in [row["body"] for row in call("assistant.pending", phone=CONTACT)["rows"]]
    contact, = call("workspace.snapshot")["contacts"]
    records = call("workspace.thread", account="A", threadId=contact["threadId"], customerId=contact["id"])
    bodies = [row["text"] for row in records["messages"]]
    assert len(bodies) == 21 and "history 0" in bodies and "corrupt replay" not in bodies
    assert "valid after conflict" in bodies
    call("device.stop", ticket=ticket)

    # A single-peer grant cannot be broadened by a directory packet.
    args = dict(scope="single", peer=CONTACT, includeArchived=True)
    ticket = call("device.probe", **grant(call), **args, me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, **args, background=True, confirm=True)
    until(lambda: device.commands("add"))
    device.emit("burst", rows=[dict(state="archive-ready"), page,
                               dict(state="private-directory", chats=[dict(phone=CONTACT, at=0)])])
    device.private("scoped")
    assert wait(state, lambda row: row["added"] == 1)["directoryCount"] == 0
    assert {r["phone"] for r in inbox()} == {CONTACT}
    call("device.stop", ticket=ticket)


if __name__ == "__main__":
    with temporary_device(STREAM) as device_root, TemporaryDirectory() as home, workspace(home, create=True) as send:
        check(send, device_root)
    print("PASS authorized directory, concurrent live receipt, send confirmation and history flow control.")
