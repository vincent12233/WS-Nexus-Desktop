"""Reopen authorized assistant receivers with simulated paired devices and a real encrypted workspace."""
from tempfile import TemporaryDirectory
from pathlib import Path
from capture import workspace
from device import CONTACT, SELF, OTHER, grant, poll
from device_direct import temporary_device, until
from device_history import HistoryDevice
from direct_groups import FAKE, bind
from seat_online import wait


def start(call, runtime, code, phone, remember, peer=""):
    bind(call, code, "assistant")
    call("assistant.authorize", account=code, archive=True)
    dev = HistoryDevice(runtime).profile(phone)
    scope = dict(scope="single" if peer else "all", peer=peer, includeArchived=True)
    ticket = call("device.probe", **grant(call, code), **scope, consent=True, me=phone)["ticket"]
    assert poll(call, ticket)["phase"] == "ready"
    call("device.start", **scope, ticket=ticket, confirm=True, send=True, resume=remember, background=True,
         suggestFill=True, fillWhenLinked=True, profileNames=True)
    if not peer:
        until(lambda: dev.commands("sync-settings"))


def check(home, runtime):
    with workspace(home, create=True) as call:
        start(call, runtime, "A", SELF, True)
        start(call, runtime, "B", OTHER, False)
    marker, = Path(home).rglob("receive.sealed")
    original = marker.read_bytes()
    assert SELF.encode() not in original
    marker.write_bytes(original[:-1]+bytes([original[-1]^1]))
    with workspace(home) as call:
        assert not call("device.resume", **grant(call))["started"]
    marker.write_bytes(original)
    with workspace(home) as call:
        dev = HistoryDevice(runtime).profile(SELF)
        assert not call("device.resume", **grant(call,"B"))["started"]
        assert call("device.resume", **grant(call))["started"]
        assert not call("device.resume", **grant(call))["started"]
        row, = wait(lambda:call("device.list")["rows"],lambda rows:rows and rows[0]["phase"]=="online")
        assert row["autoResume"] and not row["send"] and row["includeArchived"] and row["fillWhenLinked"] and row["profileNames"]
        toggle = dict(account="A", generation=1, ticket=row["ticket"], confirm=True)
        call("device.autoResume", **dict(toggle, account="B"), enabled=False, expect_error="授权")
        assert marker.exists()
        assert not call("device.autoResume", **toggle, enabled=False)["autoResume"]
        assert not marker.exists()
        assert call("device.autoResume", **toggle, enabled=True)["autoResume"]
        assert marker.exists()
        until(lambda:dev.commands("sync-settings"))
        dev.emit("archive-ready")
        dev.private("restored",key="RESTORE")
        wait(lambda:call("assistant.pending",account="A",phone=CONTACT),lambda result:result["total"]==1)
        assert not call("workspace.snapshot")["customerCount"]
        call("device.stop",ticket=row["ticket"])
        assert not marker.exists()
        assert not call("device.resume", **grant(call))["started"]
        marker.write_bytes(original)
        call("assistant.authorize",account="A",archive=False)
        call("assistant.authorize",account="A",archive=True)
        assert not call("device.resume", **grant(call))["started"]


def scoped_restart(home, runtime):
    with workspace(home, create=True) as call:
        start(call, runtime, "A", SELF, True)
        start(call, runtime, "B", OTHER, True, CONTACT)
    with workspace(home) as call:
        for code, number in (("A", SELF), ("B", OTHER)):
            dev = HistoryDevice(runtime).profile(number)
            assert call("device.resume", **grant(call, code), scope="all", send=True)["started"]
            wait(lambda: call("device.list")["rows"],
                 lambda rows: any(row["phase"]=="online" and row["account"]==code for row in rows))
            if code=="A":
                until(lambda: dev.commands("sync-settings"))
            else:
                assert not dev.commands("sync-settings")
        rows = {row["account"]: row for row in call("device.list")["rows"]}
        assert not rows["A"]["peer"] and rows["B"]["peer"] == CONTACT
        assert all(row["phase"] == "online" and not row["send"] for row in rows.values())
    # Simulate a disconnect during profile discovery.
    assert len(list(Path(home).rglob("receive.sealed"))) == 2
    with workspace(home) as call:
        assert not call("device.list")["rows"]
        dev = HistoryDevice(runtime).profile(SELF)
        assert call("device.resume", **grant(call, "A"))["started"]
        until(lambda: dev.commands("sync-settings"))
        # A is running, B is still queued. Both plans must be cancelled.
        call("session.lock", disconnect=True)
    assert not list(Path(home).rglob("receive.sealed"))
    with workspace(home) as call:
        for code in ("A", "B"):
            assert not call("device.resume", **grant(call, code))["started"]


if __name__=="__main__":
    with temporary_device(FAKE) as runtime, TemporaryDirectory() as home:
        check(home,runtime)
        with TemporaryDirectory() as second:
            scoped_restart(second, runtime)
    print("Sealed read-only resume, opt-out, stop, tampering and reauthorization passed.")
