"""Exercise cross-page directory retry on synthetic encrypted data and the desktop pipe."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from playwright.sync_api import expect, sync_playwright
from desktop import bridge, connect, shots

PASSWORD = "disposable-queue-only"


def fixture(home, inspect=False):
    env = {**os.environ, "HOME": home, "XDG_DATA_HOME": home}
    proc = subprocess.Popen(["dotnet", str(bridge)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            encoding="utf8", cwd=home, env=env)
    session = None

    def call(action, **args):
        print(json.dumps(dict(id=1, action=action, session=session, args=args)), file=proc.stdin, flush=True)
        result = json.loads(proc.stdout.readline())
        assert "error" not in result, result
        return result["result"]

    try:
        op = "session.unlock" if inspect else "session.create"
        session = call(op, password=PASSWORD)["session"]
        if inspect:
            assert call("automation.batches", account="", state="失败")["total"] == 2
            assert call("automation.batches", account="", state="已恢复")["total"] == 52
            assert call("automation.batches", account="", state="已处理")["total"] == 52
            health = call("maintenance.health")
            assert health["integrity"] and health["summary"]["events"] == 52, health
            assert health["summary"]["customers"] == 52, health
            return
        folder = Path(home) / "local"
        folder.mkdir()
        for index in range(53):
            (folder / f"{index:03}.json").write_text("[null]" + " " * index)
        call("maintenance.account", operation="bind", code="", role="monitor", binding="本机测试", scope="all")
        call("automation.feed", account="", generation=1, folder=str(folder), authorize=True)
        for _ in range(14):
            call("automation.tick")
        call("automation.config", background=False)
        call("automation.receive", account="", generation=1, file="manual.json", content="[")
        assert call("automation.status")["failed"] == 54
        for index in range(53):
            if index == 1:
                continue
            content = [dict(type="群目录", group=f"G{index}", title=f"演示群{index}", at="2025-02-01 08:00"),
                       dict(type="进群", group=f"G{index}", id=f"E{index}",
                            phone=f"0980000{index:03}", at="2025-02-01 08:05")]
            (folder / f"{index:03}.json").write_text(json.dumps(content))
    finally:
        proc.stdin.close()
        proc.wait(timeout=10)


def check(ctx, home):
    fixture(home)
    page, proc, errors = connect(ctx, home)
    page.set_default_timeout(16000)
    expect.set_options(timeout=16000)

    def click(name):
        page.get_by_role("button", name=name, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入")
        click("更多模块")
        page.locator('[data-launch="automation"]').click()
        page.locator(".automation .module-tabs button").filter(has_text="处理批次").click()
        page.get_by_label("批次账号").select_option("")
        page.get_by_label("批次状态").select_option("失败")
        expect(page.locator(".queue-bar")).to_contain_text("54 项失败")
        expect(page.locator(".automation tbody tr").filter(has_text="manual.json")).to_contain_text("重新选择文件")
        page.get_by_label("选择批次 53", exact=True).check()
        click("下一页")
        page.get_by_label("选择批次 1", exact=True).check()
        click("重试所选 2 项")
        dialog = page.get_by_role("dialog")
        expect(dialog).to_contain_text("000.json")
        expect(dialog).to_contain_text("052.json")
        click("开始重试 2 项")
        expect(dialog).to_contain_text("已恢复 2")
        click("关闭清单")
        expect(page.locator(".queue-bar")).to_contain_text("52 项失败")
        click("重试筛选内全部目录")
        expect(dialog).to_contain_text("手选 1")
        expect(dialog).to_contain_text("可重试 51 项")
        if shots:
            page.screenshot(path=shots / "retry-plan.png")
        # Click the real pause control at a deterministic progress boundary, even on fast disks.
        dialog.evaluate("""root => {
            const watcher = new MutationObserver(() => {
                const button = root.querySelector('.form-actions button')
                if (root.querySelector('progress').value >= 4 && button?.textContent === '当前项完成后暂停') {
                    watcher.disconnect()
                    button.click()
                }
            })
            watcher.observe(root, {subtree:true, childList:true, characterData:true})
        }""")
        click("开始重试 51 项")
        expect(dialog).to_contain_text("已暂停")
        click("继续重试")
        expect(dialog).to_contain_text("已完成 51 / 51", timeout=45000)
        expect(dialog).to_contain_text("已恢复 50")
        expect(dialog).to_contain_text("仍失败 1")
        dialog.get_by_role("button", name="下一页").click()
        expect(dialog.locator("tbody")).to_contain_text("001.json")
        expect(dialog.locator("tbody")).to_contain_text("仍失败")
        if shots:
            page.screenshot(path=shots / "retry-report.png")
        click("关闭清单")
        expect(page.locator(".queue-bar")).to_contain_text("2 项失败")
        expect(page.locator(".automation tbody tr")).to_have_count(2)
        click("重新选择文件")
        expect(dialog).to_contain_text("manual.json")
        click("取消")
        assert not errors, errors
    except Exception:
        print(page.locator("body").inner_text()[-650:], errors)
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)
    fixture(home, True)
    assert not (Path(home) / "WSNexus-Next/workspace.db").read_bytes().startswith(b"SQLite format 3")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1360, "height": 880}), tmp)
        browser.close()
        print("SQLCipher desktop queue, manual isolation, cross-page selection and restart passed")
