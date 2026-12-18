"""Visible direct-device portraits use synthetic socket data and a disposable SQLCipher workspace."""
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace, group_chat
from chat_cards import flat_png
from desktop import connect
from device import CONTACT, SELF, grant, poll, solid_png
from device_direct import temporary_device, until
from direct_contact import HELPER, setup


FAKE = r"""
import {deviceContacts} from '__HELPER__'
import {createInterface} from 'node:readline'
import {createHash,randomUUID} from 'node:crypto'
import {EventEmitter} from 'node:events'
import {readFileSync,appendFileSync} from 'node:fs'
const file=name=>new URL(name,import.meta.url)
const mode=()=>readFileSync(file('mode'),'utf8')
const record=entry=>appendFileSync(file('requests'),entry+'\n')
const sourceIdentity=createHash('sha256').update('WSNexus/inbox/1/12025550121').digest('hex')
const connectionId=randomUUID()
const emit=(state,data={})=>process.stdout.write('WSN1 '+JSON.stringify({state,connectionId,sourceIdentity,...data})+'\n')
let all=false,media=false
const socket={ev:new EventEmitter(),profilePictureUrl:async (peer,size)=>{
    record(size+' '+peer.split('@')[0])
    if(mode()==='hidden' && peer.startsWith('12025550169@'))return ''
    return 'https://pps.whatsapp.net/'+size
}}
globalThis.fetch=async (url,{signal})=>{
    if(mode()==='hold' && url.pathname==='/preview')await new Promise(resolve=>{
        signal.addEventListener('abort',()=>{record('cancelled');resolve()})
    })
    return new Response(Buffer.from('__PNG__','base64'))
}
const contacts=deviceContacts(socket,{connectionId,emit,active:()=>true,media:()=>media,
    includes:()=>all,allowed:()=>true,permits:()=>true,manualBatch:()=>false})
for await (const line of createInterface({input:process.stdin})) {
    const q=JSON.parse(line)
    if(q.key)emit('online')
    if(q.action==='media-setting')media=q.enabled
    if(q.action==='sync-settings')all=q.discover
    if(q.action==='desktop-contact' && !q.cancel && mode()==='archive-check'){
        emit('archive-wait')
        emit('archive-ready')
    }else if(q.action==='desktop-contact')void contacts.lookup(q)
}
""".replace("__HELPER__", HELPER)


def check_requests(call, runtime):
    card = setup(call)
    (runtime / "mode").write_text("hold")
    scope = dict(scope="all", media=True)
    ticket = call("device.probe", **grant(call), **scope, me=SELF, consent=True)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", ticket=ticket, **scope, confirm=True, background=True)
    row = call("device.list")["rows"][0]
    proof = dict(card, connection=ticket, approval=row["approval"], thumbnail=True, photo=True, confirm=True)
    for changed in (dict(connection="old"), dict(approval=-1), dict(photo=False)):
        call("device.contact", **(proof | changed), expect_error="授权")
    assert not (runtime / "requests").exists()
    thumb = call("device.contact", **proof)
    until((runtime / "requests").exists)
    # A manual lookup must still complete while the visible thumbnail fetch waits.
    full = call("device.contact", **dict(proof, thumbnail=False))
    assert until(lambda: call("device.contactPoll", **full).get("photo")) == "data:image/png;base64," + solid_png()
    call("device.contactCancel", **thumb)
    until(lambda: "cancelled" in (runtime / "requests").read_text())
    call("device.stop", ticket=ticket)


def check_ui(context, home, runtime):
    with workspace(home, create=True) as call:
        card = setup(call)
        for i in range(30):
            group_chat(call, account="A", name=f"客户{i}", phone=f"+120255501{40+i}")
        local = group_chat(call, account="A", name="档案头像", phone="+12025550170")
        call("customers.save", id=local["id"], version=1, photo=flat_png())
        registry = call("registry.list")
    (runtime / "mode").write_text("normal")
    log = runtime / "requests"
    log.write_text("")
    page, process, errors = connect(context, home)
    page.set_default_timeout(30000)
    expect.set_options(timeout=30000)
    dialog = page.locator("dialog[open]").last
    chat = page.locator("[data-screen=chat]")
    toggle = chat.get_by_label("加载设备头像")

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=accounts]").click()
        click("设备登录", page.locator("[data-screen=accounts]"))
        dialog.get_by_label("本人登录号码").fill(SELF)
        dialog.get_by_label("接收范围").select_option("all")
        dialog.get_by_label("本次允许媒体附件").check()
        dialog.get_by_label("我允许检查").check()
        click("核对身份")
        capture = dialog.get_by_label("自动采集会话头像")
        expect(capture).to_be_checked()
        capture.uncheck()
        dialog.get_by_label("我确认这是助理").check()
        click("开始接收")
        expect(dialog).to_have_count(0)
        page.locator("nav [data-page=chat]").click()
        click("筛选会话", chat)
        select = chat.get_by_label("助理账号", exact=True)
        select.select_option("A")
        expect(toggle).to_be_visible()
        expect(toggle).not_to_be_checked()
        expect(chat.locator(".person .chat-thumbnail img")).to_have_count(1)
        assert not log.read_text()
        toggle.check()
        preview = chat.get_by_role("button", name="查看设备头像 · 客户29", exact=True)
        expect(preview).to_be_visible()
        expect(chat.locator(".person button")).to_have_count(0)
        assert preview.locator("img").evaluate("img=>img.naturalWidth") == 80
        assert CONTACT[1:] not in log.read_text() and "12025550170" not in log.read_text()
        preview.click()
        expect(dialog.locator(".crm-photo img")).to_have_attribute("src", "data:image/png;base64,"+solid_png())
        assert "image 12025550169" in log.read_text()
        click("关闭")
        chat.locator(".people").evaluate("el=>el.scrollTop=el.scrollHeight")
        expect(chat.get_by_role("button", name="查看设备头像 · 档案姓名甲")).to_be_visible()
        chat.locator(".people").evaluate("el=>el.scrollTop=0")
        expect(preview).to_be_visible()
        assert log.read_text().count("preview 12025550169") == 1
        select.select_option("")
        expect(toggle).to_have_count(0)
        expect(preview).to_have_count(0)
        select.select_option("A")
        expect(toggle).not_to_be_checked()
        toggle.check()
        expect(preview).to_be_visible()
        assert log.read_text().count("preview 12025550169") == 2
        toggle.uncheck()
        expect(preview).to_have_count(0)
        (runtime / "mode").write_text("hidden")
        toggle.check()
        expect(chat.get_by_role("button", name="查看设备头像 · 客户28", exact=True)).to_be_visible()
        assert log.read_text().count("preview 12025550169") == 3
        expect(chat.locator(".person").filter(has_text="客户29").locator(".initials")).to_be_visible()
        expect(preview).to_have_count(0)
        toggle.uncheck()
        (runtime / "mode").write_text("archive-check")
        toggle.check()
        expect(toggle).not_to_be_checked()
        expect(preview).to_have_count(0)
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)
    with workspace(home) as call:
        assert call("registry.list") == registry
        assert not call("workspace.portrait", **card)["photo"]


if __name__ == "__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as first:
        with workspace(first, create=True) as call:
            check_requests(call, runtime)
        with TemporaryDirectory() as second, sync_playwright() as playwright:
            browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
            check_ui(browser.new_context(offline=True), second, runtime)
            browser.close()
    print("Visible device portraits, preview cache, independent lookups, consent and account changes passed.")
