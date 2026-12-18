"""Encrypted Bridge and synthetic local devices. Only the WAHA double uses loopback."""
import json
import shutil
from tempfile import TemporaryDirectory
from time import time
from uuid import uuid4

from playwright.sync_api import expect, sync_playwright

import desktop
from DirectGroups.seat_ui import check as seat_ui
from capture import PASSWORD, workspace
from device import grant, poll, rejected, solid_png
from device_direct import temporary_device, until
from group_sync import GRANT, SELF as MONITOR, wait_background
from seat_online import (FIRST, PEER, SECOND, SELF, TITLE, VIP, Server, connect as open_waha,
                         directory, draft, review, settled, wait, watch)


# Each launch has its own command log (no keys) and injection file. A real helper
# is never copied into the test folder. Room and monitor authority are disjoint.
FAKE = r"""
import assert from 'node:assert/strict'
import {createInterface} from 'node:readline'
import {createHash,randomUUID} from 'node:crypto'
import {readFileSync,writeFileSync,existsSync,appendFileSync,unlinkSync} from 'node:fs'
const config=JSON.parse(readFileSync(new URL('profile',import.meta.url)))
const {phone,qr,groups,monitor,desktop}=config
const path=name=>new URL(config.run+'/'+name,import.meta.url)
const sourceIdentity=createHash('sha256').update('WSNexus/inbox/1/'+phone.slice(1)).digest('hex')
let connectionId,watch=new Map(),ready=false,assistant=false,members=false
function emit(state, fields={}) {
    if(state==='online'){
        writeFileSync('device.sealed','synthetic marker')
        connectionId=randomUUID()
        ready=false
        watch.clear()
    }
    process.stdout.write('WSN1 '+JSON.stringify({state,sourceIdentity,connectionId,...fields})+'\n')
}
setInterval(()=>{
    if(!existsSync(path('packet')))return
    const {state,...fields}=JSON.parse(readFileSync(path('packet')))
    emit(state,fields)
    unlinkSync(path('packet'))
},20).unref()
for await (const line of createInterface({input:process.stdin})){
    const q=JSON.parse(line)
    if(q.key){
        assert.equal(Buffer.from(q.key,'base64').length,32)
        assistant=desktop && q.desktopPrivate===true
        if(assistant)assert(!monitor && !q.desktopGroups && q.privateAccounts.length===0)
        else assert(q.desktopGroups && q.allGroups && q.groupChat===!monitor && !q.privateAccounts && !q.watchGroups?.length)
        emit('connecting')
        if(qr && !existsSync('device.sealed'))emit('qr',{image:'__PNG__'})
        else emit('online')
        continue
    }
    appendFileSync(path('commands'),JSON.stringify(q)+'\n')
    if(assistant && ['add','media-setting','sync-settings','media-fetch','customer-checked'].includes(q.action))continue
    assert.equal(q.connectionId,connectionId)
    if(assistant && ['send','desktop-retry-sync'].includes(q.action))continue // The test supplies results.
    if(desktop && q.action.startsWith('desktop-history')){
        assert(!monitor)
        assert.match(q.request,/^[0-9a-f]{32}$/)
        if(q.action==='desktop-history-cancel')continue
        assert.equal(q.action,'desktop-history')
        if(assistant)assert(q.phone && !q.jid && !q.token)
        else assert(!q.phone && q.token && watch.get(q.jid)===q.token)
    }else if(q.action==='groups-refresh'){
        assert.match(q.request,/^[0-9a-f]{32}$/)
        emit('directory',{result:'catalog',request:q.request,groups})
        ready=true
    }else if(q.action==='watch-groups'){
        assert(ready && (monitor || (!q.members && !q.events)))
        // Match the real helper. An unchanged slot with the same grant is not fetched twice.
        const previous=members===q.members?watch:new Map()
        members=q.members
        watch=new Map()
        for(const {jid,token} of q.groups){
            assert.match(token,/^[0-9a-f]{32}$/)
            assert(groups.some(g=>g.id===jid))
            watch.set(jid,token)
            if(q.members && previous.get(jid)!==token && !existsSync(path('hold'))){
                const people=config.rosters?.[jid]??[{identity:'12025550126@s.whatsapp.net',phone:'+12025550126'},{identity:'9988@lid',phone:''}]
                emit('roster',{jid,token,at:Math.floor(Date.now()/1000),people,complete:true})
            }
        }
    }else if(q.action==='group-profile'){
        if(q.cancel)continue
        const {jid,token,request,identity,phone}=q
        assert(monitor && watch.get(jid)===token && token)
        assert.match(request,/^[0-9a-f]{32}$/)
        assert.equal(typeof q.name,'boolean')
        assert.equal(typeof q.photo,'boolean')
        if(!existsSync(path('hold-profile')))emit('group-profile',{request,jid,token,identity,phone,
            result:'ok',name:q.name?'设备显示名':'',data:q.photo?'__PNG__':''})
    }else if(q.action==='group-media-fetch'){
        assert(!monitor && q.request && typeof q.allow==='boolean')
    }else if(q.action==='monitor-action'){
        const {jid,operation,id}=q
        assert(monitor && ready && groups.some(g=>g.id===jid))
        emit('monitor-result',{jid,operation,id,ok:true,dispatched:true})
    }else if(q.action==='group-send'){
        const {jid,token,id,text,file}=q
        assert(!monitor && watch.get(jid)===token && token)
        if(file)assert(text.length<=1024)
        if(text==='refuse'||text==='interrupt')emit('group-send-error',{jid,token,id,dispatched:text==='interrupt'})
        else emit('group-text',{jid,token,id,body:file?'[附件] '+file.name+(text?'\n'+text:''):text,submitted:true,outgoing:true,author:'我',at:Math.floor(Date.now()/1000)})
    }else assert.fail(q.action)
}
"""


