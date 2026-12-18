"""Test a prior encrypted workspace. Pass its Bridge DLL and schema version (1 to 12)."""
from base64 import b64encode
import hashlib
import json
import os
import secrets
import shutil
import subprocess
import sys
import tempfile
from contextlib import contextmanager
from pathlib import Path

if not sys.platform.startswith("linux"):
    raise SystemExit("Only Linux HOME/XDG isolation is supported for this test.")
schema = int(sys.argv[2]) if len(sys.argv) > 2 else 2
latest = 13
assert 1 <= schema < latest
old = Path(sys.argv[1]).resolve(strict=True)
current = Path(__file__).resolve().parents[1] / "Bridge/bin/Release/net10.0/Nexus.Bridge.dll"
password = secrets.token_hex(16)


@contextmanager
def bridge(dll, root):
    env = dict(os.environ, HOME=str(root), XDG_DATA_HOME=str(root), XDG_CONFIG_HOME=str(root),
               XDG_CACHE_HOME=str(root), DOTNET_CLI_HOME=str(root))
    with subprocess.Popen(["dotnet", str(dll)], cwd=root, env=env, stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, encoding="utf8") as child:
        token = None

        def call(action, *, expected_error=None, **args):
            nonlocal token
            request = dict(id=1, action=action, args=args, session=token)
            print(json.dumps(request), file=child.stdin, flush=True)
            reply = json.loads(child.stdout.readline())
            if expected_error:
                assert expected_error in reply.get("error", ""), reply.get("error")
                return
            assert "result" in reply, reply.get("error")
            result = reply["result"]
            if "session" in result:
                token = result["session"]
            return result

        try:
            yield call
        finally:
            child.stdin.close()
            child.wait(timeout=12)


def check_history(call, enabled):
    page = call("workspace.thread", threadId=thread)
    assert page["draft"] == "旧版未发草稿"
    if schema >= 10:
        msg, = page["messages"]
        assert msg["reaction"] == "👏" and not msg.get("myReaction") and not msg.get("peerReaction")
    if schema >= 11:
        waiting = call("assistant.pending", account="A", phone="+12025550166")
        assert waiting["total"] == 1 and waiting["rows"][0]["body"] == "待关联来信"
        assert call("workspace.snapshot")["customerCount"] == 1
    if schema >= 6:
        history = call("assistant.room", **room)
        assert history["enabled"] is enabled
        assert history.get("jid", "") == "" and history["unread"] == 1
        assert history["draft"] == "旧版席位草稿"
        assert [message["text"] for message in history["messages"]] == ["仅本机群记录"]
        assert call("registry.list")["rows"][0]["slot"] == "001"


