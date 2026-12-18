"""Account removal must retire access while keeping prior history in the encrypted workspace."""
from hashlib import sha256
from json import dumps
from pathlib import Path
from tempfile import TemporaryDirectory

from capture import group_chat, workspace
from device import CONTACT, OTHER, account, grant, probe, server
from group_sync import GRANT
from seat_history import room
from seat_online import wait
from send_live import wait_for_round


def accounts(call, **options):
    return {r["code"]: r for r in call("maintenance.accounts", **options)["rows"]}


def identity(row):
    return {key: row[key] for key in ("code", "role", "revision")}


def delete(call, row):
    result = call("maintenance.account", operation="delete", confirm=True, **identity(row))
    assert result["code"] == row["code"] and result["generation"] > row["generation"]
    assert row["code"] not in accounts(call)
    return result


def pairing(home, call, code):
    # Match DirectClient.Folder for a synthetic device. No real pairing or login is performed.
    access = grant(call, code)
    owner = dict(account=code, generation=access["generation"])
    digest = sha256(dumps(owner, separators=(",", ":")).encode()).hexdigest().upper()
    folder = Path(home) / "WSNexus-Next" / ("workspace.db.device-" + digest)
    folder.mkdir()
    marker = folder / "device.sealed"
    marker.write_bytes(b"synthetic pairing")
    assert call("device.info", **access, role=accounts(call)[code]["role"], transport="device")["remembered"]
    return marker


def bind_monitor(call, name):
    return call("maintenance.account", operation="bind", role="monitor", code="", revision=0,
                binding=name, scope="all", transport="waha")


def check_monitor(home):
    with workspace(home, create=True) as call:
        bind_monitor(call, "first monitor")
        assert not call("groupSync.info", **GRANT)["phone"]
        row = accounts(call)[""]
        # The fixed monitor seat has an empty code. Omitting the field cannot select it.
        call("maintenance.account", operation="delete", confirm=True, role="monitor",
             revision=row["revision"], expect_error="请确认删除")
        call("maintenance.account", operation="delete", confirm=True, code="",
             revision=row["revision"], expect_error="账号编号")
        delete(call, row)
        assert not accounts(call)
        call("groupSync.info", **GRANT, expect_error="授权")
    with workspace(home) as call:
        assert not accounts(call)
        call("maintenance.account", operation="bind", binding="stale form", **identity(row), expect_error="变化")
        bind_monitor(call, "replacement monitor")
        fresh = accounts(call)[""]
        assert fresh["binding"] == "replacement monitor" and fresh["generation"] > row["generation"]
        assert fresh["revision"] > row["revision"]
        assert not call("groupSync.info", generation=fresh["generation"], monitorRevision=fresh["revision"],
                        feedVersion=0)["phone"]
        call("groupSync.info", **GRANT, expect_error="授权")
        call("maintenance.account", operation="delete", confirm=True, **identity(row), expect_error="变化")


def check_online(home):
    with workspace(home, create=True) as call, server() as mock:
        access = account(call)
        saved = group_chat(call, "保留客户", CONTACT)
        account(call, "B")
        ticket, ready = probe(call, mock, access)
        assert ready["phase"] == "ready"
        call("device.start", ticket=ticket, scope="all", confirm=True, background=True, send=True)
        wait_for_round(call, 1)
        pending = call("assistant.pending", account="A", phone=OTHER)
        assert pending["total"] == 1 and not pending["deleted"] and pending["composer"]["canSend"]
        assert not call("workspace.receipts", threadId=saved["threadId"])["readOnly"]
        before = accounts(call)
        args = identity(before["A"])
        call("maintenance.account", operation="delete", **args, expect_error="请确认删除")
        for changes, reason in [(dict(role="support"), "用途"), (dict(code="missing"), "变化"),
                                (dict(revision=args["revision"] - 1), "变化")]:
            call("maintenance.account", operation="delete", confirm=True, **(args | changes), expect_error=reason)
        assert accounts(call) == before and call("send.available", account="A", peer=CONTACT)["available"]
        # Deleting from a second window also revokes an already running receiver.
        with workspace(home) as other:
            delete(other, before["A"])
        wait(lambda: call("device.list"), lambda state: not state["rows"])
        call("device.poll", ticket=ticket, expect_error="结束")
        assert not call("send.available", account="A", peer=CONTACT)["available"]
        assert call("workspace.receipts", threadId=saved["threadId"])["readOnly"]
        assert accounts(call)["B"] == before["B"]
        assert call("device.info", **grant(call, "B"))["phone"] == ""
    with workspace(home) as call:
        assert "A" not in accounts(call)
        call("device.info", **access, expect_error="授权")
        for enabled in (False, True):
            call("assistant.authorize", account="A", archive=enabled, expect_error="绑定已变化")
        call("maintenance.account", operation="bind", code="A", role="assistant", binding="replacement",
             scope="all", confirm=True, expect_error="已删除")
        call("maintenance.account", operation="resume", **args, expect_error="变化")
        row, = call("customers.list", q=CONTACT)["rows"]
        assert row["id"] == saved["id"] and row["name"] == "保留客户"
        thread = call("workspace.thread", account="A", customerId=row["id"], threadId=saved["threadId"])
        assert thread["readOnly"]
        assert [m["text"] for m in thread["messages"]] == ["合成来信", "合成回复"]
        pending = call("assistant.pending", account="A", phone=OTHER)
        assert [r["body"] for r in pending["rows"]] == ["仅登记号码的来信"]
        assert pending["deleted"] and not pending["composer"]["canSend"]
        assert not call("send.available", account="A", peer=OTHER)["available"]
        assert call("workspace.snapshot")["customerCount"] == 1


