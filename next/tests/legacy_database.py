"""Import disposable WS portable and Zhike databases through the offline desktop UI."""
from base64 import b64encode
from hashlib import sha256
from pathlib import Path
from shutil import which
from tempfile import TemporaryDirectory
import sqlite3

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots
from legacy_ws_fixture import make as make_ws
from legacy_zhike_fixture import make as make_zhike

PASSPHRASE = "synthetic-only-ws-transfer"
PHONE = "+12025550101"


def upload(call, path, kind, domain="crm"):
    data = path.read_bytes()
    token = ""
    for offset in range(0, len(data), 32768):
        chunk = data[offset:offset + 32768]
        reply = call("legacy.chunk", kind=kind, domain=domain, token=token, offset=offset,
                     size=len(data), data=b64encode(chunk).decode())
        assert reply["offset"] == offset + len(chunk)
        token = reply["token"]
    return token


def check_paging(call, path):
    digest = make_ws(path, PASSPHRASE, """
        WITH RECURSIVE sample(n) AS (SELECT 6 UNION ALL SELECT n+1 FROM sample WHERE n<505)
        INSERT INTO customer(id,name,raw,phone)
        SELECT n,'合成'||n,'+12025558'||printf('%03d',n),'+12025558'||printf('%03d',n) FROM sample;
    """)
    token = upload(call, path, "ws")
    info = call("legacy.inspect", token=token, password=PASSPHRASE, digest=digest)
    assert (info["eligible"], info["pageSize"]) == (503, 500)
    first, last = [call("legacy.page", token=token, offset=offset)["rows"] for offset in (0, 500)]
    assert (len(first), len(last)) == (500, 3) and not any(row.get("skip") for row in last)
    assert [int(row["sourceId"]) for row in first+last] == [1, 2, *range(5, 506)]
    call("legacy.cancel", token=token)


def inspect_sources(ws, zhike, digest):
    with TemporaryDirectory() as home, workspace(home, create=True) as call, workspace(home) as peer:
        chunk = dict(kind="ws", size=ws.stat().st_size, data=b64encode(ws.read_bytes()[:1024]).decode())
        partial = call("legacy.chunk", offset=0, **chunk)["token"]
        call("legacy.chunk", token=partial, offset=2048, expect_error="重新", **chunk)
        call("legacy.page", token=partial, offset=0, expect_error="重新")
        for password, expected, error in [(PASSPHRASE, "0"*64, "摘要"), ("wrong-password", digest, "口令")]:
            token = upload(call, ws, "ws")
            call("legacy.inspect", token=token, password=password, digest=expected, expect_error=error)
            call("legacy.page", token=token, offset=0, expect_error="重新")
        other = Path(home) / "unrelated.sqlite"
        with sqlite3.connect(other) as db:
            db.execute("CREATE TABLE customers(id TEXT, name TEXT)")
        call("legacy.inspect", token=upload(call, other, "zhike"), expect_error="知客")
        check_paging(call, Path(home) / "page.wsbackup")

        token = upload(call, ws, "ws")
        info = call("legacy.inspect", token=token, password=PASSPHRASE, digest=digest)
        assert (info["version"], info["total"], info["eligible"]) == (31, 5, 3), info
        assert info["digest"] == digest
        peer("legacy.page", token=token, offset=0, expect_error="重新")
        rows = call("legacy.page", token=token, offset=0)["rows"]
        assert {row["sourceId"] for row in rows} == {"1", "2", "5"}
        assert all(row["legacy"] and row["kind"] == "客户" and isinstance(row["line"], int) for row in rows)
        assert rows[-1]["skip"] and rows[-1]["transferIssue"] and "phone" not in rows[-1]
        assert "隔离数据" not in str(rows) and PASSPHRASE not in str(rows)
        call("legacy.cancel", token=token)
        call("legacy.page", token=token, offset=0, expect_error="重新")

        # A conflicting local change between preview and commit must roll back the entire import.
        preview = call("mixed.preview", rows=rows)
        peer("customers.save", name="本机同号", phone=PHONE, city="保留值")
        call("mixed.apply", rows=rows, revision=preview["revision"], expect_error="重新预览")
        customer, = call("customers.list")["rows"]
        assert (customer["city"], customer["name"]) == ("保留值", "本机同号")
        assert "姓名" in call("mixed.preview", rows=rows)["rows"][0]["reason"]
        call("maintenance.exclude", phone="+12025550102")
        assert "排除" in call("mixed.preview", rows=rows)["rows"][1]["reason"]

        token = upload(call, zhike, "zhike")
        info = call("legacy.inspect", token=token)
        assert (info["version"], info["total"], info["eligible"]) == (34, 6, 3), info
        assert info["digest"] == sha256(zhike.read_bytes()).hexdigest().upper()
        rows = call("legacy.page", token=token, offset=0)["rows"]
        assert {row["sourceId"] for row in rows} == {"Z-01", "Z-02", "Z-03"}
        assert rows[-1]["skip"] and rows[-1]["transferIssue"] and "phone" not in rows[-1]
        assert "独立登记不迁移" not in str(rows) and "敏感字段不迁移" not in str(rows)
        call("session.lock")
        call("legacy.page", token=token, offset=0, expect_error="锁定")
        assert not list(Path(home).rglob("*.part"))


