"""Real device contact cache with synthetic socket events in an isolated desktop."""
from pathlib import Path
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_customer, group_chat
from desktop import connect
from device import CONTACT, OTHER, SELF, account, grant, poll, rejected
from device_direct import temporary_device, until
from direct_groups import Fixture, bind


HELPER = (Path(__file__).resolve().parents[2] / "tools/WsLogin/contact.mjs").as_uri()
FAKE = r"""
import {deviceContacts} from '__HELPER__'
import {createInterface} from 'node:readline'
import {createHash,randomUUID} from 'node:crypto'
import {EventEmitter} from 'node:events'
import {readFileSync,appendFileSync} from 'node:fs'
import assert from 'node:assert/strict'
const file=name=>new URL(name,import.meta.url)
const {phone,run}=JSON.parse(readFileSync(file('profile')))
const sourceIdentity=createHash('sha256').update('WSNexus/inbox/1/'+phone.slice(1)).digest('hex')
const connectionId=randomUUID(), ev=new EventEmitter()
const mode=()=>readFileSync(file('mode'),'utf8')
const emit=(state,data={})=>process.stdout.write('WSN1 '+JSON.stringify({state,connectionId,sourceIdentity,...data})+'\n')
const jid=n=>n+'@s.whatsapp.net'
let all=false,late
const allowed=peer=>peer!==jid('12025550125')
const contacts=deviceContacts({ev},{
    connectionId,active:()=>true,media:()=>false,all:()=>all,includes:()=>all,
    allowed,permits:allowed,manualBatch:batch=>batch.manual,own:user=>user.phone===phone,
    emit(state,page){
        if(mode()==='hold'){late={...page,rows:[],more:false};return}
        if(late){emit(state,late);late=undefined}
        if(mode()==='reconnect'){emit('reconnecting');emit('online',{connectionId:randomUUID()})}
        if(mode()==='denied' && page.offset)page.result='unavailable'
        emit(state,page)
    }
})
for await(const line of createInterface({input:process.stdin})){
    const q=JSON.parse(line)
    if(q.key){
        assert(q.desktopPrivate && !q.desktopGroups && !q.privateAccounts.length)
        emit('online')
    }else if(q.action==='sync-settings'){
        assert(q.directory && q.discover)
        all=true
        ev.emit('contacts.upsert',[
            {id:jid('12025550123'),name:'设备名'+phone.slice(-2),notify:'昵称甲'},
            {id:jid('12025550124'),name:'全局排除'},
            {id:jid('12025550125'),name:'已归档'},
            {id:jid(phone.slice(1)),name:'本人'},
            {id:'456@lid',name:'未知号码'},
            {id:'123456789@g.us',name:'不是私聊'},
            ...Array.from({length:504},(_,i)=>({id:jid(12025551000+i),name:'设备联系人'+i}))
        ])
        ev.emit('contacts.update',[{id:jid('12025550123'),phoneNumber:jid('12025550124'),name:'错号'}])
        ev.emit('messaging-history.set',{manual:true,contacts:[{id:jid('12025550123'),name:'其他历史'}]})
    }else if(q.action==='desktop-book'){
        assert(all && q.connectionId===connectionId)
        appendFileSync(file(run+'/commands'),JSON.stringify(q)+'\n')
        await contacts.book(q)
    }else assert(['media-setting','add'].includes(q.action))
}
""".replace("__HELPER__", HELPER)


def seed(call):
    bind(call, "A", "assistant")
    call("assistant.authorize", account="A", archive=True)
    group_chat(call, "客户档案甲", CONTACT)
    call("maintenance.exclude", phone=OTHER[1:], reason="排除设备记录")
    call("registry.save", row=dict(phone="+12025551000", device="独立登记", slot="1"))
    return call("registry.list")


def connect_device(call, runtime, code="A", me=SELF, peer=""):
    device = Fixture(runtime).profile(me)
    scope = dict(scope="single" if peer else "all", peer=peer)
    ticket = call("device.probe", **grant(call, code), **scope, me=me, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, **scope, confirm=True, background=True)
    row = next(item for item in call("device.list")["rows"] if item["ticket"] == ticket)
    return device, dict(ticket=ticket, account=code, approval=row["approval"], confirm=True)


