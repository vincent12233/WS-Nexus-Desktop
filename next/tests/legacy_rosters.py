"""Read legacy monitor rosters through the desktop bridge. Synthetic databases only."""
from datetime import datetime
from hashlib import sha256
from pathlib import Path
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from backup_verify import verify
from capture import PASSWORD, workspace
from desktop import connect, shots
from legacy_database import PASSPHRASE, upload
from legacy_rosters_fixture import GROUP, TITLE, WS_MONITOR, WS_TIME, ZHIKE_MONITOR, ZHIKE_TIME, make_ws, make_zhike

GRANT = dict(generation=1, monitorRevision=1, feedVersion=0)
SCOPE = "在群名册"


def inspect(call, path, digest):
    ws = path.suffix == ".wsbackup"
    token = upload(call, path, "ws" if ws else "zhike", domain="rosters")
    credentials = dict(password=PASSPHRASE, digest=digest) if ws else {}
    info = call("legacy.inspect", token=token, **GRANT, **credentials)
    assert (info["scope"], info["digest"]) == (SCOPE, digest)
    group, = info["groups"]
    assert (info["total"], group["key"], group["title"], group["count"]) == (1, GROUP, TITLE, 3)
    return dict(token=token, rosterId=group["id"], **GRANT)


def seed(call, binding, phone):
    call("maintenance.account", operation="bind", role="monitor", code="", binding=binding, scope="all")
    call("customers.save", name="原有客户", phone=phone, city="保留城市")
    call("registry.save", row=dict(phone=phone, device="独立设备", slot="001"))


def exclusions(path, binding, digest, phones):
    first, second = [p[1:] if p.startswith("+") else "+" + p for p in phones]
    with TemporaryDirectory() as home, workspace(home, create=True) as call:
        seed(call, binding, phones[0])
        registry = call("registry.list")
        batch = call("legacy.roster", **inspect(call, path, digest))
        args = dict(rows=batch["rows"], stamp=batch["stamp"], **GRANT)
        original = call("groups.importPreview", **args)
        call("maintenance.exclude", phone=second)
        call("groups.import", **args, revision=original["revision"], confirmed=True, expect_error="重新预览")
        plan = call("groups.importPreview", **args)
        assert plan["excluded"] == 1 and not plan["created"]
        assert [r["phone"] for r in plan["results"] if r["status"] == "已排除"] == [phones[1]]
        saved = call("groups.import", **args, revision=plan["revision"], confirmed=True)
        assert saved["excluded"] == 1 and saved["count"] == 1 and not saved["created"]
        target = dict(groupId=saved["groupId"], generation=1)
        member, = call("groups.list", **target, tab="members")["rows"]
        assert member["phone"] == phones[0]
        identity = member["identity"] or "synthetic"
        call("groups.event", **target, source="seen", kind="join", identity=identity, phone=phones[0])
        track = call("groups.track", **target, message="known", own=True)
        call("groups.receipt", **target, trackId=track["trackId"], customerId=member["customer"], state="read")
        rule = call("automation.rule", title="已读跟进", segment="确认阅读")
        assert call("automation.preview", id=rule["id"])["count"] == 1
        blocked = call("groups.exclude", generation=1, phones=[first, phones[0]])
        assert blocked["count"] == blocked["duplicates"] == 1
        assert call("automation.preview", id=rule["id"])["count"] == 0
        call("groups.trackPreview", **target, message="blocked", own=True, expect_error="排除")
        call("groups.speech", **target, source="blocked", body="合成数据", authorized=True,
             customerId=member["customer"], expect_error="排除")
        event = call("groups.event", **target, kind="leave", source="by-id", identity=identity)
        assert event["excluded"] == 1 and not event["count"]
        assert call("groups.list", **target, tab="members", status="active")["total"] == 1
        assert call("customers.list")["total"] == 1 and call("registry.list") == registry


def preview(call, path, digest, phones):
    auth = inspect(call, path, digest)
    call("legacy.scope", token=auth["token"], scope="客户", expect_error="独立")
    call("legacy.page", token=auth["token"], scope="手机号登记", offset=0, expect_error="独立")
    call("legacy.conversations", token=auth["token"], expect_error="独立")
    for field in (*GRANT, "rosterId"):
        call("legacy.roster", **dict(auth, **{field: 99}), expect_error="重新")
    batch = call("legacy.roster", **auth)
    rows = batch["rows"]
    assert [row["line"] for row in rows] == [1, 2, 3]
    assert all(row["group"] == GROUP and row["title"] == TITLE and digest[:12] in row["sheet"] for row in rows)
    assert all(row["kind"] == "baseline" and row["fromDatabase"] for row in rows)
    original = WS_TIME if path.suffix == ".wsbackup" else ZHIKE_TIME
    stamp = datetime.fromisoformat(original).astimezone().strftime("%Y-%m-%d %H:%M:%S")
    assert batch["stamp"] == stamp
    assert all(row["stamp"] == stamp for row in rows if row["phone"] in phones)
    assert not any(term in str(rows) for term in ("普通账号", "已退群", "已封存", "人工锁定", "客服专席"))
    call("customers.save", **rows[0], expect_error="群组监控")
    call("customers.preview", rows=rows, expect_error="群组监控")
    call("mixed.preview", rows=rows, expect_error="群组监控")
    call("registry.preview", rows=rows, expect_error="独立")
    assert all(not {"body", "text", "secret", "password"}.intersection(r) for r in rows)
    assert PASSPHRASE not in str(batch)
    args = dict(rows=rows, stamp=batch["stamp"], **GRANT)
    report = call("groups.importPreview", **args)
    assert report["confirmMonitor"] and report["created"] == 1
    assert {r["phone"] for r in report["results"] if r["status"] != "跳过"} == set(phones)
    assert report["skipped"] == 1 and "时间" in next(r["reason"] for r in report["results"] if r["status"] == "跳过")
    args.update(stamp=report["stamp"], revision=report["revision"])
    call("groups.import", **args, expect_error="确认")
    call("groups.import", **dict(args, revision="expired"), confirmed=True, expect_error="重新")
    assert not call("groups.coverage", generation=1)["rows"]
    assert call("customers.list")["total"] == 1
    call("legacy.cancel", token=auth["token"])
    call("legacy.roster", **auth, expect_error="重新")
    return args


