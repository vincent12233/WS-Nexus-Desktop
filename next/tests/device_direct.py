"""Exercise the linked-device pipe with a synthetic local process in a disposable Bridge copy."""
from contextlib import contextmanager
from pathlib import Path
from shutil import copyfile, copytree, ignore_patterns, which
from subprocess import run
from tempfile import TemporaryDirectory
from time import monotonic, sleep
from unittest.mock import patch

import capture
import desktop
from device import CONTACT, OTHER, SELF, grant, rejected, solid_png
from send_live import wait_for_result


# Only the fake touches 'mode'. It has no networking, messaging or login dependencies.
FAKE = r"""
import {createInterface} from 'node:readline'
import {createHash,randomUUID} from 'node:crypto'
import {readFileSync,writeFileSync,existsSync} from 'node:fs'
const mode = new URL('./mode',import.meta.url)
const phone='+12025550123', at=1730000000, connectionId=randomUUID()
const sourceIdentity=createHash('sha256').update('WSNexus/inbox/1/12025550121').digest('hex')
function emit(state, fields={}) {
    process.stdout.write('WSN1 '+JSON.stringify({state,sourceIdentity,...fields})+'\n')
}
function online() {
    writeFileSync('device.sealed','synthetic marker only')
    emit('online',{connectionId})
    emit('private-text',{phone,key:'EARLY',body:'before approval',at,outgoing:false})
}
let added=false, settings=false
for await (const line of createInterface({input:process.stdin})) {
    const q=JSON.parse(line)
    if(q.key){
        if(Buffer.from(q.key,'base64').length!==32 || q.privateAccounts.length || q.discover || q.mediaEnabled)process.exit(1)
        emit('connecting')
        if(existsSync('device.sealed'))online()
        else {
            emit('qr',{image:'__PNG__'})
            const timer=setInterval(()=>{
                if(readFileSync(mode,'utf8')==='pair'){clearInterval(timer);online()}
            },25)
        }
    }else if(q.action==='media-setting')settings=q.enabled
    else if(q.action==='sync-settings'){
        if(q.historyMedia!==settings || !q.directory || !q.automatic || !q.discover)process.exit(1)
        if(settings){
            emit('private-media-offer',{phone,key:'FILE',token:'replay',history:true})
            emit('private-media-offer',{phone:'+12025550124',key:'FILE',token:'unlinked',history:true})
            emit('private-media-offer',{phone,key:'HISTORY',token:'previous',history:true})
            emit('private-media-error',{phone,reason:'busy'})
            continue
        }
        emit('private-text',{phone:'+12025550124',key:'NEW',at,body:'new contact',outgoing:false,notify:true})
        emit('private-media-offer',{phone,token:'denied',key:'REVOKED'})
    }else if(q.action==='add' && q.phone===phone && !added){
        added=true
        if(!settings)process.exit(1)
        const row={phone,key:'INBOX',body:'hello',at,outgoing:false}
        emit('private-batch',{texts:[row,{...row,phone:'+12025550124'}]})
        emit('private-media-offer',{phone,token:'test',key:'FILE'})
        emit('private-media-offer',{phone:'+12025550124',token:'denied',key:'BAD'})
    }else if(q.action==='media-fetch' && q.allow){
        if(q.token==='unlinked'){
            const phone='+12025550124'
            const file={phone,key:'FILE',history:true,at:at-2,outgoing:false,caption:'pending photo',
                  mime:'text/plain',name:'incoming.txt',data:'aGk='}
            emit('private-media',{...file,key:'CORRUPT',data:'!invalid'})
            emit('private-media',file)
            emit('private-media',{...file,caption:'',data:'bm8='})
            emit('desktop-change',{connectionId,phone,id:'FILE',at,change:'edit',body:'incorrect',outgoing:false})
            emit('private-media',{...file,key:'REVOKED'})
            emit('desktop-change',{connectionId,phone,id:'REVOKED',at,change:'revoke',outgoing:false})
            emit('private-media',{...file,key:'REVOKED'})
            continue
        }
        if(q.token==='previous'){
            emit('private-media',{phone,key:'HISTORY',history:true,at:at-1,outgoing:false,caption:'old clip',notify:true,
                  mime:'video/mp4',name:'old.mp4',data:'AAAAGGZ0eXBpc29t'})
            continue
        }
        if(q.token!=='test')process.exit(1)
        emit('private-media',{phone,key:'FILE',at:at+1,outgoing:false,caption:'',
              mime:'text/plain',name:'../fixture.txt',data:'aGk='})
    }else if(q.action==='send'){
        if(q.connectionId!==connectionId || q.phone!==phone || !added)process.exit(1)
        if(q.text==='hello back' && (q.quote?.id!=='INBOX' || q.quote.outgoing!==false || q.quote.text!=='hello'))process.exit(1)
        if(q.text==='refuse')emit('private-command-error',{id:q.id,dispatched:false})
        else if(q.text==='interrupt')emit('private-command-error',{id:q.id,dispatched:true})
        else {
            emit('private-text',{phone,key:q.id,body:q.text,at:at+2,outgoing:true})
            emit('private-sent',{id:q.id})
        }
    }else if(q.action==='media-send'){
        const video=q.name==='clip.mp4'
        if(q.connectionId!==connectionId || q.phone!==phone || (video
            ? q.kind!=='video' || q.mime!=='video/mp4' || q.text!=='test clip'
            : q.kind!=='document' || q.data!=='aGk=' || q.text!==''))process.exit(1)
        emit('private-uploaded',{id:q.id,at:at+3})
    }
}
"""


