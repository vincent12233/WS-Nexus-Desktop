"""Migrate business rows from two synthetic source databases into one offline workspace."""
from contextlib import closing
from hashlib import sha256
import json
from pathlib import Path
from shutil import which
import sqlite3
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots
from legacy_database import PASSPHRASE, PHONE, upload
from ws_entries_fixture import make as make_ws
from zhike_entries_fixture import make as make_zhike

ACTIVITY = "测试报名活动"
# Source count, eligible source rows, accepted original IDs (one Zhike ticket has two legs).
WS = {"开户": (1, 1, ["WS-A-1"]), "入金": (3, 3, ["WS-D-1"]),
      "跟票": (5, 2, ["WS-T-1"]), "报名": (1, 1, ["WS-R-1"])}
ZH = {"报名": (3, 3, ["R-01"]), "跟票": (5, 5, ["T-01", "T-01", "T-02"]),
      "入金": (6, 6, ["D-01", "D-02"]), "跟进": (4, 4, ["F-01", "F-02"])}


def inspect(call, path, kind, cases, **options):
    token = upload(call, path, kind)
    info = call("legacy.inspect", token=token, **options)
    rows = {"客户": call("legacy.page", token=token, offset=0)["rows"]}
    for scope, (total, eligible, ids) in cases.items():
        meta = call("legacy.scope", token=token, scope=scope)
        assert (meta["scope"], meta["total"], meta["eligible"], meta["pageSize"]) == (scope, total, eligible, 500), meta
        assert meta["digest"] == info["digest"]
        args = dict(token=token, scope=scope, offset=0)
        if kind == "zhike" and scope == "报名":
            call("legacy.page", **args, expect_error="活动")
            args["activity"] = ACTIVITY
        items = rows[scope] = call("legacy.page", **args)["rows"]
        assert len(items) == eligible + len(ids) - len(set(ids))
        assert all(r["kind"] == scope and r["fromDatabase"] and r["legacy"] for r in items)
        valid = [r for r in items if not r.get("skip")]
        assert sorted(r["sourceId"] for r in valid) == ids, items
        for row in valid:
            customer = "Z-02" if row["sourceId"] in ("R-01", "T-02", "D-02", "F-02") else "Z-01"
            assert row["customerSourceId"] == ("1" if kind == "ws" else customer)
            assert row["reference"]
        assert all(r.get("transferIssue") for r in items if r.get("skip"))
    call("legacy.cancel", token=token)
    return rows


def check_ticket_pages(call, path):
    # Pagination uses source positions. Splitting every ticket must not displace item 501.
    make_zhike(path)
    tickets = [dict(id=f"T{n}", customerId="Z-01", product=f"demo{n}", status="已确认",
                    buyDate="2025-01-01", sellDate="2025-01-02") for n in range(1, 502)]
    for duplicate in (False, True):
        if duplicate:
            tickets[-1]["id"] = tickets[0]["id"]
        with closing(sqlite3.connect(path)) as db, db:
            db.execute("UPDATE app_state SET json=json_set(json,'$.tickets',json(?))", (json.dumps(tickets),))
        token = upload(call, path, "zhike")
        call("legacy.inspect", token=token)
        if duplicate:
            call("legacy.scope", token=token, scope="跟票", expect_error="重复")
            assert call("legacy.page", token=token, offset=0)["rows"][0]["kind"] == "客户"
        else:
            meta = call("legacy.scope", token=token, scope="跟票")
            assert meta["eligible"] == 501
            call("legacy.page", token=token, scope="客户", offset=0, expect_error="重新")
            for offset, end in ((0, 500), (500, 501)):
                page = call("legacy.page", token=token, scope="跟票", offset=offset)["rows"]
                assert [(r["line"], r["sourceId"], r["sourcePart"]) for r in page] == [
                    (n, f"T{n}", part) for n in range(offset + 1, end + 1) for part in ("买入", "卖出")]
        call("legacy.cancel", token=token)

    # Follow Zhike's own list delimiters and product order, never duplicate a shared quantity.
    tickets = [dict(tickets[0], product="ＡＢＣ、abc、模拟一号"), dict(tickets[1], product="ABC DEF", quantity=6),
               dict(tickets[2], product="CODE1 CODE2", sellDate="")]
    with closing(sqlite3.connect(path)) as db, db:
        db.execute("UPDATE app_state SET json=json_set(json,'$.tickets',json(?))", (json.dumps(tickets),))
    token = upload(call, path, "zhike")
    call("legacy.inspect", token=token)
    call("legacy.scope", token=token, scope="跟票")
    page = call("legacy.page", token=token, scope="跟票", offset=0)["rows"]
    assert [r["line"] for r in page] == [1, 1, 1, 1, 2, 3, 3]
    assert [r["title"] for r in page[:4]] == ["ABC", "模拟一号"] * 2
    assert "数量" in page[4]["transferIssue"] and page[4]["skip"]
    assert [r["title"] for r in page[-2:]] == ["CODE1", "CODE2"]
    assert len({r["reference"] for r in page if not r.get("skip")}) == 6
    call("legacy.cancel", token=token)


