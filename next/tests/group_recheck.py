"""Single-group roster checks and participant stream recovery on a loopback WAHA peer."""
from contextlib import contextmanager
from http.server import ThreadingHTTPServer
from queue import Queue
from tempfile import TemporaryDirectory
from threading import Event, Thread
from urllib.parse import unquote

from capture import workspace
from device import rejected
from group_events import Peer
from group_sync import FIRST, SECOND, SELF, MEMBER, OPAQUE, GRANT, poll, wait_background


class Monitor(Peer):
    def do_GET(self):
        server = self.server
        if server.fail and unquote(self.path) == f"/api/watch/groups/{server.fail}/participants/v2":
            server.requests.append(unquote(self.path))
            self.send_error(503)
            return
        super().do_GET()


@contextmanager
def peer():
    with ThreadingHTTPServer(("127.0.0.1", 0), Monitor) as server:
        server.me, server.peers = SELF, Queue()
        server.requests, server.bad = [], []
        server.started, server.release = Event(), Event()
        server.repeat = server.redirect = server.busy = server.switch = server.block = False
        server.fail = ""
        server.directory = [dict(id=key, subject="同名班") for key in (FIRST, SECOND)]
        server.rosters = {FIRST: [MEMBER], SECOND: [MEMBER]}
        Thread(target=server.serve_forever, daemon=True).start()
        try:
            yield server
            assert not server.bad, server.bad
        finally:
            server.release.set()
            server.shutdown()


