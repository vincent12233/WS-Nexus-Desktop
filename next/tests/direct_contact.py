"""Real contact helper, isolated desktop and fake phone. No network or real pairing."""
from pathlib import Path
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_chat
from desktop import connect
from device import CONTACT, OTHER, SELF, grant, rejected, solid_png
from device_direct import temporary_device, until
from device_media import read_card

HELPER = (Path(__file__).resolve().parents[2] / "tools/WsLogin/contact.mjs").as_uri()
FAKE = r"""
import {deviceContacts} from '__HELPER__'
import {createInterface} from 'node:readline'
import {createHash,randomUUID} from 'node:crypto'
import {EventEmitter} from 'node:events'
import {readFileSync,writeFileSync} from 'node:fs'
const phone='+12025550123', jid=phone.slice(1)+'@s.whatsapp.net', connectionId=randomUUID()
const sourceIdentity=createHash('sha256').update('WSNexus/inbox/1/12025550121').digest('hex')
const flag=name=>new URL('./'+name,import.meta.url)
const mode=()=>readFileSync(flag('mode'),'utf8')
const emit=(state,data={})=>process.stdout.write('WSN1 '+JSON.stringify({state,sourceIdentity,connectionId,...data})+'\n')
const ev=new EventEmitter()
const allowed=()=>mode()!=='archived'
let media=false, target=''
globalThis.fetch=async (url,{redirect,signal})=>{
    if(url.href!=='https://pps.whatsapp.net/test' || redirect!=='error')process.exit(1)
    if(mode()==='hold')await new Promise(resolve=>signal.addEventListener('abort',()=>{
        writeFileSync(flag('aborted'),'ok')
        resolve()
    }))
    return new Response(Buffer.from(mode()==='invalid'?'bm90IGFuIGltYWdl':'__PNG__','base64'))
}
const contacts=deviceContacts({ev,profilePictureUrl:async peer=>{
    if(!media || peer!==jid)process.exit(1)
    writeFileSync(flag('photo'),'ok')
    return mode()==='external'?'https://invalid.invalid/blocked':'https://pps.whatsapp.net/test'
}},{
    connectionId,active:()=>true,media:()=>media,includes:p=>p===target,allowed,permits:allowed,
    manualBatch:batch=>batch.manual,
    emit:(state,data)=>{
        if(mode()==='reconnect'){emit('reconnecting');emit('online',{connectionId:randomUUID()})}
        if(mode()==='wrong')data.phone='+12025550124'
        if(mode()==='spoof')data.data='__PNG__'
        emit(state,data)
    }
})
for await(const line of createInterface({input:process.stdin})){
    const q=JSON.parse(line)
    if(q.key){
        if(!q.desktopPrivate || q.desktopGroups)process.exit(1)
        emit('online')
    }else if(q.action==='media-setting')media=q.enabled
    else if(q.action==='add'){
        target=q.phone
        ev.emit('contacts.upsert',[{id:'4321@lid',phoneNumber:jid,name:'合成通讯录名称'}])
        ev.emit('contacts.update',[{id:jid,phoneNumber:'12025550124@s.whatsapp.net',name:'错误号码'}])
        ev.emit('messaging-history.set',{manual:true,contacts:[{id:jid,name:'历史请求'}]})
        contacts.observe(phone,{key:{fromMe:false,remoteJid:jid},pushName:'合成昵称'})
        contacts.observe(phone,{key:{fromMe:true,remoteJid:jid},pushName:'我'})
    }else if(q.action==='desktop-contact')void contacts.lookup(q)
}
""".replace("__HELPER__", HELPER)


def setup(call):
    call("maintenance.account", operation="bind", code="A", role="assistant",
         binding="合成设备", scope="all", transport="device")
    call("assistant.authorize", account="A", archive=True, media=True)
    customer = group_chat(call, account="A", name="档案姓名甲", phone=CONTACT)
    call("registry.save", row=dict(phone=CONTACT, device="仅登记", slot="004"))
    return dict(account="A", peer=CONTACT, customerId=customer["id"], threadId=customer["threadId"], version=1)


