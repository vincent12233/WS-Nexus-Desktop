"""Race independent local desktop pipes against one synthetic SQLCipher workspace."""
import json
import os
import subprocess
import sys
import tempfile
import threading
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from pathlib import Path

if not sys.platform.startswith("linux"):
    raise SystemExit("Only Linux HOME/XDG isolation is supported for this test.")

bridge = Path(__file__).resolve().parents[1] / "Bridge/bin/Release/net10.0/Nexus.Bridge.dll"


class Window:
    def __init__(self, home, create, password="temporary-rotation-check"):
        self.process = subprocess.Popen(
            ["dotnet", str(bridge)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            env={**os.environ, "HOME": home, "XDG_DATA_HOME": home}, cwd=home, encoding="utf-8")
        self.token = None
        try:
            action = "session.create" if create else "session.unlock"
            self.token = self.call(action, password=password)["session"]
        except BaseException:
            self.close()
            raise

    def call(self, action, **args):
        request = dict(id=1, session=self.token, action=action, args=args)
        print(json.dumps(request), file=self.process.stdin, flush=True)
        reply = json.loads(self.process.stdout.readline())
        assert "error" not in reply, (action, reply)
        return reply["result"]

    def close(self):
        self.process.stdin.close()
        self.process.wait(timeout=15)
        self.process.stdout.close()


def test(home):
    with ExitStack() as stack:
        windows = []
        for index in range(3):
            window = Window(home, create=index == 0)
            stack.callback(window.close)
            windows.append(window)
        workspace = Path(home) / "WSNexus-Next" / "workspace.db"
        assert workspace.exists() and not workspace.read_bytes().startswith(b"SQLite format 3")
        main = windows[0]
        manual = main.call("maintenance.backup")["id"]
        main.call("maintenance.schedule", minutes=15, copies=1)
        barrier = threading.Barrier(len(windows), timeout=15)

        def tick(window):
            barrier.wait()
            return window.call("maintenance.tick")

        with ThreadPoolExecutor(len(windows)) as pool:
            results = list(pool.map(tick, windows))
        created = [row["id"] for row in results if row["created"]]
        assert len(created) == 1, results
        expected = {manual, created[0]}
        for window in windows:
            rows = window.call("maintenance.backups")["rows"]
            assert {row["id"] for row in rows} == expected, rows
            assert not window.call("maintenance.tick")["created"]
    # Startup after all file handles have been released, including the rotation lock.
    reopened = Window(home, create=False)
    try:
        assert {p.stem for p in workspace.parent.rglob("*.wsbackup")} == expected
        plan = reopened.call("maintenance.preview", id=created[0])
        assert plan["origin"] == plan["target"]
        assert not reopened.call("maintenance.tick")["created"]
    finally:
        reopened.close()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home:
        test(home)
    print("Three desktop processes created one verified automatic copy and preserved the manual copy.")