def start(call, target):
    request = call("device.book", **target)
    return dict(account=target["account"], ticket=target["ticket"], operation=request["operation"])


def finish(call, request):
    rows = []

    def step():
        result = call("device.bookPoll", **request)
        if result["phase"] == "waiting":
            assert "rows" not in result
            return None
        assert len(result["rows"]) <= 500
        rows.extend(result["rows"])
        if result["phase"] == "reading":
            return None
        assert result["phase"] == "done" and result["transport"] == "device"
        return dict(result, rows=rows)
    return until(step)


def check(call, runtime):
    registry = seed(call)
    mode = runtime / "mode"
    mode.write_text("normal")
    device, single = connect_device(call, runtime, peer=CONTACT)
    rejected(lambda: start(call, single), "全部|范围")
    assert not device.commands("desktop-book")
    call("device.stop", ticket=single["ticket"])
    device, target = connect_device(call, runtime)
    for change in [dict(confirm=False), dict(account="B"), dict(approval=target["approval"]+1)]:
        rejected(lambda: start(call, target | change), "确认|助理|授权|核对")
    assert not device.commands("desktop-book")

    mode.write_text("hold")
    pending = start(call, target)
    until(lambda: device.commands("desktop-book"))
    assert call("device.bookPoll", **pending)["phase"] == "waiting"
    rejected(lambda: call("device.bookPoll", **dict(pending, account="B")), "核对|助理|结束|授权")
    call("device.bookCancel", **pending)
    until(lambda: device.commands("desktop-book")[-1].get("cancel"))
    rejected(lambda: finish(call, pending), "结束|核对|失效")
    mode.write_text("denied")
    rejected(lambda: finish(call, start(call, target)), "读取|通讯录|核对|授权")
    mode.write_text("normal")
    result = finish(call, start(call, target))
    assert [cmd["offset"] for cmd in device.commands("desktop-book")[-3:]] == [0, 200, 400]
    rows = result["rows"]
    assert len(rows) == 505 and not result["truncated"]
    assert {row["phone"] for row in rows} == {CONTACT, *(f"+{12025551000+i}" for i in range(504))}
    first = next(row for row in rows if row["phone"] == CONTACT)
    assert (first["name"], first["pushname"], first["uid"]) == ("设备名21", "昵称甲", "12025550123@s.whatsapp.net")

    bind(call, "B", "assistant")
    call("assistant.authorize", account="B", archive=True)
    _, second = connect_device(call, runtime, "B", "+12025550122")
    other = finish(call, start(call, second))
    assert next(row for row in other["rows"] if row["phone"] == CONTACT)["name"] == "设备名22"
    assert call("workspace.cards", account="B", phones=[CONTACT])[0]["threadId"] == 0
    call("device.stop", ticket=second["ticket"])
    mode.write_text("reconnect")
    rejected(lambda: finish(call, start(call, target)), "连接|核对|授权|结束")
    assert call("registry.list") == registry
    assert call("workspace.snapshot")["customerCount"] == 1
    assert call("workspace.cards", account="A", phones=[CONTACT])[0]["name"] == "客户档案甲"
    assert not call("assistant.pending", account="A", all=True)["rows"]