class Fixture:
    def __init__(self, runtime):
        self.runtime = runtime

    def profile(self, phone, qr=False, desktop=False, rosters=None):
        self.run = self.runtime / uuid4().hex
        self.run.mkdir()
        groups = [dict(id=jid, title=TITLE) for jid in (FIRST, SECOND)]
        profile = dict(run=self.run.name, phone=phone, qr=qr, groups=groups, monitor=phone == MONITOR, desktop=desktop,
                       rosters=rosters)
        (self.runtime / "profile").write_text(json.dumps(profile))
        return self

    def commands(self, action):
        log = self.run / "commands"
        if not log.exists():
            return []
        # The fixture appends JSON lines while tests poll. A partial last line belongs to the next poll.
        lines = log.read_bytes().split(b"\n")[:-1]
        return [row for row in map(json.loads, lines) if row["action"] == action]

    def watch(self):
        commands = self.commands("watch-groups")
        return {r["jid"]: r["token"] for r in commands[-1]["groups"]} if commands else {}

    def emit(self, state, **fields):
        packet = self.run / "packet"
        until(lambda: not packet.exists())
        temp = self.run / "packet.tmp"
        temp.write_text(json.dumps(dict(state=state, **fields)))
        temp.replace(packet)

    def incoming(self, jid, text, **overrides):
        data = dict(jid=jid, body=text, id=uuid4().hex, token=until(lambda: self.watch().get(jid)),
                    author="12025550133@s.whatsapp.net", at=int(time()), notify=True, outgoing=False)
        self.emit("group-text", **{**data, **overrides})


def bind(call, code, role):
    call("maintenance.account", operation="bind", code=code, role=role, binding="测试设备-" + code,
         scope="all", transport="device")


def open_seat(call, device, code, role, phone, send=False, pair=False, send_files=False):
    access = dict(grant(call, code), role=role, transport="device")
    assert call("device.info", **access)["installed"]
    device.profile(phone, qr=pair)
    ticket = call("device.probe", **access, me=phone, scope="rooms", consent=True, manage=True)["ticket"]
    if pair:
        assert poll(call, ticket)["status"] == "SCAN_QR_CODE"
        call("device.code", ticket=ticket, confirm=True)
        assert call("device.poll", ticket=ticket)["image"] == "data:image/png;base64," + solid_png()
        device.emit("online")
    state = wait(lambda: call("device.poll", ticket=ticket), lambda r: r["phase"] == "ready")
    assert state["phone"] == phone and not device.commands("groups-refresh")
    seat = dict(account=code, role=role, ticket=ticket)
    call("device.start", **seat, scope="rooms", background=True, confirm=True, send=send, sendFiles=send_files)
    assert [g["jid"] for g in directory(call, seat)["rows"]] == [FIRST, SECOND]
    assert not device.watch()
    return seat


