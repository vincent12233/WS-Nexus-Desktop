"""Interrupt a synthetic import during the SQLite transaction, then lose its retry receipt."""
import json
import os
import select
import subprocess
import tempfile
import time
from pathlib import Path

from capture import PASSWORD, bridge, message, workspace


def interrupt(home, packet, after_commit):
    env = {**os.environ, "HOME": home, "XDG_DATA_HOME": home}
    with subprocess.Popen(["dotnet", str(bridge)], cwd=home, env=env, encoding="utf8",
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE) as child:
        def send(action, args, session=None):
            request = dict(id=1, action=action, session=session, args=args)
            print(json.dumps(request, ensure_ascii=False), file=child.stdin, flush=True)

        try:
            send("session.unlock", dict(password=PASSWORD))
            session = json.loads(child.stdout.readline())["result"]["session"]
            journal = Path(home) / "WSNexus-Next/workspace.db-journal"
            if not after_commit:
                assert not journal.exists()
            send("automation.capture", dict(account="A", generation=1, packet=packet), session)
            if after_commit:
                # The Bridge produced a response, but the client never reads it.
                assert select.select([child.stdout], [], [], 60)[0]
            else:
                limit = time.monotonic() + 30
                while not journal.exists():
                    assert not select.select([child.stdout], [], [], .001)[0], "missed the transaction"
                    assert time.monotonic() < limit
                assert journal.exists()
        finally:
            child.kill()
            child.wait(timeout=10)


def check(home):
    count = 2000
    events = [dict(message(1), id=f"source-{i}", seq=i, body=f"测试消息 {i}") for i in range(1, count+1)]
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", code="A", role="assistant", binding="本地测试", scope="all")
        sync = call("automation.sync", account="A")
        packet = dict(format=sync["format"], workspace=sync["workspace"], account="A", role="assistant",
                      generation=1, revision=1, feedVersion=0, stream="recovery",
                      first=1, last=count, through=count, events=events)
        call("registry.import", **call("registry.preview", rows=[dict(device="设备1", slot="01", phone=events[0]["phone"])]))

    interrupt(home, packet, False)
    with workspace(home) as call:
        assert call("maintenance.health")["integrity"]
        assert call("assistant.pending")["total"] == 0
        assert not call("automation.sync", account="A", detail=True)["rows"]
        assert call("automation.batches", account="A")["total"] == 0
        assert call("registry.list")["total"] == 1

    interrupt(home, packet, True)
    with workspace(home) as call:
        assert call("assistant.pending")["total"] == count
        retry = call("automation.capture", account="A", generation=1, packet=packet)
        assert retry["duplicate"] and retry["coverage"]["checkpoint"] == count
        assert call("automation.batches", account="A")["total"] == 1
        assert call("assistant.pending")["total"] == count
        assert call("workspace.snapshot")["customerCount"] == 0
        assert call("registry.list")["total"] == 1
        assert call("maintenance.health")["integrity"]


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        check(tmp)
    print("Interrupted 2,000 events rolled back. Lost acknowledgement replayed once, with the independent number intact.")
