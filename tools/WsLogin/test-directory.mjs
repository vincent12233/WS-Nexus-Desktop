import assert from 'node:assert/strict';
import {findTargetGroup,joinedDirectory} from './directory.mjs';

const title="Synthetic  Group",id="120363123456789012";
const group=(subject,id)=>({tag:'group',attrs:{subject,id},get content(){throw Error('Member records must never be read');}});
async function lookup(rows){
    return findTargetGroup(async request=>{
        assert.deepEqual(request,{tag:'iq',attrs:{type:'get',xmlns:'w:g2',to:'@g.us'},content:[{tag:'participating',attrs:{}}]});
        return {content:[{tag:'groups',content:rows}]};
    },title);
}
assert.deepEqual(await lookup([group('Other',null),group('Synthetic\u00a0\u00a0Group',id)]),{result:'match',title,jid:id+'@g.us'});
assert.equal((await lookup([group('Other',id)])).result,'missing');
assert.equal((await lookup([group(title,id),group(title,id+'@g.us')])).result,'match');
assert.equal((await lookup([group(title,id),group(title,'12345-67890@g.us')])).result,'ambiguous');
assert.equal((await lookup([group(title,'12345@lid')])).result,'invalid');
assert.equal((await findTargetGroup(async()=>({}),title)).result,'invalid');
console.log('PASS directory request shape, target-only projection, whitespace, duplicate and invalid ID rejection');

const catalog=(nodes)=>joinedDirectory(async()=>({content:[{tag:'groups',content:nodes}]}));
assert.equal((await catalog([{tag:'error',attrs:{code:'503'}}])).result,'invalid');
assert.equal((await catalog([group('X',id),group('Y',id)])).result,'invalid');
assert.deepEqual(await catalog([]),{result:'catalog',groups:[]});
console.log('PASS incomplete and contradictory group directories are not authoritative');
for(const response of [
    {attrs:{type:'error'},content:[{tag:'groups'}]},
    {content:[{tag:'groups'},{tag:'groups'}]},
    {content:[{tag:'groups'},{tag:'error'}]}
])assert.equal((await joinedDirectory(async()=>response)).result,'invalid');