def replies(call, device, room):
    for index, (text, expected) in enumerate([("本机确认", "sent"), ("refuse", "failed"), ("interrupt", "unknown")]):
        proof = review(call, draft(call, room, text))
        assert len(device.commands("group-send")) == index
        call("seat.send", **proof)
        result = wait(lambda: call("seat.poll", **proof), lambda r: r["phase"] != "sending")
        assert result["phase"] == expected, result
        call("seat.send", **proof, expect_error="授权")
        state = call("assistant.room", **room)
        assert state["draft"] == ("" if expected == "sent" else text)
        assert [row["text"] for row in state["messages"] if row["outgoing"]] == ["本机确认"]
    assert state["needsReview"]
    call("seat.send", **review(call, proof), expect_error="阻止重发")
    assert len(device.commands("group-send")) == 3
    call("seat.resolve", **review(call, proof), verified="failed")
    assert not call("assistant.room", **room)["needsReview"]


def switch_transport(call, device, room):
    # WAHA includes the participant in the ID. Direct supplies a bare message key.
    with Server() as server:
        previous = server.messages["vip", FIRST][0]
        previous.update(id=f"false_{FIRST}_NOTICE_{PEER}", body="VIP 只读")
        server.incoming("vip", FIRST, "本机同步")["id"] = f"false_{FIRST}_PAGE_{PEER}"
        waha = open_waha(call, server, "vip", "V", send=False)
        rounds = settled(call, waha)["rounds"]
        watch(call, waha, FIRST, room["id"])
        assert settled(call, waha, rounds)["duplicate"] == 1
        call("device.stop", **waha)
        assert not server.posts
    vip = open_seat(call, device, "V", "vip", VIP)
    current = watch(call, vip, FIRST, room["id"])
    device.incoming(FIRST, "本机同步", id="PAGE")
    device.incoming(FIRST, "切回直连")
    result = wait(lambda: call("assistant.room", **current), lambda r: r["messages"][-1]["text"] == "切回直连")
    assert [row["text"] for row in result["messages"]] == ["VIP 只读", "本机同步", "切回直连"]
    assert result["draft"] == "禁止发送"
    call("device.stop", **vip)


def check_media(call, runtime):
    bind(call, "S", "support")
    device = Fixture(runtime)
    seat = open_seat(call, device, "S", "support", SELF)
    room = call("seat.watch", **seat, id=0, jid=FIRST, title=TITLE, confirm=True, media=True)
    other = watch(call, seat, SECOND)
    until(lambda: SECOND in device.watch())
    grants = device.commands("watch-groups")[-1]["groups"]
    assert {g["jid"] for g in grants if g["media"]} == {FIRST}
    data = dict(jid=FIRST, token=device.watch()[FIRST], author="12025550133@s.whatsapp.net",
                outgoing=False, notify=True, at=int(time()), name="课程.png", mime="image/png", id="photo")

    def offer(**overrides):
        request = uuid4().hex
        device.emit("group-media-offer", request=request, **{**data, **overrides})
        return until(lambda: next((q for q in device.commands("group-media-fetch") if q["request"] == request), None))["allow"]

    call("maintenance.exclude", phone="12025550134", reason="群附件排除")
    assert not offer(author="12025550134@s.whatsapp.net")
    assert not offer(author="123@lid")
    assert offer()
    device.emit("group-media", **data, data=solid_png(), caption="上课时间")
    state = wait(lambda: call("assistant.room", **seat, id=room["id"]), lambda r: r["unread"] == 1)
    photo, = state["messages"]
    assert photo["filename"] == "课程.png" and photo["text"] == "[附件] 课程.png\n上课时间"
    assert not offer()
    assert call("assistant.room", **seat, id=room["id"], op="file", messageId=photo["id"])["data"] == solid_png()
    call("assistant.room", **other, op="file", messageId=photo["id"], expect_error="没有该附件")
    assert offer(id="late")
    call("seat.unwatch", **seat, id=room["id"])
    watch(call, seat, FIRST, room["id"])
    until(lambda: device.watch().get(FIRST) not in (None, data["token"]))
    device.emit("group-media", **dict(data, id="late"), data=solid_png())
    device.incoming(FIRST, "重新授权文字")
    state = wait(lambda: call("assistant.room", **seat, id=room["id"]), lambda r: len(r["messages"]) >= 2)
    assert [m["text"] for m in state["messages"]] == [photo["text"], "重新授权文字"]