def until(check):
    deadline = monotonic() + 15
    while monotonic() < deadline:
        result = check()
        if result:
            return result
        sleep(.05)
    raise AssertionError('Timed out waiting for local linked-device simulation')


def check(call, mode):
    call('maintenance.account', operation='bind', code='A', role='assistant',
         binding='合成设备', scope='all', transport='device')
    call('assistant.authorize', account='A', archive=True, media=True)
    customer = capture.group_chat(call, name='合成客户', phone=CONTACT, account='A')
    target = dict(account='A', customerId=customer['id'], threadId=customer['threadId'])
    access = grant(call)
    scope = dict(scope='single', peer=CONTACT, media=True)
    assert call('device.info', **access)['installed']
    script = mode.with_name('login.mjs')
    original = script.read_bytes()
    script.write_bytes(original + b' ')
    call('device.probe', **access, **scope, me=SELF, consent=True, expect_error='校验失败')
    script.write_bytes(original)

    def start(me):
        return call('device.probe', **access, **scope, me=me, consent=True)['ticket']

    def phase(ticket, marker):
        return until(lambda: call('device.poll', ticket=ticket)['phase'] == marker)

    mode.write_text('pair')
    rejected(lambda: phase(start(OTHER), 'ready'), '身份')
    # A login with a mismatching number never becomes a remembered, verified identity.
    rejected(lambda: start(SELF), '旧配对')
    call('device.forget', **access, confirm=True)
    mode.write_text('wait')
    ticket = start(SELF)
    until(lambda: call('device.poll', ticket=ticket)['status'] == 'SCAN_QR_CODE')
    call('device.code', ticket=ticket, confirm=True)
    result = call('device.poll', ticket=ticket)
    assert result['image'] == 'data:image/png;base64,' + solid_png()
    assert not call('device.poll', ticket=ticket).get('image')
    mode.write_text('pair')
    phase(ticket, 'ready')
    assert not call('assistant.pending', account='A', all=True)['rows']
    assert not call('send.available', account='A', peer=CONTACT)['available']
    call('device.start', ticket=ticket, **scope, confirm=True, background=True, send=True)
    assert not call('send.available', account='A', peer=OTHER)['available']
    until(lambda: call('assistant.history', threadId=target['threadId'], kind='file')['rows'])
    # Live attachments may commit one poll ahead of the separate history page.
    until(lambda: len(call('assistant.pending', account='A', all=True)['rows']) >= 2)
    rows = call('assistant.pending', account='A', all=True)['rows']
    assert [(r['phone'], r['body']) for r in rows] == [(CONTACT, '[附件]'), (CONTACT, 'hello')], rows
    files = call('assistant.history', threadId=target['threadId'], kind='file')['rows']
    assert len(files) == 1 and files[0]['filename'] == 'fixture.txt'

    def proof():
        data = call('workspace.thread', **target)
        return dict(**target, version=1, phone=CONTACT, generation=data['generation'],
                    expectedDraft=data['draft'], lastId=data['messages'][-1]['id'],
                    expectedFile=(data['draftFile'] or {}).get('token', ''))

    for body, expected in [('hello back', 'sent'), ('', 'sent'), ('test clip', 'sent'), ('refuse', 'failed'), ('interrupt', 'unknown')]:
        if body:
            call('workspace.draft', **proof(), text=body)
        else:
            call('workspace.attachDraft', **proof(), filename='reply.txt', data='aGk=')
        if body == 'test clip':
            call('workspace.attachDraft', **proof(), filename='clip.mp4', data='AAAAGGZ0eXBpc29t')
        payload = proof()
        if body == 'hello back':
            incoming = next(m for m in call('workspace.thread', **target)['messages'] if m['text'] == 'hello')
            assert incoming['canQuote'] and not files[0].get('canQuote')
            call('send.prepare', **payload, quoteId=files[0]['id'], expect_error='已变化')
            preview = call('send.prepare', **payload, quoteId=incoming['id'])
            assert preview['quote'] == dict(text='hello', outgoing=False)
            call('send.start', **payload, operation=preview['operation'], confirm=True, expect_error='已变化')
            payload['quoteId'] = incoming['id']
        op = call('send.prepare', **payload)['operation']
        receipt = call('send.start', **payload, confirm=True, operation=op)
        wait_for_result(call, receipt, expected)
        if body == 'test clip':
            video = call('workspace.thread', **target)['messages'][-1]
            assert video['filename'] == 'clip.mp4' and video['text'] == body, video

    call('device.stop', ticket=ticket)
    assert call('device.info', **access)['remembered']
    mode.write_text('wait')
    ticket = call('device.probe', **access, scope='all', me=SELF, consent=True)['ticket']
    phase(ticket, 'ready')
    call('device.start', ticket=ticket, scope='all', confirm=True, background=True)
    until(lambda: any(row['phone'] == OTHER for row in call('assistant.pending', account='A', all=True)['rows']))
    assert not call('send.available', account='A', peer=OTHER)['available']
    assert not call('device.list')['errors']
    call('device.stop', ticket=ticket)
    ticket = call('device.probe', **access, scope='all', me=SELF, consent=True, media=True)['ticket']
    phase(ticket, 'ready')
    call('device.start', ticket=ticket, scope='all', media=True, confirm=True, background=True)
    until(lambda: any(r['body'] == 'old clip' for r in call('assistant.pending', account='A', all=True)['rows']))
    assert call('device.list')['rows'][0]['mediaIssues'] == 2
    assert not call('workspace.snapshot')['contacts'][0]['unreadMessages']
    assert call('workspace.snapshot')['customerCount'] == 1
    pending = call('assistant.pending', account='A', phone=OTHER)['rows']
    assert sorted(r['body'] for r in pending) == sorted(['pending photo', '[消息已撤回]', 'new contact'])
    photo, = [r for r in pending if r['filename']]
    revoked = next(r for r in pending if r['body'] == '[消息已撤回]')
    assert not photo['canQuote'] and not revoked['canQuote']
    proof = dict(account='A', phone=OTHER, id=photo['id'])
    assert call('assistant.waitingFile', **proof) == dict(filename='incoming.txt', data='aGk=')
    for wrong in (dict(account='B'), dict(phone=CONTACT), dict(id=revoked['id'])):
        call('assistant.waitingFile', **(proof | wrong), expect_error='变化')
    capture.group_customer(call, '匹配的原客户', OTHER)
    call('assistant.waitingFile', **proof, expect_error='变化')
    assert call('assistant.pending', account='A', phone=OTHER)['total'] == 0
    thread = next(row['threadId'] for row in call('workspace.snapshot')['contacts'] if row['phone']==OTHER)
    file, = call('assistant.history', threadId=thread, kind='file')['rows']
    assert file['filename']=='incoming.txt' and file['text']=='pending photo'
    assert call('assistant.file', threadId=thread, id=file['id'])['data']=='aGk='
    call('device.stop', ticket=ticket)
    call('device.forget', **access, confirm=True)
    assert not call('device.info', **access)['remembered']


