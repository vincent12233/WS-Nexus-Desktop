"""Import only the independent number ledger from two synthetic desktop databases."""
from base64 import b64encode
from hashlib import sha256
from pathlib import Path
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots
from legacy_database import PASSPHRASE, PHONE, upload
from legacy_registry_fixture import make_ws, make_zhike

SCOPE = "手机号登记"


def inspect(call, path, count):
    ws = path.suffix == ".wsbackup"
    digest = sha256(path.read_bytes()).hexdigest().upper()
    token = upload(call, path, "ws" if ws else "zhike", domain="registry")
    credentials = dict(password=PASSPHRASE, digest=digest) if ws else {}
    info = call("legacy.inspect", token=token, **credentials)
    assert (info["scope"], info["version"], info["digest"]) == (SCOPE, 31 if ws else 34, digest)
    assert (info["pageSize"], info["total"], info["eligible"]) == (500, count, count)
    return token


def read(call, token, offset=0):
    rows = call("legacy.page", token=token, scope=SCOPE, offset=offset)["rows"]
    assert [r["line"] for r in rows] == list(range(offset + 1, offset + len(rows) + 1))
    assert all(r["kind"] == SCOPE and r["fromDatabase"] and r["sheet"] for r in rows)
    contents = str(rows)
    for value in ("知客样本甲", "知客备注甲", "合成甲", "合成备注", "无关字段不迁移", "凭证不迁移", PASSPHRASE):
        assert value not in contents
    return rows


def check_pages(call, path):
    # Reading the second page first must still catch duplicate numbers and reserved positions.
    rows = [dict(id=f"P-{n}", code=f"{n:04d}", phone=f"09000{n:05d}", device="设备甲") for n in range(500)]
    rows[1]["phone"] = ""
    rows += [dict(rows[0], id="P-500", device="设备乙"), dict(rows[1], id="P-501")]
    for n, phone in enumerate(("0099123456\x00extra", 1.25e16, {"token": "凭证不迁移"}), 502):
        rows.append(dict(id=f"P-{n}", code=str(n), phone=phone, device="设备乙"))
    make_zhike(path, rows)
    token = inspect(call, path, len(rows))
    last = read(call, token, 500)
    assert [r["sourceId"] for r in last] == [r["id"] for r in rows[500:]]
    assert all("重复" in r.get("issue", "") for r in last[:2])
    assert all(r.get("issue") and not r["phone"] for r in last[2:])
    first = read(call, token)
    assert len(first) == 500 and [r["sourceId"] for r in first] == [r["id"] for r in rows[:500]]
    assert not any(r.get("issue") for r in first)
    call("registry.preview", rows=[first[0], last[0]], expect_error="批次")
    # Even when the first page has not been saved, the second cannot claim its positions.
    preview = call("registry.preview", rows=last)
    for row in preview["rows"]:
        row.update(issue="", note="只改备注，不能绕过原库核对")
    skipped = call("registry.import", **preview)
    assert not skipped["count"] and not call("registry.list")["total"]
    saved = call("registry.import", **call("registry.preview", rows=first))
    assert saved["count"] == call("registry.list")["total"] == 500
    assert not call("registry.import", **call("registry.preview", rows=last))["count"]
    undo(call, saved, first[0]["sheet"])
    assert not call("registry.list")["total"]
    call("legacy.cancel", token=token)


def seed(call):
    customer = call("customers.save", name="同号客户", phone=PHONE, city="保留城市")
    call("business.save", kind="入金", day="2025-02-01", customer=customer["id"], currency="USD", amount="7.00")
    call("registry.save", row=dict(phone=PHONE, device="多开手机9", slot="099", note="保留原备注"))
    call("registry.save", row=dict(phone="", device="多开手机2", slot="002", note="待补位置"))


def crm(call):
    return call("customers.list")["rows"], call("business.entries", export=True)["rows"]


def undo(call, result, sheet):
    batch = result["batchId"]
    review = call("registry.history", batchId=batch)
    assert review["total"] == result["count"] and not review["batch"]["blocked"]
    assert sheet in review["batch"]["operation"]
    assert call("registry.undo", batchId=batch, revision=review["revision"])["count"] == result["count"]