def check_sources(ws, zhike, digest):
    with TemporaryDirectory() as home, workspace(home, create=True) as call, workspace(home) as peer:
        check_ticket_pages(call, Path(home) / "ticket-pages.sqlite")
        a = inspect(call, ws, "ws", WS, password=PASSPHRASE, digest=digest)
        b = inspect(call, zhike, "zhike", ZH)
        for secret in ("隔离数据", "移出名单不迁移", "封存不迁移", "排除不迁移", "身份冲突不迁移",
                       "凭证内容不迁移", "独立登记不迁移", "业务无关字段", "凭据不应被迁移"):
            assert secret not in str((a, b)), secret
        legs = [r for r in b["跟票"] if r["sourceId"] == "T-01"]
        assert {r["sourcePart"] for r in legs} == {"买入", "卖出"}
        opening = a["开户"]
        missing, = call("mixed.preview", rows=opening)["rows"]
        assert missing["status"] == "异常" and "客户" in missing["reason"]

        def commit(rows):
            plan = call("mixed.preview", rows=rows)
            return call("mixed.apply", rows=rows, revision=plan["revision"])

        commit(a["客户"])
        mismatch, = call("mixed.preview", rows=[dict(opening[0], name="另一客户")])["rows"]
        assert mismatch["status"] == "异常" and "姓名" in mismatch["reason"]
        deposit, = [r for r in a["入金"] if not r.get("skip")]
        unlinked, = call("mixed.preview", rows=[deposit])["rows"]
        assert unlinked["status"] == "异常" and "开户" in unlinked["reason"]

        # An intervening edit must invalidate the entire staged opening and deposit.
        rows = [deposit, *opening]
        plan = call("mixed.preview", rows=rows)
        assert all(p["status"] == "新增" for p in plan["rows"]), plan
        peer("maintenance.exclude", phone=PHONE[1:])
        call("mixed.apply", rows=rows, revision=plan["revision"], expect_error="重新预览")
        assert call("business.entries")["total"] == 0
        assert len(call("customers.audit", tab="批次")["rows"]) == 1

        # Retry the exact pending row after importing its missing opening.
        peer("maintenance.exclude", phone=PHONE[1:], remove=True)
        assert commit([deposit])["issues"] == 1
        issue, = call("customers.audit", tab="待复核")["rows"]
        assert json.loads(issue["source"]) == deposit
        assert call("mixed.preview", rows=[deposit])["rows"][0]["status"] == "跳过"
        assert commit(opening)["count"] == 1
        result = commit([deposit])
        assert result["count"] == 1 and not call("customers.audit", tab="待复核")["total"]
        call("mixed.undo", batch=result["batch"])
        assert call("customers.audit", tab="待复核")["rows"] == [issue]
        assert commit([dict(deposit, issueId=issue["id"])])["count"] == 1

        commit(b["客户"])
        assert commit(b["跟进"])["count"] == 2
        visit = next(r for r in b["跟进"] if r["sourceId"] == "F-01")
        plan = call("mixed.preview", rows=[visit, dict(visit, result="另一条跟进内容")])
        assert [r["status"] for r in plan["rows"]] == ["重复", "异常"], plan