def desktop(context, home, ws, zhike, digest):
    page, proc, errors = connect(context, home)
    page.set_default_timeout(20000)
    dialog = page.locator("dialog[open]").last

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    def layout(stage):
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 720})
            assert dialog.evaluate("e => e.scrollWidth <= e.clientWidth"), width
            if shots:
                page.screenshot(path=shots / f"legacy-{stage}-{width}.png")

    def preview(path, retry=False):
        page.keyboard.press("Control+i")
        click("旧项目迁移")
        click("读取旧资料库")
        dialog.locator(".crm-legacy-db input[type=file]").set_input_files(path)
        if path == ws:
            key = dialog.get_by_label("换机口令", exact=True)
            source = dialog.get_by_label("来源 SHA-256", exact=True)
            if retry:
                key.fill(PASSPHRASE)
                source.fill("0"*64)
                click("核对资料库")
                expect(dialog.get_by_role("alert")).to_contain_text("摘要")
                expect(key).to_have_value("")
            key.fill(PASSPHRASE)
            source.fill(digest)
        click("核对资料库")
        expect(dialog.get_by_role("button", name="预览客户")).to_be_enabled()
        expect(dialog.locator("input[type=password]")).to_have_count(0)
        expect(dialog.locator(".crm-source-counts b")).to_have_text(["5", "3", "2"] if path == ws else ["6", "3", "3"])
        if retry:
            layout("source")
        click("预览客户")

    try:
        page.locator(".entry input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        expect(page.locator(".demo-label")).to_have_text("本机加密")
        with workspace(home) as call:
            ledger = call("registry.list")
            for index, path in enumerate((ws, zhike)):
                preview(path, retry=path == ws)
                expect(dialog).to_contain_text("将写入 2 条，跳过 1 条，0 条待复核")
                expect(dialog).to_contain_text("原编号 " + ("5" if path == ws else "Z-03"))
                layout(path.suffix[1:])
                expect(dialog.get_by_label("写入前备份工作区")).to_be_checked()
                assert call("workspace.snapshot")["customerCount"] == 2 * index
                click("确认写入 2 条")
                expect(page.locator("dialog[open]")).to_have_count(0)
                assert call("registry.list") == ledger
                assert len(call("maintenance.backups")["rows"]) == index+1
                preview(path)
                expect(dialog).to_contain_text("将写入 0 条，跳过 3 条，0 条待复核")
                click("关闭")
                assert call("workspace.snapshot")["customerCount"] == 2 * (index + 1)

            profiles = {row["name"]: row for row in call("customers.list")["rows"]}
            assert len(profiles) == 4 and not call("business.entries")["total"]
            a, b = profiles["合成甲"], profiles["知客样本甲"]
            assert a["phone"] == PHONE and a["raw_phone"] == "+1 (202) 555-0101"
            assert b["phone"] == "+919876543210" and b["raw_phone"] == "+91 98765 43210"
            assert (a["city"], a["owner"], a["created_day"]) == ("孟买", "林", "2025-02-03")
            assert (b["city"], b["vip_code"], b["created_day"]) == ("Mumbai", "V-007", "2026-02-03")
            assert all(p["hot"] and p["vip"] and p["job"] == "教师" for p in (a, b))
            assert not profiles["知客样本乙"]["investor"] and not call("business.tasks")["total"]
            batches = call("customers.audit", tab="批次")["rows"]
            assert len(batches) == 2
            click("资料治理", page)
            click("批次", page)
            table = page.locator(".crm:visible tbody")
            for index, batch in enumerate(batches):
                details = call("mixed.details", batch=batch["id"])["rows"]
                assert len(details) == 3 and all(row["sheet"] == batch["legacySource"] for row in details)
                assert all(row["sourceId"] for row in details)
                expect(table).to_contain_text(batch["legacySource"])
                if index == 0:
                    table.get_by_role("button", name="明细", exact=True).first.click()
                    find = page.get_by_label("查找本批记录")
                    find.fill("z-03")
                    expect(table.locator("tr")).to_have_count(1)
                    expect(table).to_contain_text("Z-03")
                    expect(table).to_contain_text("跳过")
                    find.fill("知客样本甲")
                    expect(table).to_contain_text("Z-01")
                    find.fill("2025550172")
                    expect(table).to_contain_text("Z-02")
                    click("返回批次记录", page)
                actions = table.get_by_role("button", name="撤销", exact=True)
                expect(actions).to_have_count(2-index)
                actions.first.click()
                click("确认撤销")
                expect(page.locator("dialog[open]")).to_have_count(0)
                assert call("registry.list") == ledger
            assert not call("workspace.snapshot")["customerCount"]
        assert not errors, errors
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as sources, TemporaryDirectory() as home, sync_playwright() as pw:
        ws = Path(sources) / "customers.wsbackup"
        zhike = Path(sources) / "workspace.sqlite"
        digest = make_ws(ws, PASSPHRASE)
        make_zhike(zhike)
        original = sha256(zhike.read_bytes()).digest()
        inspect_sources(ws, zhike, digest)
        with workspace(home, create=True) as call:
            call("registry.save", row=dict(phone=PHONE, device="独立登记", slot="001"))
            before = call("registry.list")
        browser = pw.chromium.launch(executable_path=which("chromium"))
        desktop(browser.new_context(offline=True, viewport={"width": 1280, "height": 720}), home, ws, zhike, digest)
        browser.close()
        with workspace(home) as call:
            assert call("registry.list") == before
            assert not call("workspace.snapshot")["customerCount"]
        assert sha256(ws.read_bytes()).hexdigest().upper() == digest
        assert sha256(zhike.read_bytes()).digest() == original
        print("Read-only WS and Zhike migration, grants, conflict rollback, replay, independent registry and undo passed.")
