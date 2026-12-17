"""One encrypted workspace, two assistants, a monitor and an unrelated phone register."""
from pathlib import Path
from tempfile import TemporaryDirectory
import hashlib
import json

from capture import workspace

phone = "0910000001"


def packet(call, account, first, through, *rows):
    sync = call("automation.sync", account=account)
    binding = next(a for a in sync["accounts"] if a["account"]==account)
    events = [dict(row,seq=i,at=f"2026-04-06T09:{i:02d}:10+08:00") for i,row in enumerate(rows,first)]
    data = dict(format=sync["format"], workspace=sync["workspace"], account=account,
                role=binding["role"], generation=binding["generation"], revision=binding["revision"],
                feedVersion=binding["version"], stream="onsite", first=first, last=events[-1]["seq"],
                through=through, events=events)
    return call("automation.capture", account=account, generation=binding["generation"], packet=data)


with TemporaryDirectory() as home:
    question = dict(phone=phone, direction="回复", id="Q", body="How long have you been investing?")
    answer = dict(phone=phone, direction="来信", id="A", body="3 saal")
    with workspace(home, create=True) as call:
        for code in ("", "A", "B"):
            call("maintenance.account",operation="bind",role="assistant" if code else "monitor",
                 code=code,scope="all",binding="设备"+code)
        plan = call("registry.preview", rows=[dict(device="仅独立台账",slot="007",phone=phone)])
        batch = call("registry.import", **plan)
        call("assistant.authorize", account="A", archive=True, model=True)
        assert packet(call,"A",2,2,answer)["coverage"]["missing"]==1
        packet(call,"B",1,1,dict(answer,body="私聊乙不应出现在甲的请求中"))
        assert call("workspace.snapshot")["customerCount"]==0
        assert call("assistant.pending")["total"]==2
    with workspace(home) as call:
        assert packet(call,"A",1,2,question)["coverage"]["checkpoint"]==2
        assert packet(call,"A",2,2,answer)["duplicate"]
        assert call("assistant.pending")["total"]==3
        directory = dict(type="群目录",group="group-1",title="周三班")
        membership = dict(type="群组事件",event="成员快照",group="group-1",id="g-1",complete=True,phones=[phone],count=1)
        assert packet(call,"",1,2,directory,membership)["coverage"]["checkpoint"]==2
        assert call("workspace.snapshot")["customerCount"]==1
        assert call("assistant.pending")["total"]==0
        records = {r["account"]:r for r in call("assistant.coverage")["rows"]}
        a, b = records["A"], records["B"]
        assert a["threadId"]!=b["threadId"] and a["customerId"]==b["customerId"]
        assert (a["received"],b["received"])==(2,1)
        request=dict(threadId=a["threadId"], customerId=a["customerId"], model="TeamoRouter / test",
                     mode="资料提取",prompt="核对投资年限")
        preview=call("assistant.preview",**request)
        ticket=call("assistant.request",**request,confirmed=True,preview=preview)
        def exchange(op, **args):
            return call("assistant.replyFile",threadId=a["threadId"],id=ticket["id"],op=op,**args)
        document=exchange("export")
        rendered=json.dumps(document, ensure_ascii=False)
        for value in ("私聊乙", "仅独立台账", phone):
            assert value not in rendered
        document["fields"]=exchange("pair",file=document)["options"]
        assert len(document["fields"])==1 and document["fields"][0]["value"]=="3 年"
        exchange("import",file=document)
        exchange("approve")
        fact, = call("assistant.facts",threadId=a["threadId"])["rows"]
        assert fact["answer"]=="3 saal" and not fact["years"] and fact["question"]==question["body"]
        call("assistant.resolve",id=fact["id"],customerId=a["customerId"],version=fact["version"],
             result="accept",value="3 年")
        call("maintenance.backup")
    snapshot, = Path(home).rglob("*.wsbackup")
    original=hashlib.sha256(snapshot.read_bytes()).digest()
    with workspace(home) as call:
        assert call("desk.people",id=a["customerId"])[0]["years"]=="3 年"
        assert call("assistant.facts",threadId=b["threadId"])["total"]==0
        assert call("maintenance.health")["summary"]["entries"]==0
        assert call("registry.list")["total"]==1
        call("registry.undo",**batch)
        assert call("registry.list")["total"]==0
        assert call("workspace.snapshot")["customerCount"]==1
        assert packet(call,"",1,2,directory,membership)["duplicate"]
    assert hashlib.sha256(snapshot.read_bytes()).digest()==original
    print("Passed: gap, replay, same phone in two accounts, roster, attributed question, explicit approval, restart and isolated undo.")