def check_entries(call):
    profiles = {r["name"]: r["id"] for r in call("customers.list")["rows"]}
    assert len(profiles) == 4
    rows = call("business.entries", export=True)["rows"]
    entries = {json.loads(r["details"])["reference"]: r for r in rows}
    assert len(entries) == len(rows) == 10
    by_customer = {
        "合成甲": {"WS-A-1", "WS-D-1", "WS-T-1", "WS-R-1"},
        "知客样本甲": {"ZK-T-T-01-B", "ZK-T-T-01-S", "ZK-D-D-01"},
        "知客样本乙": {"ZK-T-T-02-B", "ZK-D-D-02", "ZK-R-R-01"},
    }
    for name, refs in by_customer.items():
        assert {key for key, r in entries.items() if r["customer"] == profiles[name]} == refs
    for ref, currency, amount in (("WS-D-1", "USD", 12123), ("ZK-D-D-01", "USD", 12345), ("ZK-D-D-02", "INR", 23400)):
        row = entries[ref]
        assert (row["currency"], row["amount_minor"], row["status"]) == (currency, amount, "待核实")
        assert not row["confirmed_minor"]
    assert not call("business.entries", kind="入金")["totals"]
    assert "TRADE-01" in entries["ZK-D-D-01"]["note"]
    assert json.loads(entries["ZK-D-D-01"]["details"])["external"] == "DEMO-USD-01"
    assert all(v in entries["ZK-R-R-01"]["note"] for v in ("TRADE-02", "SIGN-01"))
    deposit = entries["WS-D-1"]
    assert deposit["openingReference"] == entries["WS-A-1"]["openingKey"] == "WS-A-1"
    assert json.loads(deposit["details"])["external"] == "WS-X-1"
    assert all(v in deposit["note"] for v in ("120.00", "旧差异", "original.pdf"))
    assert json.loads(entries["WS-T-1"]["details"])["quantity"] == "1.5"
    assert json.loads(entries["WS-R-1"]["details"])["returned"] == "2025-02-06"
    for suffix, direction, day in (("B", "买入", "2025-01-03"), ("S", "卖出", "2025-01-09")):
        row = entries["ZK-T-T-01-" + suffix]
        assert (row["title"], row["day"], json.loads(row["details"])["direction"]) == ("模拟一号", day, direction)
    event = entries["ZK-R-R-01"]
    assert (event["title"], event["day"], event["status"]) == (ACTIVITY, "2025-11-15", "待确认")
    visits = {r["customer"]: r for r in call("business.visits")["rows"]}
    visit = visits[profiles["知客样本甲"]]
    assert (visit["stamp"], visit["account"]) == ("2025-11-17 09:18:30", "")
    assert all(v in visit["details"] for v in ("已联系", "电话", "2025-12-11"))
    assert "已回访" in visits[profiles["知客样本乙"]]["details"]
    assert call("business.visits")["total"] == 2 and not call("business.tasks")["total"]