def check_sources(ws, zhike, digest):
    with TemporaryDirectory() as home, workspace(home, create=True) as call, workspace(home) as peer:
        check_pages(call, Path(home) / "pages.sqlite")
        seed(call)
        profiles = crm(call)
        # Each reader remains confined to its original domain, even if a client sends the wrong scope.
        part = dict(kind="zhike", size=zhike.stat().st_size, data=b64encode(zhike.read_bytes()[:1024]).decode())
        partial = call("legacy.chunk", domain="registry", offset=0, **part)["token"]
        call("legacy.chunk", token=partial, domain="crm", offset=1024, **part, expect_error="重新")
        call("legacy.inspect", token=partial, expect_error="重新")
        regular = upload(call, zhike, "zhike")
        call("legacy.inspect", token=regular)
        call("legacy.scope", token=regular, scope=SCOPE, expect_error="独立")
        call("legacy.page", token=regular, scope=SCOPE, offset=0, expect_error="重新")
        customers = call("legacy.page", token=regular, offset=0)["rows"]
        assert "独立备注" not in str(customers)
        call("registry.preview", rows=customers, expect_error="独立")
        call("registry.save", row=customers[0], expect_error="独立")
        call("legacy.cancel", token=regular)
        bad = upload(call, ws, "ws", domain="registry")
        call("legacy.inspect", token=bad, password=PASSPHRASE, digest="0" * 64, expect_error="摘要")
        token = inspect(call, ws, 3)
        peer("legacy.page", token=token, scope=SCOPE, offset=0, expect_error="重新")
        call("legacy.scope", token=token, scope="客户", expect_error="独立")
        call("legacy.page", token=token, scope="客户", offset=0, expect_error="重新")
        rows = read(call, token)
        assert [r.get("phone") for r in rows[:2]] == [PHONE, "+12025550102"]
        assert rows[0]["sourceUpdated"] == "2025-02-03 09:20:00"
        assert digest[:12] in rows[0]["sheet"]
        call("mixed.preview", rows=rows, expect_error="独立")
        call("customers.preview", rows=rows, expect_error="独立")
        call("customers.save", **rows[0], expect_error="独立")
        call("legacy.cancel", token=token)
        call("legacy.page", token=token, scope=SCOPE, offset=0, expect_error="重新")
        preview = call("registry.preview", rows=rows)
        assert [r["status"] for r in preview["rows"]] == ["冲突", "更新", "异常"]
        assert preview["rows"][0]["canTransfer"]
        peer("registry.save", row=dict(phone="0888000001", device="另一台设备"))
        before = call("registry.list")
        call("registry.import", **preview, expect_error="重新预览")
        assert call("registry.list") == before and not call("registry.history")["total"]

        # An unapproved transfer is skipped. Filling a reserved position preserves its original note.
        update = call("registry.import", **call("registry.preview", rows=rows))
        assert update["count"] == update["summary"]["updated"] == update["summary"]["conflict"] == 1
        original, = call("registry.list", search=PHONE)["rows"]
        assert original["device"] == "多开手机9"
        filled, = call("registry.list", search="+12025550102")["rows"]
        assert (filled["slot"], filled["role"], filled["channel"], filled["note"]) == ("002", "外勤", "柜台", "待补位置")
        assert filled["createdAt"] == next(r for r in before["rows"] if r["slot"] == "002")["createdAt"]
        transfer = call("registry.preview", rows=rows)
        transfer["rows"][0]["transfer"] = True
        moved = call("registry.import", **transfer)
        assert moved["count"] == moved["summary"]["moved"] == 1
        changed, = call("registry.list", search=PHONE)["rows"]
        assert (changed["device"], changed["slot"], changed["note"]) == ("多开手机1", "001", "保留原备注")

        token = inspect(call, zhike, 7)
        records = read(call, token)
        assert [r["sourceId"] for r in records] == [f"PR-{n}" for n in range(1, 8)]
        assert records[0]["sourceCreated"] == "2025-02-01T10:10:10.000Z"
        plan = call("registry.preview", rows=records)
        assert [r["sourceId"] for r in plan["rows"]] == [r["sourceId"] for r in records]
        assert [r["status"] for r in plan["rows"]] == ["新增", "异常", "新增", "新增", "新增", "新增", "异常"]
        assert all("尾号" in r["reason"] for r in plan["rows"][2:4])
        saved = call("registry.import", **plan)
        assert saved["count"] == saved["summary"]["added"] == 5
        same_tail = call("registry.list", search="6543210")["rows"]
        assert {r["phone"] for r in same_tail} == {"009876543210", "9876543210", "919876543210"}
        new, = call("registry.list", search="独立备注")["rows"]
        assert new["slot"] == "003" and new["createdAt"].startswith("2025-02-01T10:10:10")
        assert not new["updatedAt"].startswith("2025-02-03")
        assert call("registry.list", missing=True)["rows"][0]["slot"] == "006"
        assert call("registry.list", search="2025550175")["total"] == 1  # unrelated CRM exclusion
        replay = call("registry.import", **call("registry.preview", rows=records))
        assert not replay["count"] and crm(call) == profiles
        undo(call, saved, records[0]["sheet"])
        undo(call, moved, rows[0]["sheet"])
        undo(call, update, rows[0]["sheet"])
        assert call("registry.list")["rows"] == before["rows"] and not call("registry.history")["total"]
        assert crm(call) == profiles
        call("session.lock")
        call("legacy.page", token=token, scope=SCOPE, offset=0, expect_error="锁定")