def desktop(context, home, path, digest):
    page, proc, errors = connect(context, home)
    page.set_default_timeout(30000)
    groups = page.locator(".grp:visible")
    dialog = page.locator("dialog[open]").last

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    def layout(stage=""):
        widths = (390, 1280) if path.suffix == ".wsbackup" else (1280, 390)
        for width in widths:
            page.set_viewport_size(dict(width=width, height=800))
            for area in (dialog, dialog.locator(".grp-preview:visible")):
                assert area.evaluate("d => d.scrollWidth <= d.clientWidth")
            if shots:
                page.screenshot(path=shots / f"roster-{path.stem}-{stage}{width}.png")

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        click("导入群表", groups)
        click("旧库名册")
        dialog.locator(".crm-legacy-db input[type=file]").set_input_files(path)
        if path.suffix == ".wsbackup":
            dialog.get_by_label("换机口令", exact=True).fill(PASSPHRASE)
            dialog.get_by_label("来源 SHA-256", exact=True).fill(digest)
        click("核对资料库")
        expect(dialog).to_contain_text(TITLE)
        expect(dialog).to_contain_text(GROUP)
        expect(dialog.locator("input[type=password]")).to_have_count(0)
        layout("source-")
        search = dialog.get_by_label("搜索旧库群组")
        search.fill("不存在的群")
        expect(dialog).to_contain_text("未找到匹配群组")
        search.fill(GROUP)
        click("预览名册")
        expect(dialog).to_contain_text("关联已有客户")
        expect(dialog).to_contain_text("新建客户")
        expect(dialog).to_contain_text("原有客户")
        expect(groups.locator(".grp-links button")).to_have_count(0)
        expect(dialog.get_by_label("写入前备份工作区")).to_be_checked()
        commit = dialog.get_by_role("button", name="确认写入 2 行", exact=True)
        expect(commit).to_be_disabled()
        dialog.get_by_label("我已核实资料来自专用监控号").check()
        layout()
        expect(commit).to_be_in_viewport(ratio=1)
        commit.click()
        expect(dialog).to_have_count(0)
        expect(groups.locator(".grp-links")).to_contain_text(GROUP)
        assert not errors, errors
    except Exception:
        if shots:
            page.screenshot(path=shots / "roster-failed.png")
        print(errors, page.locator("body").inner_text()[-1000:])
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


def check(context, path, binding, phones):
    digest = sha256(path.read_bytes()).hexdigest().upper()
    exclusions(path, binding, digest, phones)
    with TemporaryDirectory() as home:
        with workspace(home, create=True) as call:
            seed(call, binding, phones[0])
            original = call("registry.list")
            args = preview(call, path, digest, phones)
        desktop(context, home, path, digest)
        with workspace(home) as call:
            backup, = call("maintenance.backups")["rows"]
            assert verify(call, id=backup["id"])["digest"] == backup["digest"]
            group, = call("groups.coverage", generation=1)["rows"]
            assert (group["externalId"], group["members"], group["pending"]) == (GROUP, 2, 0)
            target = dict(generation=1, groupId=group["id"])
            members = call("groups.list", **target, tab="members")["rows"]
            assert {m["phone"] for m in members} == set(phones)
            known = next(m for m in members if m["phone"] == phones[0])
            assert known["name"] == "原有客户"
            if binding == ZHIKE_MONITOR:
                assert known["role"] == "admin" and known["observedName"] == "群友乙"
            events = call("groups.list", **target, tab="events")["rows"]
            assert len(events) == 2 and all(e["kind"] == "baseline" and not e["notice"] for e in events)
            assert call("customers.list")["total"] == 2 and call("registry.list") == original
            # Replaying the same source must not generate more events, even after a restart.
            again = call("groups.importPreview", **args)
            assert again["skipped"] == len(args["rows"]) and not again["changed"]
            auth = inspect(call, path, digest)
            call("maintenance.account", operation="pause", code="", role="monitor", revision=1)
            call("legacy.roster", **auth, expect_error="重新")
            assert call("groups.list", **target, tab="events")["rows"] == events
    assert sha256(path.read_bytes()).hexdigest().upper() == digest


if __name__ == "__main__":
    expect.set_options(timeout=30000)
    with TemporaryDirectory() as folder, sync_playwright() as pw:
        ws, zhike = Path(folder) / "monitor.wsbackup", Path(folder) / "workspace.sqlite"
        make_ws(ws, PASSPHRASE, "UPDATE excluded SET phone=substr(phone,2); UPDATE group_exclusion SET phone=substr(phone,2);")
        make_zhike(zhike, "UPDATE ws_group_exclusions SET phone='+'||phone;")
        browser = pw.chromium.launch(executable_path=which("chromium"))
        for path, binding in [(ws, WS_MONITOR), (zhike, ZHIKE_MONITOR)]:
            context = browser.new_context(offline=True, viewport=dict(width=1280, height=800))
            phones = ("+12025550101", "+12025550102") if path == ws else ("2025550172", "2025550178")
            check(context, path, binding, phones)
            context.close()
        browser.close()
        print("Legacy monitor rosters, explicit confirmation, backup, replay, isolation and revoked access passed.")