def check_seats(call, runtime):
    bind(call, "S", "support")
    bind(call, "V", "vip")
    call("registry.save", row=dict(phone="+12025550133", device="仅登记", slot="003"))
    registry = call("registry.list")
    device = Fixture(runtime)
    access = dict(grant(call, "S"), role="support", transport="device")
    call("device.probe", **access, me=SELF, scope="rooms", manage=True, expect_error="授权")
    call("device.probe", **access, me=SELF, scope="all", manage=True, consent=True, expect_error="授权")
    device.profile(VIP)
    wrong = call("device.probe", **access, me=SELF, scope="rooms", manage=True, consent=True)
    rejected(lambda: poll(call, wrong["ticket"]), "身份")
    assert not device.commands("groups-refresh")
    call("device.forget", **access, confirm=True)

    support = open_seat(call, device, "S", "support", SELF, send=True, pair=True)
    call("seat.watch", **support, id=0, jid=FIRST, title=TITLE, expect_error="授权")
    call("seat.watch", **support, id=0, jid=FIRST, title="旧名字", confirm=True, expect_error="授权")
    room = watch(call, support, FIRST)
    old = until(lambda: device.watch().get(FIRST))
    call("seat.unwatch", **room)
    until(lambda: not device.watch())
    assert watch(call, support, FIRST, room["id"]) == room
    until(lambda: device.watch().get(FIRST) not in (None, old))
    device.incoming(FIRST, "停止前的令牌", token=old)
    device.emit("group-text", jid=SECOND, token=device.watch()[FIRST], body="未选的同名群", author="9988@lid",
                id="OTHER", at=int(time()), outgoing=False)
    for _ in range(2):
        device.incoming(FIRST, "群内来信", id="NOTICE")
    device.incoming(FIRST, "匿名成员", author="9988@lid")
    received = wait(lambda: call("assistant.room", **room), lambda page: len(page["messages"]) >= 2)
    assert [(r["text"], r["sender"]) for r in received["messages"]] == [
        ("群内来信", "+12025550133"), ("匿名成员", "9988@lid")]
    call("assistant.room", **room, op="read", last=received["through"])
    proof = review(call, draft(call, room, "暂缓提交"))
    device.emit("archive-wait")
    wait(lambda: call("device.poll", **support), lambda row: row["archiveWaiting"])
    call("seat.prepare", **proof, expect_error="归档")
    device.emit("archive-ready")
    wait(lambda: call("device.poll", **support), lambda row: not row["archiveWaiting"])
    call("seat.send", **proof, expect_error="授权")
    replies(call, device, room)

    original, anonymous = received["messages"]
    call("seat.prepare", **draft(call, room, "核对引用"), quoteId=anonymous["id"], expect_error="重新核对")
    source = "NOTICE"
    for sender, text in [("+12025550133", "回复成员"), (SELF, "补充自己的回复")]:
        proof = review(call, dict(draft(call, room, text), quoteId=original["id"]))
        call("seat.send", **proof)
        result = wait(lambda: call("seat.poll", **proof), lambda r: r["phase"] != "sending")
        assert result["phase"] == "sent", result
        command = device.commands("group-send")[-1]
        assert command["quote"] == dict(id=source, outgoing=sender == SELF, sender=sender, text=original["text"])
        original = call("assistant.room", **room)["messages"][-1]
        source = command["id"]

    # New connections need a fresh catalog and a matching selection before accepting live events.
    previous = device.commands("groups-refresh")[-1]["connectionId"]
    previous_token = device.watch()[FIRST]
    device.emit("reconnecting")
    wait(lambda: call("device.poll", **support), lambda row: row["phase"] == "reconnecting")
    assert not call("seat.directory", **support)["ready"]
    device.emit("online")
    assert directory(call, support)["rows"][0]["watching"]
    current = device.commands("groups-refresh")[-1]["connectionId"]
    assert current != previous
    until(lambda: device.commands("watch-groups")[-1]["connectionId"] == current and device.watch().get(FIRST))
    assert device.watch()[FIRST] != previous_token
    device.incoming(FIRST, "重连前的令牌", token=previous_token)
    device.incoming(FIRST, "旧连接延迟来信", connectionId=previous)
    device.incoming(FIRST, "重连后")
    state = wait(lambda: call("assistant.room", **room), lambda page: page["messages"][-1]["text"] == "重连后")
    assert len(state["messages"]) == 6, state

    other = Fixture(runtime)
    vip = open_seat(call, other, "V", "vip", VIP)
    second = watch(call, vip, FIRST)
    other.incoming(FIRST, "VIP 只读", id="NOTICE")
    received = wait(lambda: call("assistant.room", **second), lambda page: page["messages"])
    assert [m["text"] for m in received["messages"]] == ["VIP 只读"]
    call("seat.prepare", **draft(call, second, "禁止发送"), expect_error="只允许接收")
    assert not other.commands("group-send")
    call("maintenance.account", operation="revoke", code="S", role="support", revision=1, confirm=True)
    wait(lambda: call("device.list"), lambda result: all(r["account"] != "S" for r in result["rows"]))
    rejected(lambda: call("seat.directory", **support), "授权|结束")
    archived = call("assistant.room", **room)
    assert not archived["enabled"] and archived["messages"] == state["messages"]
    assert call("assistant.room", **second)["draft"] == "禁止发送"
    call("device.stop", **vip)
    switch_transport(call, other, second)
    access = dict(grant(call, "V"), role="vip", transport="device")
    assert call("device.info", **access)["remembered"]
    call("device.forget", **access, confirm=True)
    assert not call("device.info", **access)["remembered"]
    assert call("registry.list") == registry and call("workspace.snapshot")["customerCount"] == 0
    assert call("assistant.pending", all=True)["total"] == 0