def check_ui(context, home, runtime):
    with workspace(home, create=True) as call:
        registry = seed(call)
        account(call, "B")
        group_chat(call, "仅助理乙有会话", "+12025551001", account="B")
    device = Fixture(runtime).profile(SELF)
    (runtime / "mode").write_text("normal")
    page, process, errors = connect(context, home)
    page.set_default_timeout(25000)
    expect.set_options(timeout=25000)
    chat = page.locator("[data-screen=chat]")
    dialog = page.locator("dialog[open]").last
    rows = dialog.locator(".chat-book-list article")

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    def sync(search=""):
        if search:
            click("助理通讯录", chat)
            click("核对名片")
        click("同步通讯录")
        click("确认读取")
        expect(rows).to_have_count(40)
        if search:
            query.fill(search)
            expect(rows).to_have_count(1)

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        click("设备登录", page.locator("[data-screen=accounts]"))
        dialog.get_by_label("本人登录号码").fill(SELF)
        dialog.get_by_label("接收范围").select_option("all")
        dialog.get_by_label("我允许检查").check()
        click("核对身份")
        dialog.get_by_label("我确认这是助理").check()
        click("开始接收")
        expect(dialog).to_have_count(0)
        page.locator("nav [data-page=chat]").click()
        click("助理通讯录", chat)
        click("核对名片")
        click("同步通讯录")
        expect(dialog.get_by_role("button", name="确认读取")).to_be_visible()
        assert not device.commands("desktop-book")
        click("确认读取")
        expect(rows).to_have_count(40)
        expect(dialog.get_by_role("button", name="下一页")).to_be_in_viewport(ratio=0.95)
        click("下一页")
        expect(rows).to_have_count(40)
        status = dialog.get_by_label("名片核对结果")
        status.select_option("missing")
        query = dialog.get_by_label("搜索名片")
        query.fill("12025551000")
        expect(rows).to_have_count(1)
        expect(rows.first).to_contain_text("未匹配客户")
        click("清除结果")
        expect(rows).to_have_count(0)
        sync()
        dialog.get_by_label("名片所属助理").select_option("B")
        expect(rows).to_have_count(0)
        dialog.get_by_label("名片所属助理").select_option("A")
        sync()
        status.select_option("linked")
        expect(rows).to_have_count(2)
        query.fill(CONTACT)
        expect(rows).to_have_count(1)
        expect(rows.first).to_contain_text("客户档案甲")
        expect(rows.first).to_contain_text("设备名21")
        page.set_viewport_size({"width": 390, "height": 844})
        assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth+1")
        click("打开会话", rows.first)
        expect(chat.locator(".sender")).to_have_text("助理 A")
        page.set_viewport_size({"width": 1280, "height": 800})

        # The customer already exists, but only the other assistant has a thread.
        sync("+12025551001")
        expect(rows.first).to_contain_text("仅助理乙有会话")
        click("新建会话", rows.first)
        expect(chat.locator(".sender")).to_have_text("助理 A")
        expect(chat.get_by_role("heading", name="仅助理乙有会话").first).to_be_visible()

        # An unmatched phone in a device book or independent register must never offer filing.
        phone = "+12025551000"
        sync(phone)
        expect(rows.first).to_contain_text("未匹配客户")
        expect(rows.first.get_by_role("button")).to_have_count(0)
        with workspace(home) as other:
            assert other("registry.list") == registry
            assert other("workspace.snapshot")["customerCount"] == 2
            assert not other("workspace.cards", account="A", phones=[phone])
            assert other("workspace.cards", account="A", phones=["+12025551001"])[0]["threadId"] > 0
            group_customer(other, "人工核对姓名", phone)
        click("重新核对")
        expect(rows.first).to_contain_text("人工核对姓名")
        click("新建会话", rows.first)
        expect(dialog).to_have_count(0)
        expect(chat.get_by_role("heading", name="人工核对姓名").first).to_be_visible()
        expect(chat.locator(".sender")).to_have_text("助理 A")
        with workspace(home) as other:
            assert other("registry.list") == registry
            assert other("workspace.snapshot")["customerCount"] == 3
            saved, = other("workspace.cards", account="A", phones=[phone])
            assert saved["name"] == "人工核对姓名" and saved["threadId"] > 0
            assert other("workspace.cards", account="B", phones=[phone])[0]["threadId"] == 0
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home:
        with workspace(home, create=True) as call:
            check(call, runtime)
        with TemporaryDirectory() as second, sync_playwright() as playwright:
            browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
            check_ui(browser.new_context(offline=True), second, runtime)
            browser.close()
    print("Direct book consent, paging, cancellation, account isolation, CRM matching and UI passed.")
