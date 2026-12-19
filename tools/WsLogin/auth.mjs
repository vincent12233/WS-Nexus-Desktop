import fs from 'node:fs';
import path from 'node:path';
import {createCipheriv,createDecipheriv,createHash,randomBytes} from 'node:crypto';
import {BufferJSON,initAuthCreds,proto} from '@whiskeysockets/baileys';

// Linked-device suffixes differ between sessions of the same WhatsApp account.
export function inboxIdentity(...selfContacts) {
    const numbers=new Set();
    for(const contact of selfContacts){
        for(const jid of [contact?.id,contact?.phoneNumber]){
            const match=typeof jid==='string' && /^([1-9]\d{6,14})(?::\d+)?@(?:s\.whatsapp\.net|c\.us)$/.exec(jid);
            if(match)numbers.add(match[1]);
        }
    }
    return numbers.size===1?createHash('sha256').update('WSNexus/inbox/1/'+[...numbers][0]).digest('hex'):'';
}

// The native host holds an exclusive writer lock and supplies a Windows-user-protected key over stdin.
export function openAuth(folder,key) {
    if(key.length!==32) throw new Error('invalid key');
    const file=path.join(folder,'device.sealed');
    let saved;
    if(fs.existsSync(file)){
        const data=fs.readFileSync(file);
        const cipher=createDecipheriv('aes-256-gcm',key,data.subarray(0,12));
        cipher.setAuthTag(data.subarray(12,28));
        saved=JSON.parse(Buffer.concat([cipher.update(data.subarray(28)),cipher.final()]).toString(),BufferJSON.reviver);
        if(!saved.creds?.noiseKey || !saved.keys)throw new Error('invalid session');
    } else saved={creds:initAuthCreds(),keys:{}};
    function persist(){
        const iv=randomBytes(12);
        const cipher=createCipheriv('aes-256-gcm',key,iv);
        const payload=Buffer.concat([cipher.update(JSON.stringify(saved,BufferJSON.replacer),'utf8'),cipher.final()]);
        fs.writeFileSync(file+'.tmp',Buffer.concat([iv,cipher.getAuthTag(),payload]),{flush:true});
        fs.renameSync(file+'.tmp',file);
    }
    return {
        historyRequested:()=>saved.historyRequested??0,
        // Store the next retry number with the cooldown, never a request
        // identifier, message or permission to resume a previous scope.
        historyRetry:()=>saved.historyRetry??0,
        markHistoryRequested(time,nextRetry=0){
            saved.historyRequested=time;
            saved.historyRetry=nextRetry;
            persist();
        },
        clearHistoryRetry(){
            if(!saved.historyRetry)return;
            delete saved.historyRetry;
            persist();
        },
        archive:()=>saved.archive??[],
        saveArchive(rows){saved.archive=rows;persist();},
        state:{creds:saved.creds,keys:{
            async get(type,ids){
                const out={};
                for(const id of ids){
                    const value=saved.keys[type]?.[id];
                    if(value!=null)out[id]=type==='app-state-sync-key'?proto.Message.AppStateSyncKeyData.fromObject(value):value;
                }
                return out;
            },
            async set(changes){
                for(const [type,entries] of Object.entries(changes)){
                    const bucket=saved.keys[type]??={};
                    for(const [id,value] of Object.entries(entries)){
                        if(value==null)delete bucket[id];else bucket[id]=value;
                    }
                }
                persist();
            }
        }},
        save(update){Object.assign(saved.creds,update);persist();},
        revoke(){if(fs.existsSync(file))fs.renameSync(file,file+'.revoked-'+Date.now());}
    };
}