def check_monitor(call, runtime):
    bind(call, "", "monitor")
    call("registry.save", row=dict(phone="+12025550126", device="仅登记", slot="006"))
    registry = call("registry.list")
    fixture = Fixture(runtime)
    probe = dict(**GRANT, transport="device", me=MONITOR)
    assert call("groupSync.info", **GRANT)["installed"]
    call("groupSync.probe", **probe, expect_error="同意")

    def start(pair=False, actions=False, **settings):
        fixture.profile(MONITOR, qr=pair)
        ticket = call("groupSync.probe", **probe, consent=True, monitorActions=actions)["ticket"]

        def phase(target):
            return wait(lambda: call("groupSync.poll", ticket=ticket), lambda state: state["phase"] == target)

        if pair:
            assert not phase("pair").get("image")
            call("groupSync.code", ticket=ticket, confirm=True)
            assert phase("code")["image"] == "data:image/png;base64," + solid_png()
            fixture.emit("online")
        assert phase("ready")["phone"] == MONITOR
        assert not fixture.commands("groups-refresh")
        call("groupSync.start", ticket=ticket, phone=MONITOR, confirm=True, **settings)
        return ticket if settings.get("background") else phase("done")

    def groups():
        return {r["externalId"]: r for r in call("groups.coverage", generation=1)["rows"]}

    def progress(**expected):
        state = wait_background(call, lambda s: s["errors"] or s["rows"]
                                and all(s["rows"][0][k] == v for k, v in expected.items()))
        assert not state["errors"], state
        return state["rows"][0]

    assert start(pair=True)["changed"] == 2
    assert not fixture.commands("watch-groups") and set(groups()) == {FIRST, SECOND}
    assert call("workspace.snapshot")["customerCount"] == 0
    settings = dict(background=True, interval=15, confirmBackground=True)
    rejected(lambda: start(members=True, **settings), "名册")
    assert not fixture.commands("groups-refresh")
    rejected(lambda: start(events=True, **settings), "进退群")
    assert not fixture.commands("groups-refresh")

    ticket = start(actions=True, **settings)
    progress(phase="waiting")
    auth = dict(ticket=ticket, phone=MONITOR, generation=1)
    group = next(g for g in call("groups.batchTargets", generation=1) if g["externalId"] == FIRST)
    assert not fixture.commands("monitor-action")
    for operation in ("send", "admins"):
        batch = call("groupSync.actionTargets", **auth)
        args = dict(**auth, grant=batch["grant"], id=group["id"], externalId=FIRST, version=group["version"],
                    operation=operation, text="测试文字" if operation == "send" else "")
        call("groupSync.action", **args, expect_error="核对")
        call("groupSync.action", **dict(args, externalId=SECOND), confirm=True, expect_error="编号")
        request = call("groupSync.action", **args, confirm=True)["request"]
        result = wait(lambda: call("groupSync.actionPoll", **auth, request=request), lambda r: not r["pending"])
        assert result["state"] == "ok"
        call("groupSync.action", **args, confirm=True, expect_error="编号")
    assert [r["operation"] for r in fixture.commands("monitor-action")] == ["send", "admins"]
    assert call("groups.directory", groupId=group["id"])["selected"]["policy"] == "admins"
    call("groupSync.stop", ticket=ticket)

    roster = start(members=True, confirmMembers=True)
    selection, = fixture.commands("watch-groups")
    assert selection["members"] and not selection["events"]
    assert roster["checkedGroups"] == 2 and roster["created"] == 1
    assert all((g["members"], g["pending"]) == (1, 1) for g in groups().values())
    before = groups()
    ticket = start(events=True, confirmEvents=True, **settings)
    progress(phase="waiting", eventStatus="live")
    call("groupSync.actionTargets", ticket=ticket, phone=MONITOR, generation=1, expect_error="批量操作")
    until(lambda: fixture.watch().get(FIRST))
    selection, = fixture.commands("watch-groups")
    assert not selection["members"] and selection["events"]
    assert groups() == before and not fixture.commands("group-send")
    original = fixture.watch()
    token = original[FIRST]
    for enabled in (False, True):
        group = call("groups.directory", groupId=before[SECOND]["id"])["selected"]
        call("groups.save", id=group["id"], name=group["name"], externalId=SECOND,
             generation=1, version=group["version"], watched=enabled)
        until(lambda: (SECOND in fixture.watch()) == enabled)
        assert fixture.watch()[FIRST] == token
    assert fixture.watch()[SECOND] != original[SECOND]
    fixture.emit("roster", jid=FIRST, token=token, at=int(time()), complete=True,
                 people=[dict(identity="12025550129@s.whatsapp.net", phone="+12025550129")])
    event = dict(jid=FIRST, identity="12025550127@s.whatsapp.net", phone="+12025550127",
                 source="joined", kind="进群", at=int(time())-1, token=token)
    fixture.emit("member-event", **dict(event, source="outside", token=fixture.watch()[SECOND]))
    fixture.emit("member-event", **dict(event, jid=SECOND, source="paused", token=original[SECOND]))
    for _ in range(2):
        fixture.emit("member-event", **event)
    progress(eventDuplicates=1, eventCreated=1)
    assert groups()[FIRST]["members"] == 2 and groups()[SECOND]["members"] == 1
    assert call("workspace.snapshot")["customerCount"] == 2

    fixture.emit("reconnecting")
    progress(phase="reconnecting")
    fixture.emit("online")
    progress(phase="waiting", eventStatus="live", rounds=2)
    until(lambda: fixture.watch().get(FIRST) not in (None, token))
    assert fixture.commands("groups-refresh")[-1]["connectionId"] != selection["connectionId"]
    fixture.emit("member-event", **dict(event, kind="退群", source="left", at=int(time()), token=fixture.watch()[FIRST]))
    progress(eventCount=2)
    assert groups()[FIRST]["members"] == 1
    fixture.emit("member-event", **dict(event, identity="12025550128@s.whatsapp.net", phone="+12025550128",
                                        source="late", at=int(time()), token=fixture.watch()[FIRST]))
    progress(eventCount=3)
    call("groupSync.stop", ticket=ticket)
    # A fresh roster lacks the new arrival. Absence doesn't establish a departure.
    ticket = start(members=True, confirmMembers=True, events=True, confirmEvents=True, **settings)
    progress(phase="waiting", checkedGroups=2, unchanged=1)
    assert groups()[FIRST]["members"] == 2

    # Refresh just FIRST. The subscription for the other same-named group stays intact.
    initial = fixture.watch()
    hold = fixture.run / "hold"
    hold.touch()
    target = call("groups.directory", groupId=before[FIRST]["id"])["selected"]
    check = dict(ticket=ticket, generation=1, groupId=target["id"], version=target["version"], externalId=FIRST)
    assert call("groupSync.refreshRoster", **check)["recheck"]["state"] == "running"
    until(lambda: fixture.watch().get(FIRST) not in (None, initial[FIRST]))
    current = fixture.watch()
    assert initial[SECOND] == current[SECOND] and len(fixture.commands("groups-refresh")) == 1
    for token, number in [(initial[FIRST], "12025550130"), (current[FIRST], "12025550131")]:
        fixture.emit("roster", jid=FIRST, token=token, at=int(time()), complete=False,
                     people=[dict(identity=number+"@s.whatsapp.net", phone="+"+number)])
    updated = progress(phase="waiting", eventStatus="live", rounds=1)["recheck"]
    assert updated["state"] == "done" and updated["created"] == 1 and updated["partial"], updated
    assert groups()[FIRST]["members"] == 3 and groups()[SECOND]["members"] == 1
    people = call("groups.list", generation=1, groupId=target["id"], tab="members")["rows"]
    phones = {r["phone"] for r in people}
    assert "+12025550131" in phones and "+12025550130" not in phones

    # Drop the connection in mid-request. Returning online must re-read the directory
    # and both rosters without inferring a departure from the shorter snapshot.
    call("groupSync.refreshRoster", **check)
    until(lambda: fixture.watch()[FIRST] != current[FIRST])
    fixture.emit("reconnecting")
    progress(phase="reconnecting")
    hold.unlink()
    fixture.emit("online")
    recovered = progress(phase="waiting", rounds=2, reconnectChecks=1, checkedGroups=2)
    assert recovered["lastRecheck"] and not recovered["reconnectingCheck"]
    assert len(fixture.commands("groups-refresh")) == 2
    assert groups()[FIRST]["members"] == 3 and groups()[SECOND]["members"] == 1
    assert not recovered["partialRosters"] and not recovered["failedRosters"]

    # Same title, two different outcomes. A successful single-group recheck
    # clears only its own issue. No member payload travels with the summary.
    hold.touch()
    previous = fixture.watch()
    call("groupSync.now", ticket=ticket)
    until(lambda: fixture.watch().get(FIRST) not in (None, previous[FIRST]))
    watch = fixture.watch()
    fixture.emit("member-error", jid=FIRST, token=watch[FIRST])
    fixture.emit("roster", jid=SECOND, token=watch[SECOND], at=int(time()), complete=False, people=[])
    summary = progress(phase="waiting", rounds=3, partialRosters=1, failedRosters=1)
    assert not summary["rosterIssues"]
    version = summary["issueRevision"]
    failed, partial = call("groupSync.poll", ticket=ticket)["rosterIssues"]
    assert failed == dict(groupId=before[FIRST]["id"], externalId=FIRST, name=TITLE, failed=True)
    assert partial == dict(groupId=before[SECOND]["id"], externalId=SECOND, name=TITLE, failed=False)
    assert not call("groupSync.poll", ticket=ticket, issueRevision=version)["rosterIssues"]
    hold.unlink()
    call("groupSync.refreshRoster", **check)
    progress(phase="waiting", rounds=3, failedRosters=0, partialRosters=1)
    assert call("groupSync.poll", ticket=ticket, issueRevision=version)["rosterIssues"] == [partial]
    assert groups()[FIRST]["members"] == 3 and groups()[SECOND]["members"] == 1
    assert call("registry.list") == registry
    call("maintenance.account", code="", role="monitor", operation="revoke", revision=1, confirm=True)
    wait_background(call, lambda state: not state["rows"])
    call("groupSync.info", **GRANT, expect_error="授权")