def check(call, runtime):
    card = setup(call)
    other = group_chat(call, account="A", name="客户乙", phone=OTHER)
    registry = call("registry.list")
    mode = runtime / "mode"

    def start(media):
        fields = dict(scope="single", peer=CONTACT, media=media)
        ticket = call("device.probe", **grant(call), **fields, me=SELF, consent=True)["ticket"]
        until(lambda: call("device.poll", ticket=ticket)["phase"] == "ready")
        call("device.start", ticket=ticket, **fields, confirm=True, background=True)
        return ticket

    mode.write_text("normal")
    ticket = start(False)
    rejected(lambda: read_card(call, **card, photo=True), "媒体")
    call("device.stop", ticket=ticket)
    ticket = start(True)
    call("device.contact", **card, expect_error="确认")
    call("device.contact", **dict(card, peer=OTHER), confirm=True, expect_error="完整号码")
    call("device.contact", **dict(card, peer=OTHER, customerId=other["id"], threadId=other["threadId"]),
         confirm=True, expect_error="范围")
    info = read_card(call, **card)
    assert (info["name"], info["pushname"], info["transport"]) == ("合成通讯录名称", "合成昵称", "device")
    assert not info["photo"] and not (runtime / "photo").exists()
    mode.write_text("hold")
    request = call("device.contact", **card, photo=True, confirm=True)
    until((runtime / "photo").exists)
    call("device.contactCancel", **request)
    until((runtime / "aborted").exists)
    call("device.contactPoll", **request, expect_error="结束")
    mode.write_text("normal")
    # A completed response must not survive a customer profile edit before polling.
    request = call("device.contact", **card, confirm=True)
    call("workspace.save", account="A", id=card["customerId"], version=1, name="已改名", phone=CONTACT)
    call("device.contactPoll", **request, expect_error="完整号码")
    card["version"] = 2
    assert read_card(call, **card, photo=True)["photo"] == "data:image/png;base64," + solid_png()
    mode.write_text("external")
    assert not read_card(call, **card, photo=True)["photo"]
    for flag, reason in [("invalid", "头像"), ("archived", "归档"), ("wrong", "核实"),
                         ("spoof", "未授权"), ("reconnect", "授权|核实|在线")]:
        mode.write_text(flag)
        rejected(lambda: read_card(call, **card, photo=flag != "spoof"), reason)
    call("device.stop", ticket=ticket)
    assert call("registry.list") == registry
    assert call("workspace.portrait", **card)["photo"] in ("", None)


def check_ui(context, home, runtime):
    with workspace(home, create=True) as call:
        setup(call)
    (runtime / "mode").write_text("normal")
    page, process, errors = connect(context, home)
    page.set_default_timeout(30000)
    expect.set_options(timeout=30000)
    dialog = page.locator("dialog[open]").last
    panel = dialog.get_by_role("region", name="核对设备联系人")

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        click("设备登录", page.locator("[data-screen=accounts]"))
        dialog.get_by_label("本人登录号码").fill(SELF)
        dialog.get_by_label("测试联系人号码").fill(CONTACT)
        dialog.get_by_label("本次允许媒体附件").check()
        dialog.get_by_label("我允许检查").check()
        click("核对身份")
        dialog.get_by_label("自动采集会话头像").uncheck()
        dialog.get_by_label("我确认这是助理").check()
        click("开始接收")
        expect(dialog).to_have_count(0)
        page.locator("nav [data-page=chat]").click()
        chat = page.locator("[data-screen=chat]")
        chat.locator(".person").filter(has_text="档案姓名甲").first.click()
        click("会话工具", chat)
        click("接收与翻译状态")
        click("查询这个联系人", panel)
        expect(panel.get_by_label("设备显示名称")).to_have_value("合成通讯录名称")
        expect(panel).to_contain_text("合成昵称")
        panel.get_by_label("同时核对头像").check()
        click("查询这个联系人", panel)
        expect(panel.get_by_alt_text("设备头像")).to_be_visible()
        dialog.evaluate("node=>node.style.width='360px'")
        click("放大头像", panel)
        expect(panel.get_by_alt_text("设备头像")).to_have_attribute("width", "320")
        assert panel.evaluate("node=>node.scrollWidth<=node.clientWidth")
        click("清除查询结果", panel)
        expect(panel.get_by_alt_text("设备头像")).to_have_count(0)
        expect(panel.get_by_label("同时核对头像")).not_to_be_checked()
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home:
        with workspace(home, create=True) as call:
            check(call, runtime)
        with TemporaryDirectory() as second, sync_playwright() as playwright:
            browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
            check_ui(browser.new_context(offline=True), second, runtime)
            browser.close()
    print("Direct contact identity, scope, media, cancel, reconnect, independent registry and UI passed.")