def fake_launcher(base, bridge, source=FAKE):
    # Pin the test double in a new launcher using the same MSBuild target as production.
    # Keep the normal Core assembly and all SQLCipher dependencies from the release build.
    root = Path(__file__).resolve().parents[1]
    fixture = base / 'fixture'
    fixture.mkdir()
    (fixture / 'login.mjs').write_text(source.replace('__PNG__', solid_png()))
    (fixture / 'LICENSES.txt').write_text('Fixture')
    copyfile(root / 'Bridge/Program.cs', base / 'Program.cs')
    copyfile(root / 'Device/Device.targets', base / 'Device.targets')
    copyfile(root / 'Directory.Build.props', base / 'Directory.Build.props')
    (base / 'Nexus.Bridge.csproj').write_text("""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
          <ItemGroup><Reference Include="Nexus.Core" HintPath="app/Nexus.Core.dll" /></ItemGroup>
          <Import Project="Device.targets" />
        </Project>
    """)
    run(['dotnet', 'build', '-c', 'Release', '-p:DeviceRuntime=' + str(fixture),
         '-p:RestoreSources=' + str(base), '-p:NuGetAudit=false', '-p:UseSharedCompilation=false'],
        check=True, cwd=base)
    build = base / 'bin/Release/net10.0'
    copyfile(build / bridge.name, bridge)
    runtime = bridge.parent / 'Device'
    copytree(build / 'Device', runtime)
    (runtime / 'node').symlink_to(which('node'))
    return runtime


@contextmanager
def temporary_device(source=FAKE):
    with TemporaryDirectory() as folder:
        base = Path(folder)
        bridge = base / 'app' / capture.bridge.name
        copytree(capture.bridge.parent, bridge.parent, ignore=ignore_patterns('Device'))
        runtime = fake_launcher(base, bridge, source)
        with patch.object(capture, 'bridge', bridge), patch.object(desktop, 'bridge', bridge):
            yield runtime


def main():
    with temporary_device() as runtime, TemporaryDirectory() as home, capture.workspace(home, create=True) as call:
        check(call, runtime / 'mode')
    print('PASS direct pairing, wrong identity, approval, scoped text/media, send results, reopen and forget')


if __name__ == '__main__':
    main()