def desktop(context, home, ws, zhike, digest):
    page, proc, errors = connect(context, home)
    page.set_default_timeout(20000)
    dialog = page.locator("dialog[open]").last
    choice = dialog.locator(".crm-intake:not([inert])").get_by_label("迁移内容", exact=True)

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    def layout(stage):
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 720})
            assert dialog.evaluate("e => e.scrollWidth <= e.clientWidth"), (stage, width)
            if stage == "deposit":
                preview = dialog.locator(".module-table")
                assert preview.evaluate("e => e.scrollWidth <= e.clientWidth"), width
                assert preview.locator("td").evaluate_all("cells => cells.every(e => e.scrollHeight <= e.clientHeight+1)"), width
            if shots:
                page.screenshot(path=shots / f"entries-{stage}-{width}.png")

    def apply(count, profiles=False):
        keep = dialog.get_by_label("写入后继续使用此文件")
        if profiles:
            expect(keep).not_to_be_checked()
            keep.check()
        expect(keep).to_be_checked()
        expect(dialog.get_by_label("写入前备份工作区")).to_be_checked()
        click(f"确认写入 {count} 条")
        expect(choice).to_be_visible()

    try:
        page.locator(".entry input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        expect(page.locator(".demo-label")).to_have_text("本机加密")
        with workspace(home) as call:
            ledger = call("registry.list")
            for path, cases in ((ws, WS), (zhike, ZH)):
                page.keyboard.press("Control+i")
                click("旧项目迁移")
                click("读取旧资料库")
                dialog.locator(".crm-legacy-db input[type=file]").set_input_files(path)
                if path == ws:
                    dialog.get_by_label("换机口令", exact=True).fill(PASSPHRASE)
                    dialog.get_by_label("来源 SHA-256", exact=True).fill(digest)
                click("核对资料库")
                click("预览客户")
                apply(2, profiles=True)
                for scope, (_, _, ids) in cases.items():
                    choice.select_option(scope)
                    expect(choice).to_have_value(scope)
                    if path == zhike and scope == "报名":
                        field = dialog.get_by_label("报名活动名称")
                        expect(dialog.get_by_role("button", name="预览明细")).to_be_disabled()
                        field.fill(ACTIVITY)
                        layout("activity")
                    click("预览明细")
                    expect(dialog).to_contain_text(f"将写入 {len(ids)} 条")
                    expect(dialog).to_contain_text("0 条待复核")
                    expect(dialog).to_contain_text(ids[0])
                    expect(dialog.get_by_role("button", name="修正", exact=True)).to_have_count(0)
                    if path == ws and scope == "入金":
                        for label in ("待核实", "121.23", "120.00", "WS-A-1"):
                            expect(dialog).to_contain_text(label)
                        layout("deposit")
                    apply(len(ids))
                    assert call("registry.list") == ledger
                    latest = call("customers.audit", tab="批次")["rows"][0]
                    details = call("mixed.details", batch=latest["id"])["rows"]
                    accepted = [r for r in details if r["status"] == "新增"]
                    assert sorted(r["sourceId"] for r in accepted) == ids, details
                    assert all(r["customerSourceId"] and r["kind"] == scope for r in accepted)
                    if path == zhike and scope == "跟票":
                        legs = call("mixed.details", batch=latest["id"], query="z-01")["rows"]
                        assert {r["sourcePart"] for r in legs if r["status"] == "新增"} == {"买入", "卖出"}

                    # Reopen the same source without re-entering its password or rereading the file.
                    expect(choice).to_have_value(scope)
                    if path == zhike and scope == "报名":
                        dialog.get_by_label("报名活动名称").fill(ACTIVITY)
                    click("预览明细")
                    expect(dialog).to_contain_text(f"将写入 0 条，跳过 {len(details)} 条，0 条待复核")
                    click("返回修改")
                click("关闭")
                expect(dialog).to_have_count(0)

            check_entries(call)
            batches = call("customers.audit", tab="批次")["rows"]
            assert len(batches) == 10
            call("mixed.undo", batch=batches[-1]["id"], expect_error="关联")
            call("mixed.undo", batch=batches[-2]["id"], expect_error="先撤销")
            click("资料治理", page)
            click("批次", page)
            table = page.locator(".crm:visible tbody")
            actions = table.get_by_role("button", name="撤销", exact=True)
            for count in range(len(batches), 0, -1):
                expect(actions).to_have_count(count)
                actions.first.click()
                click("确认撤销")
                expect(dialog).to_have_count(0)
            expect(actions).to_have_count(0)
            assert call("workspace.snapshot")["customerCount"] == call("business.entries")["total"] == 0
            assert not call("business.visits")["total"]
            assert call("registry.list") == ledger
        assert not errors, errors
    except Exception:
        print(page.locator("body").inner_text()[-1600:], errors)
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as sources, TemporaryDirectory() as home, sync_playwright() as pw:
        ws = Path(sources) / "entries.wsbackup"
        zhike = Path(sources) / "workspace.sqlite"
        digest = make_ws(ws, PASSPHRASE)
        make_zhike(zhike)
        original = sha256(zhike.read_bytes()).digest()
        check_sources(ws, zhike, digest)
        with workspace(home, create=True) as call:
            call("registry.save", row=dict(phone=PHONE, device="独立登记", slot="001"))
        browser = pw.chromium.launch(executable_path=which("chromium"))
        desktop(browser.new_context(offline=True, viewport={"width": 1280, "height": 720}), home, ws, zhike, digest)
        browser.close()
        assert sha256(ws.read_bytes()).hexdigest().upper() == digest
        assert sha256(zhike.read_bytes()).digest() == original
        print("WS and Zhike ledger migration, ownership, pending amounts, replay, ten undos and registry isolation passed.")
