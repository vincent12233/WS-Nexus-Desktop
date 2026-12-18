"""Read-only verification against temporary encrypted copies. Set PREVIOUS_BRIDGE for a real v1–12 upgrade."""
from hashlib import sha256
from pathlib import Path
from tempfile import TemporaryDirectory
from time import monotonic, sleep
from uuid import uuid4
import json
import os
import shutil
import sys

from playwright.sync_api import expect, sync_playwright
import capture
from capture import workspace, group_chat
from desktop import connect, shots

if not sys.platform.startswith("linux"):
    raise SystemExit("Requires Linux HOME/XDG isolation.")
old = os.environ.get("PREVIOUS_BRIDGE")
expect.set_options(timeout=20000)


def seed(home):
    current = capture.bridge
    if old:
        capture.bridge = Path(old).resolve(strict=True)
    try:
        with workspace(home, create=True) as call:
            if old:
                try:
                    call("workspace.save", account="A", name="临时客户", phone="0912001122")
                except AssertionError as exc:
                    assert "私聊只能关联已有客户" in str(exc), exc
                    group_chat(call, "临时客户", "0912001122")
            else:
                group_chat(call, "临时客户", "0912001122")
            plan = call("registry.preview", rows=[dict(phone="0912001122", device="测试手机", slot="001")])
            call("registry.import", **plan)
    finally:
        capture.bridge = current


def fingerprint(path):
    return (sha256(path.read_bytes()).hexdigest().upper(), path.stat().st_mtime_ns)


def verify(call, **request):
    result = call("maintenance.verifyBackup", **request)
    ticket = result["ticket"]
    # The live workspace must remain usable while the separate reader is running.
    assert call("registry.list")["total"] == 1
    deadline = monotonic() + 25
    while "ticket" in result:
        assert result["ticket"] == ticket and monotonic() < deadline
        sleep(.08)
        result = call("maintenance.verifyBackup", ticket=ticket)
    call("maintenance.verifyBackup", ticket=ticket, expect_error="已结束")
    assert set(result) == {"version", "stamp", "digest"} and result["stamp"]
    return result


def rejected(call, message, **args):
    try:
        verify(call, **args)
    except AssertionError as err:
        assert message in str(err), err
        return
    raise AssertionError("Accepted an invalid copy")


def check(home):
    root = Path(home) / "WSNexus-Next"
    with workspace(home) as call:
        registry = call("registry.list")
        manual = call("maintenance.backup")["id"]
        call("maintenance.schedule", minutes=15, copies=2)
        auto = call("maintenance.tick")["id"]
        path, = root.rglob(auto + ".wsbackup")
        index = call("maintenance.backups")
        snap = call("workspace.snapshot")
        live = root / "workspace.db"
        digests = {f: fingerprint(f) for f in [live, *root.rglob("*.wsbackup")]}
        for item in index["rows"]:
            result = verify(call, id=item["id"])
            assert result["digest"] == item["digest"]
            assert result["version"] == 13
        call("maintenance.verifyBackup", original="../workspace.db", expect_error="副本已变化")
        call("maintenance.verifyBackup", id=auto, original="both", expect_error="一份")
        call("maintenance.verifyBackup", expect_error="一份")
        call("maintenance.verifyBackup", id=auto[:-1]+"_", expect_error="不存在")
        for extension in ["-wal", "-shm", "-journal"]:
            sidecar = Path(str(path) + extension)
            sidecar.write_bytes(b"test")
            rejected(call, "附加日志", id=auto)
            assert sidecar.read_bytes() == b"test"
            sidecar.unlink()
        # A current copy renamed as an upgrade file must not pass. A symlink must not be listed.
        fake = root / ("workspace.db.v2-" + uuid4().hex + ".db")
        link = root / ("workspace.db.v1-" + uuid4().hex + ".db")
        link.symlink_to(live)
        shutil.copyfile(path, fake)
        report = call("maintenance.upgradeReport")
        assert len(report["副本清单"]) == (2 if old else 1)
        assert home not in json.dumps(report, ensure_ascii=False)
        row, = [r for r in report["副本清单"] if fake.stem.endswith(r["文件尾号"])]
        rejected(call, "版本不符", original=row["标识"])
        fake.write_bytes(b"truncated")
        rejected(call, "副本已变化", original=row["标识"])
        damaged, = [r for r in call("maintenance.upgradeReport")["副本清单"] if fake.stem.endswith(r["文件尾号"])]
        rejected(call, "文件已损坏", original=damaged["标识"])
        fake.unlink()
        link.unlink()
        original = call("maintenance.upgradeReport")["副本清单"]
        if old:
            row, = original
            copy, = root.glob("workspace.db.v*-*.db")
            digests[copy] = fingerprint(copy)
            checked = verify(call, original=row["标识"])
            assert checked["version"] == row["版本"] and checked["digest"] == digests[copy][0]
            if checked["version"] >= 2:
                # Another workspace with the same test password still cannot pass the ownership check.
                with TemporaryDirectory() as other:
                    seed(other)
                    foreign = root / ("workspace.db.v%d-%s.db" % (row["版本"], uuid4().hex))
                    shutil.copyfile(Path(other)/"WSNexus-Next"/"workspace.db", foreign)
                    alien, = [r for r in call("maintenance.upgradeReport")["副本清单"] if foreign.stem.endswith(r["文件尾号"])]
                    rejected(call, "来源与当前工作区不符", original=alien["标识"])
                    foreign.unlink()
            print("Verified previous v%d copy" % checked["version"])
        assert call("registry.list") == registry and call("workspace.snapshot") == snap
        assert index == call("maintenance.backups")
        assert all(fingerprint(f) == stamp for f, stamp in digests.items())
        assert not any(root.rglob("*.part"))
        path.write_bytes(path.read_bytes()[:-2])
        rejected(call, "摘要不一致", id=auto)
        assert call("maintenance.preview", id=manual)["after"]["registry"] == 1
        ticket = call("maintenance.verifyBackup", id=manual)
        call("session.lock")
    with workspace(home) as call:
        call("maintenance.verifyBackup", **ticket, expect_error="已结束")
        assert call("registry.list") == registry and call("workspace.snapshot") == snap