def check_history(home):
    seats = [("support", "S"), ("vip", "V"), ("third", "T")]
    with workspace(home, create=True) as call:
        # Unbound records from older workspaces have no maintenance row or revision.
        legacy = group_chat(call, "旧客户", CONTACT, account="L")
        assert accounts(call)["L"]["revision"] == 0
        call("maintenance.account", operation="delete", confirm=True, code="L", role="assistant",
             expect_error="变化")
        history = [room(call, role, code) for role, code in seats]
        call("maintenance.account", operation="bind", role="support", code="N", binding="no history", scope="all")
        for key in history:
            call("assistant.room", **key, op="record", sender="成员", text="保留记录", outgoing=False)
        support = pairing(home, call, "S")
        vip = pairing(home, call, "V")
        call("maintenance.account", operation="revoke", confirm=True, **identity(accounts(call)["S"]))
        call("maintenance.account", operation="pause", **identity(accounts(call)["V"]))
        assert not accounts(call)["S"]["binding"] and not accounts(call)["V"]["enabled"]
        assert delete(call, accounts(call)["S"])["pairingCleared"]
        assert not support.exists() and vip.exists()
        assert delete(call, accounts(call)["V"])["pairingCleared"]
        assert not vip.exists()
        for row in accounts(call).values():
            delete(call, row)
        assert not accounts(call)
        snapshot = call("maintenance.backup")["id"]
        bind_monitor(call, "temporary")
        plan = call("maintenance.preview", id=snapshot)
        assert call("maintenance.restore", id=snapshot, preview=plan["preview"], confirm="恢复当前工作区")["restored"]
    with workspace(home) as call:
        assert not accounts(call)
        retained = accounts(call, includeDeleted=True)
        assert set(retained) == {"", "L", "S", "V", "T", "N"}
        assert all(r["deleted"] and not r["enabled"] and not r["binding"] for r in retained.values())
        assert not call("automation.sync")["accounts"]
        state = call("automation.status")
        assert not state["feeds"] and not state["seats"]
        assert not call("assistant.settings")
        assert not call("workspace.snapshot")["accounts"]
        assert call("workspace.thread", threadId=legacy["threadId"])["readOnly"]
        call("maintenance.account", operation="bind", code="L", role="assistant", binding="new owner",
             scope="all", confirm=True, expect_error="已删除")
        for key in history:
            assert not call("assistant.rooms", role=key["role"])["accounts"]
            # The optional history view must not resurrect empty retired seats.
            archive = call("assistant.rooms", role=key["role"], includeDeleted=True)
            seat, = archive["accounts"]
            assert seat["code"] == key["account"] and seat["deleted"] and not seat["enabled"]
            assert [r["id"] for r in archive["rooms"]] == [key["id"]]
            saved = call("assistant.room", **key)
            assert not saved["enabled"] and [m["text"] for m in saved["messages"]] == ["保留记录"]
            call("assistant.room", **key, op="record", sender="成员", text="禁止写入", expect_error="仅可查看历史")
            call("maintenance.account", operation="bind", code=key["account"], role=key["role"],
                 binding="new owner", scope="all", expect_error="已删除")


def check_cleanup_failure(home):
    with workspace(home, create=True) as call:
        room(call, "support", "S")
        access = grant(call, "S")
        marker = pairing(home, call, "S")
        # Make the synthetic pairing impossible to lock. Revocation must still commit.
        (marker.parent / "device.lock").mkdir()
        result = delete(call, accounts(call)["S"])
        assert not result["pairingCleared"] and marker.exists()
        call("device.info", **access, role="support", transport="device", expect_error="授权")


if __name__ == "__main__":
    for check in (check_monitor, check_online, check_history, check_cleanup_failure):
        with TemporaryDirectory() as home:
            check(home)
        print("PASS", check.__name__)