def desktop(context, home, ws, zhike, digest):
    page, proc, errors = connect(context, home)
    page.set_default_timeout(20000)
    ledger = page.locator(".registry")
    dialog = page.locator("dialog[open]").last
    receipt = ledger.locator(".number-receipt")

    def click(name, scope=ledger):
        scope.get_by_role("button", name=name, exact=True).click()

    def correct(record, field, value):
        click("修正", dialog.locator("tbody tr").filter(has_text=record))
        dialog.get_by_label(field, exact=True).fill(value)
        click("修正并重新识别", dialog)

    def layout(stage):
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 760})
            assert dialog.evaluate("e => e.scrollWidth <= e.clientWidth"), (stage, width)
            details = dialog.locator("td small")
            assert details.evaluate_all("rows => rows.every(e => e.scrollWidth <= e.clientWidth)"), (stage, width)
            if shots:
                page.screenshot(path=shots / f"registry-{stage}-{width}.png")

    try:
        page.locator(".entry input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("[data-tab=phone]").click()
        click("批量导入")
        draft = "多开手机8\n088 0999988888"
        ledger.get_by_label("号码清单").fill(draft)
        with workspace(home) as call:
            before, profiles = call("registry.list")["rows"], crm(call)
            for path, count, total in ((ws, 2, 2), (zhike, 5, 7)):
                click("旧库迁移")
                expect(dialog).to_contain_text("旧库手机号迁移")
                dialog.locator(".crm-legacy-db input[type=file]").set_input_files(path)
                if path == ws:
                    dialog.get_by_label("换机口令", exact=True).fill(PASSPHRASE)
                    dialog.get_by_label("来源 SHA-256", exact=True).fill(digest)
                click("核对资料库", dialog)
                expect(dialog.get_by_role("button", name="预览号码")).to_be_enabled()
                expect(dialog.locator("input[type=password]")).to_have_count(0)
                if path == zhike:
                    layout("source")
                click("预览号码", dialog)
                expect(dialog.get_by_label("写入前备份工作区")).to_be_checked()
                if path == ws:
                    expect(dialog.get_by_label("从 多开手机9 转移")).not_to_be_checked()
                    expect(dialog.get_by_role("button", name="确认导入 1 条")).to_be_enabled()
                    correct("+999", "手机号码", "12025550111")
                    expect(dialog.get_by_role("alert")).to_contain_text("国际号码")
                    click("取消", dialog)
                    correct("+999", "手机号码", "+12025550111")
                    expect(dialog.get_by_role("button", name="确认导入 2 条")).to_be_enabled()
                    assert call("registry.list")["rows"] == before
                    click("返回选批", dialog)
                    click("预览号码", dialog)
                    expect(dialog).to_contain_text("+999")
                    dialog.get_by_label("从 多开手机9 转移").check()
                    layout("transfer")
                else:
                    expect(dialog).to_contain_text("009876543210")
                    expect(dialog).to_contain_text("独立备注")
                    layout("zhike")
                    selected = dialog.get_by_label("导入", exact=True).first
                    selected.uncheck()
                    click("重新核对", dialog)
                    expect(selected).not_to_be_checked()
                    correct("PR-2", "手机号码", "0098-76543210")
                    expect(dialog.get_by_role("alert")).to_contain_text("重复")
                    click("取消", dialog)
                    correct("PR-4", "接码渠道", "核对渠道")
                    expect(dialog).to_contain_text("核对渠道")
                    expect(selected).not_to_be_checked()
                    expect(dialog.get_by_role("button", name="确认导入 4 条")).to_be_enabled()
                    selected.check()
                click(f"确认导入 {count} 条", dialog)
                expect(dialog).to_have_count(0)
                expect(receipt).to_contain_text(f"已导入 {count} 条")
                assert call("registry.list")["total"] == total and crm(call) == profiles
                if path == ws:
                    expect(receipt).to_contain_text("转移 1")
                    click("批量导入")
                    expect(ledger.get_by_label("号码清单")).to_have_value(draft)
                    ledger.get_by_role("button", name="全部号码").click()
                else:
                    expect(receipt).to_contain_text("跳过 2 条")
                    assert call("registry.list", search="核对渠道")["rows"][0]["phone"] == "919876543210"
                    with page.expect_download() as download:
                        click("导出跳过明细", receipt)
                    exported = download.value.path().read_text(encoding="utf-8-sig")
                    assert all(v in exported for v in ("PR-2", "PR-7", "2025-02-03T09:20:00"))
                    assert "凭证不迁移" not in exported and "知客备注甲" not in exported
            assert len(call("maintenance.backups")["rows"]) == 2
            for expected in (2, 1):
                click("批次记录")
                rows = dialog.locator("tbody tr")
                expect(rows).to_have_count(expected)
                click("查看明细", rows.first)
                expect(dialog).to_contain_text("移除新增 5 条" if expected == 2 else "撤回转移")
                click("确认撤销", dialog)
                expect(dialog).to_have_count(0)
            assert not call("registry.history")["total"]
            assert call("registry.list")["rows"] == before and crm(call) == profiles

            # A successful write advances the selector but must never confirm the next page.
            more = zhike.with_name("two-pages.sqlite")
            make_zhike(more, [dict(id=f"M-{n}", phone=f"07600{n:05d}") for n in range(501)])
            click("旧库迁移")
            dialog.locator("input[type=file]").set_input_files(more)
            click("核对资料库", dialog)
            click("预览号码", dialog)
            expect(dialog.locator("tbody tr")).to_have_count(50)
            dialog.get_by_label("导入", exact=True).first.uncheck()
            click("确认导入 499 条", dialog)
            expect(dialog).to_contain_text("上批已导入 499 条，跳过 1 条")
            expect(dialog.locator("select")).to_have_value("500")
            click("预览号码", dialog)
            expect(dialog).to_contain_text("M-500")
            assert call("registry.list")["total"] == len(before)+499
            click("确认导入 1 条", dialog)
            expect(dialog).to_have_count(0)
            assert call("registry.list")["total"] == len(before)+500
            for _ in range(2):
                click("撤销旧库迁移")
                click("确认撤销", dialog)
                expect(dialog).to_have_count(0)
            assert not call("registry.history")["total"]
        assert not errors, errors
    except Exception:
        if shots:
            page.screenshot(path=shots / "registry-failed.png")
        print(page.locator("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as sources, TemporaryDirectory() as home, sync_playwright() as pw:
        ws = Path(sources) / "numbers.wsbackup"
        zhike = Path(sources) / "workspace.sqlite"
        digest = make_ws(ws, PASSPHRASE)
        make_zhike(zhike)
        original = sha256(zhike.read_bytes()).digest()
        check_sources(ws, zhike, digest)
        with workspace(home, create=True) as call:
            seed(call)
            before, profiles = call("registry.list")["rows"], crm(call)
        browser = pw.chromium.launch(executable_path=which("chromium"))
        desktop(browser.new_context(offline=True, viewport={"width": 1280, "height": 760}), home, ws, zhike, digest)
        browser.close()
        with workspace(home) as call:
            assert call("registry.list")["rows"] == before and crm(call) == profiles
        assert sha256(ws.read_bytes()).hexdigest().upper() == digest
        assert sha256(zhike.read_bytes()).digest() == original
        print("WS and Zhike number migration, scope isolation, paging, approval, backup, replay and undo passed.")