def ui(ctx, home):
    page, process, errors = connect(ctx, home)
    page.set_default_timeout(20000)
    click = lambda scope, name: scope.get_by_role("button", name=name, exact=True).click()
    dialog = page.get_by_role("dialog", name="只读校验")
    try:
        page.locator("[name=password]").fill(capture.PASSWORD)
        click(page, "解锁并进入")
        expect(page.locator(".metrics strong").first).to_have_text("1")
        page.keyboard.press("Control+b")
        rows = page.locator(".mt tbody tr")
        click(rows.filter(has_text="自动快照"), "仅校验")
        expect(dialog.get_by_role("alert")).to_contain_text("摘要不一致")
        click(dialog, "返回")
        click(rows.filter(has_text="手动快照"), "仅校验")
        expect(dialog).to_contain_text("完整性校验通过")
        expect(dialog).to_contain_text("工作区编号一致")
        expect(dialog.get_by_role("textbox")).to_have_count(0)
        with page.expect_download() as download:
            click(dialog, "保存校验结果")
        content = download.value.path().read_text()
        assert not any(text in content for text in ("临时客户", "0912001122", home, capture.PASSWORD))
        assert len(json.loads(content)["SHA256"]) == 64
        page.set_viewport_size(dict(width=390, height=820))
        assert dialog.evaluate("el=>el.scrollWidth<=el.clientWidth")
        if shots:
            page.screenshot(path=shots/"copy-check.png")
        click(dialog, "返回")
        page.set_viewport_size(dict(width=1280, height=800))
        click(page, "健康与档案")
        click(page, "查看升级前副本")
        summary = page.get_by_role("dialog", name="资料库升级记录")
        if old:
            click(summary, "仅校验")
            expect(dialog).to_contain_text("完整性校验通过")
            expect(dialog).to_contain_text("没有独立摘要")
            first = dialog.locator(".mt-verified strong").inner_text().endswith(" v1")
            expect(dialog).to_contain_text("无法确认归属" if first else "工作区编号一致")
            click(dialog, "返回")
            expect(summary).to_be_visible()
        else:
            expect(summary).to_contain_text("没有找到旧版副本")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=15)


if __name__ == "__main__":
    with TemporaryDirectory(prefix="副本校验 #") as home:
        seed(home)
        check(home)
        with sync_playwright() as browser:
            chromium = browser.chromium.launch(executable_path=shutil.which("chromium"))
            ui(chromium.new_context(offline=True, viewport=dict(width=1280, height=800)), home)
            chromium.close()
    print("Encrypted backup checks, rejection paths, stale tickets, no mutation and desktop UI passed.")