with tempfile.TemporaryDirectory() as tmp:
    home = Path(tmp)
    with bridge(old, home) as call:
        call("session.create", password=password)
        phone = "0987654321"
        if schema >= 8:
            customer = call("customers.save", name="旧工作区样例", phone=phone)
            row = call("workspace.start", customerId=customer["id"], account="A")
        else:
            row = call("workspace.save", name="旧工作区样例", phone=phone, account="A")
        thread = row["threadId"]
        if schema >= 10:
            msg = call("workspace.record", threadId=thread, outgoing=False, text="保留本机回应")
            call("assistant.message", threadId=thread, customerId=customer["id"], account="A",
                 op="reaction", ids=[msg["id"]], value="👏")
        call("workspace.draft", threadId=thread, text="旧版未发草稿")
        if schema >= 11:
            call("assistant.authorize", account="A", archive=True)
            call("assistant.import", account="A", phone="+12025550166", privateConfirmed=True,
                 rows=[dict(direction="来信", body="待关联来信", external="prior", stamp="2026-01-02 10:00")])
        preview = call("registry.preview", rows=[dict(phone=phone, device="设备1", slot="001")])
        batch = call("registry.import", **preview)
        if schema >= 6:
            call("maintenance.account", operation="bind", code="V", role="vip", scope="all", binding="合成账号")
            room = dict(account="V", role="vip")
            room.update(call("assistant.room", **room, op="create", name="升级演练"))
            call("assistant.room", **room, op="draft", text="旧版席位草稿")
            call("assistant.room", **room, op="record", sender="成员", text="仅本机群记录")
        if schema>=2:
            snapshot=call("maintenance.backup")["id"]
        call("session.lock")
    folder = home / "WSNexus-Next"
    assert (folder / "workspace.db").is_file()
    for i in range(2):
        with bridge(current, home) as call:
            call("session.unlock", password=password)
            check_history(call, True)
            assert call("registry.list")["total"] == 1
            assert call("workspace.snapshot")["total"] == 1
            report = call("maintenance.upgradeReport")
            assert report["当前版本"]==latest and report["外键异常"]==0
            assert report["升级前副本"][schema-1]["数量"]==1
            history = report["升级记录"]
            assert len(history)==1 and history[0]["previous"]==schema and history[0]["current"]==latest
            if i == 1:
                call("registry.undo", **batch)
                assert call("registry.list")["total"] == 0
                assert call("workspace.snapshot")["total"] == 1
            call("session.lock")
    # A program rollback must refuse the upgraded database without touching it.
    upgraded = folder / "workspace.db"
    digest = hashlib.sha256(upgraded.read_bytes()).digest()
    with bridge(old, home) as call:
        call("session.unlock", password=password, expected_error="资料库版本不匹配")
    assert hashlib.sha256(upgraded.read_bytes()).digest() == digest
    backup, = folder.glob(f"workspace.db.v{schema}-*.db")
    assert not backup.read_bytes().startswith(b"SQLite format 3")
    recovery = home / "restore"
    copy = recovery / "WSNexus-Next"
    copy.mkdir(parents=True)
    shutil.copyfile(backup, copy / "workspace.db")
    with bridge(old, recovery) as call:
        call("session.unlock", password=password)
        check_history(call, True)
        assert call("registry.list")["total"] == 1
        assert call("workspace.snapshot")["total"] == 1
        call("session.lock")
    if schema>=2:
        original, = folder.rglob(snapshot+".wsbackup")
        content=original.read_bytes()
        with bridge(current, home) as call:
            call("session.unlock", password=password)
            plan=call("maintenance.preview",id=snapshot)
            assert plan["version"]==schema and plan["current"]==latest
            assert plan["before"]["registry"]==0 and plan["after"]["registry"]==1
            result=call("maintenance.restore",id=snapshot,preview=plan["preview"],confirm="恢复当前工作区")
            assert result["restored"]
            call("session.lock")
            call("session.unlock",password=password)
            assert call("registry.list")["total"]==1
            check_history(call, False)
            assert call("maintenance.upgradeReport")["升级记录"]==history
        # First-use transfer to an unrelated home gets a fresh identity and an independent password.
        fresh=home/"other"
        fresh.mkdir()
        key=secrets.token_hex(16)
        with bridge(current, fresh) as call:
            size=256*1024
            for pos in range(0,len(content),size):
                block=b64encode(content[pos:pos+size]).decode()
                call("session.recovery",op="chunk",offset=pos,data=block)
            plan=call("session.recovery",op="preview",snapshot=snapshot,password=password)
            assert plan["version"]==schema
            call("session.recovery",op="create",preview=plan["preview"],confirm=True,password=key)
            call("session.unlock",password=key)
            report=call("maintenance.upgradeReport")
            assert report["操作"]=="从备份创建" and report["原版本"]==schema and report["当前版本"]==latest
            item, = report["升级记录"]
            assert item["previous"]==schema and item["current"]==latest and item["operation"]=="从备份创建"
            check_history(call, False)
            assert report["工作区"]!=plan["origin"] and call("registry.list")["total"]==1
        assert hashlib.sha256(original.read_bytes()).digest()==hashlib.sha256(content).digest()
        print("In-place restore and first installation from an untouched previous snapshot passed.")
    print(f"v{schema} workspace, second unlock, isolated undo, downgrade rejection and old app read-back passed.")