def monitor_ui(context, home, fixture):
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", role="monitor", scope="all", code="",
             binding="测试专用", transport="waha")

    fixture.profile(MONITOR, qr=True)
    page, process, errors = desktop.connect(context, home)
    page.set_default_timeout(30000)
    dialog = page.locator("dialog[open]").last
    method = dialog.get_by_label("接入方式")
    phone = dialog.get_by_label("专用号登录号码")

    def button(name):
        return dialog.get_by_role("button", name=name, exact=True)

    def open_sync():
        page.locator("nav [data-page=groups]").click()
        page.locator(".grp:visible").get_by_role("button", name="同步群组", exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        page.get_by_role("button", name="解锁并进入", exact=True).click()
        open_sync()
        expect(method).to_have_value("waha")
        method.select_option("device")
        expect(dialog.get_by_label("访问密钥")).to_have_count(0)
        phone.fill(MONITOR)
        expect(button("核对身份")).to_be_disabled()
        dialog.get_by_label("我同意核对").check()
        button("核对身份").click()
        expect(button("显示配对码")).to_be_disabled()
        dialog.get_by_label("我确认要为此专用监控号配对").check()
        button("显示配对码").click()
        expect(dialog.get_by_alt_text("专用号配对码")).to_be_visible()
        fixture.emit("online")
        expect(dialog).to_contain_text(MONITOR)
        dialog.get_by_label("同步范围").select_option("members")
        expect(dialog.get_by_label("查询并补齐成员姓名和头像")).to_be_checked()
        dialog.get_by_label("默认建档渠道").fill("活动入口")
        dialog.get_by_label("我已核实").check()
        expect(button("开始同步")).to_be_disabled()
        assert not fixture.commands("groups-refresh")
        dialog.get_by_label("我允许读取").check()
        button("开始同步").click()
        expect(dialog).to_contain_text("本轮同步完成")
        assert fixture.commands("group-profile")
        with workspace(home) as read:
            row, = read("customers.list")["rows"]
            assert (row["name"], row["channel"]) == ("设备显示名", "活动入口")
            assert read("customers.detail", id=row["id"])["photo"] == "data:image/png;base64," + solid_png()
        button("查看接收批次").click()
        expect(page.get_by_text("设备直连 · 群目录", exact=True).first).to_be_visible()
        page.locator("nav [data-page=groups]").click()
        panel = page.locator(".grp:visible")
        expect(panel.locator(".grp-member")).to_contain_text("设备显示名")
        expect(panel.locator(".grp-channel")).to_have_text("活动入口")
        expect(panel.locator(".grp-member img.avatar")).to_be_visible()
        panel.get_by_role("button", name="同步群组", exact=True).click()
        expect(method).to_have_value("device")
        expect(phone).to_have_value(MONITOR)
        expect(phone).to_be_disabled()
        button("清除本机配对").click()
        button("确认清除").click()
        expect(phone).to_have_value(MONITOR)
        expect(button("清除本机配对")).to_have_count(0)
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=20)


def ui(runtime):
    expect.set_options(timeout=30000)
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        context = browser.new_context(offline=True, viewport={"width": 1440, "height": 900})
        for check in (monitor_ui, seat_ui):
            with TemporaryDirectory() as home:
                check(context, home, Fixture(runtime))
        browser.close()


def main():
    with temporary_device(FAKE) as runtime:
        for check in (check_seats, check_monitor, check_media):
            with TemporaryDirectory() as home, workspace(home, create=True) as call:
                check(call, runtime)
        ui(runtime)
    print("PASS synthetic direct group seats, receipts, monitor rosters and events, reconnect and desktop UI")


if __name__ == "__main__":
    main()