def check(call, server):
    def progress(test):
        state = wait_background(call, lambda s: s["errors"] or s["rows"] and test(s["rows"][0]))
        assert not state["errors"], state
        return state["rows"][0]

    def start(members, events=False):
        ticket = call("groupSync.probe", consent=True, source="watch", port=server.server_port,
                      secret="synthetic", **GRANT)["ticket"]
        assert poll(call, ticket)["phase"] == "ready"
        call("groupSync.start", ticket=ticket, phone=SELF, confirm=True, interval=15,
             background=True, confirmBackground=True, members=members, confirmMembers=members,
             events=events, confirmEvents=events)
        return progress(lambda r: r["phase"] == "waiting" and (not events or r["eventStatus"] == "live"))

    def groups():
        # Only the first entry receives the selected group's history and totals.
        return {r["externalId"]: r for r in call("groups.directory", sort="name")["rows"]}

    def scope(jid):
        group = groups()[jid]
        return dict(ticket=ticket, generation=1, groupId=group["id"], externalId=jid, version=group["version"])

    def watch(jid, enabled):
        group = groups()[jid]
        call("groups.save", id=group["id"], generation=1, name=group["name"], version=group["version"],
             externalId=jid, watched=enabled)

    def refresh(jid, **changes):
        result = call("groupSync.refreshRoster", **{**scope(jid), **changes})
        assert result["phase"] == "roster" and result["recheck"]["state"] == "running", result
        assert result["recheck"]["externalId"] == jid

    def finish(expected):
        state = progress(lambda r: r["phase"] == "waiting")
        record = state["recheck"]
        assert record["state"] == expected and record["at"], state
        # The scheduled full scan must not slide forward or be counted twice.
        assert state["rounds"] == 1 and state["lastComplete"] == initial["lastComplete"]
        assert state["waitSeconds"] <= initial["waitSeconds"]
        return record

    def block():
        server.started.clear()
        server.release.clear()
        server.block = True
        refresh(FIRST)
        assert server.started.wait(15)

    def roster_reads():
        return [p.split("/")[4] for p in server.requests if p.endswith("/participants/v2")]

    call("maintenance.account", operation="bind", role="monitor", scope="all", code="",
         binding="测试专用", transport="waha")
    call("registry.save", row=dict(phone="+12025550131", device="仅登记", slot="002"))
    registry = call("registry.list")
    # Recovering the event stream cannot grant permission to download rosters.
    ticket = start(False, True)["ticket"]
    server.peers.get(timeout=10).drop()
    events_only = server.peers.get(timeout=15)
    progress(lambda r: r["phase"] == "waiting" and r["reconnectChecks"] == 1)
    rejected(lambda: refresh(FIRST), "名册")
    assert not roster_reads() and call("groupSync.list")["rows"]
    call("groupSync.stop", ticket=ticket)
    assert events_only.closed.wait(5)
    old = ticket
    initial = start(True, True)
    ticket = initial["ticket"]
    stream = server.peers.get(timeout=10)
    local = "12345603@g.us"
    call("groups.save", generation=1, name="同名班", externalId=local)
    original = groups()
    assert original[FIRST]["name"] == original[SECOND]["name"]
    assert original[FIRST]["members"] == original[SECOND]["members"] == 1
    server.requests.clear()
    rejected(lambda: refresh(FIRST, ticket=old), "结束")
    rejected(lambda: refresh(local), "群")
    for wrong in (dict(generation=2), dict(groupId=original[SECOND]["id"]), dict(version=0)):
        rejected(lambda: refresh(FIRST, **wrong), "群|版本|授权")
    assert not roster_reads()

    # A transient per-group failure must not drop the live event subscription.
    server.fail = FIRST
    refresh(FIRST)
    assert finish("failed")["error"] and not stream.closed.is_set()
    server.fail = ""
    server.rosters[FIRST] = [dict(id="12025550131@c.us", role="admin"), OPAQUE]
    refresh(FIRST)
    record = finish("done")
    assert record["observed"] == 2 and record["partial"] and not record["unchanged"]
    assert record["created"] == record["received"] == record["pending"] == 1
    after = groups()
    assert after[FIRST]["members"] == 2 and after[FIRST]["pending"] == 1
    assert after[SECOND] == original[SECOND], after[SECOND]
    assert call("registry.list") == registry
    refresh(FIRST)
    assert finish("done")["unchanged"] and groups() == after
    assert roster_reads() == [FIRST]*3 and "/api/watch/groups" not in server.requests

    # A pause and immediate resume cannot authorize a response from before the pause.
    server.rosters[FIRST] = [dict(id="12025550132@c.us", role="participant")]
    block()
    rejected(lambda: refresh(SECOND), "名册|同步|等待|核对")
    watch(FIRST, False)
    watch(FIRST, True)
    server.release.set()
    server.block = False
    finish("cancelled")
    assert groups()[FIRST]["members"] == 2 and call("workspace.snapshot")["customerCount"] == 2

    # A dropped event stream requires a fresh directory and only enabled rosters.
    watch(SECOND, False)
    rejected(lambda: refresh(SECOND), "群|暂停")
    server.directory[0]["subject"] = "重连后改名"
    server.requests.clear()
    stream.drop()
    replacement = server.peers.get(timeout=15)
    recovered = progress(lambda r: r["phase"] == "waiting" and r["reconnectChecks"] == 1)
    assert recovered["rounds"] == 2 and not recovered["reconnectingCheck"] and recovered["lastRecheck"]
    assert recovered["eventStatus"] == "live" and recovered["eventInterruptions"] == 1
    assert roster_reads() == [FIRST] and "/api/watch/groups" in server.requests
    now = groups()
    assert now[FIRST]["name"] == "重连后改名" and now[FIRST]["members"] == 3
    assert now[SECOND]["members"] == 1 and not now[SECOND]["watched"]
    assert not call("groups.list", generation=1, groupId=now[FIRST]["id"], tab="members", status="left")["total"]

    # A changed owner, unlike a transient roster error, stops the entire monitor.
    server.rosters[FIRST] = [dict(id="12025550133@c.us", role="participant")]
    server.switch = True
    refresh(FIRST)
    failed = wait_background(call, lambda s: s["errors"])
    assert not failed["rows"] and "身份" in failed["errors"][0]["error"] and replacement.closed.wait(5)
    assert groups() == now

    # Pausing and resuming the account invalidates in-flight work from its old grant.
    server.me, server.switch = SELF, False
    server.rosters[FIRST] = [dict(id="12025550132@c.us", role="participant")]
    ticket = start(True)["ticket"]
    server.rosters[FIRST] = [dict(id="12025550133@c.us", role="participant")]
    block()
    call("maintenance.account", operation="pause", code="", role="monitor", revision=1)
    call("maintenance.account", operation="resume", code="", role="monitor", revision=2)
    server.release.set()
    failed = wait_background(call, lambda s: s["errors"])
    assert not failed["rows"] and "授权" in failed["errors"][0]["error"]
    assert groups() == now and call("registry.list") == registry


if __name__ == "__main__":
    with peer() as server, TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call, server)
    print("Single roster scope, stale requests, replay, reconnect reconciliation and revocation passed.")
