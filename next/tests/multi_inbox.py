"""Stress the shared database with independent synthetic assistants. No real logins."""
from tempfile import TemporaryDirectory
from time import monotonic, sleep, time

from capture import workspace
from device import CONTACT, grant, poll
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import bind
from reconnect_queue import BURST

ACCOUNTS = 8
PER_PAGE = 96
PAGES = 5


def check(call, runtime):
    devices = {}
    for n in range(ACCOUNTS):
        code = f"CS{n:02}"
        me = f"+120255502{n:02}"
        bind(call, code, "assistant")
        call("assistant.authorize", account=code, archive=True)
        device = HistoryDevice(runtime).profile(me)
        ticket = call("device.probe", **grant(call, code), scope="all", me=me, consent=True)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("device.start", ticket=ticket, scope="all", background=True, confirm=True)
        until(lambda: device.commands("sync-settings"))
        device.emit("archive-ready")
        devices[code] = device

    stamp = int(time()) - 1000
    for code, device in devices.items():
        def text(i):
            # Same external IDs and customer across assistants must stay isolated.
            return dict(phone=CONTACT, key=f"id{i}", body=f"{code}-{i}", at=stamp+i, outgoing=False)
        pages = [dict(state="private-batch", texts=[text(i) for i in range(n, n+PER_PAGE)])
                 for n in range(0, PAGES*PER_PAGE, PER_PAGE)]
        device.emit("burst", rows=[*pages, pages[0], dict(state="private-text", notify=True, **text(999))])

    start = monotonic()
    samples = []
    while True:
        now = monotonic()
        state = call("device.list")
        samples.append(monotonic()-now)
        assert not state["errors"] and len(state["rows"]) == ACCOUNTS, state
        if all(r["historyReceived"] == PAGES*PER_PAGE and r["liveReceived"] == 1 and
               r["duplicate"] == PER_PAGE for r in state["rows"]):
            break
        assert monotonic()-start < 40, state
        sleep(0.015)

    print(f"{ACCOUNTS} devices, {ACCOUNTS*PAGES*PER_PAGE} history messages in {monotonic()-start:.2f}s, "
          f"longest device.list call {1000*max(samples):.0f} ms")
    assert call("workspace.snapshot")["customerCount"] == 0
    bindings = [dict(account=code, generation=1, owner=f"+120255502{n:02}") for n, code in enumerate(devices)]
    now = monotonic()
    queue = call("assistant.replyQueue", bindings=bindings, details=True)
    print(f"Waiting reply scan {(monotonic()-now)*1000:.0f} ms")
    assert queue["total"] == ACCOUNTS and {r["account"] for r in queue["rows"]} == set(devices)
    assert all(r["messages"] == PAGES*PER_PAGE+1 and not r["threadId"] for r in queue["rows"])
    for code, device in devices.items():
        pending = call("assistant.pending", account=code, phone=CONTACT)
        assert pending["total"] == PAGES*PER_PAGE+1
        assert all(row["body"].startswith(code+"-") for row in pending["rows"])
        assert not device.commands("send")
        assert len(device.commands("sync-settings")) == 1


if __name__ == "__main__":
    with temporary_device(BURST) as runtime, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call, runtime)
