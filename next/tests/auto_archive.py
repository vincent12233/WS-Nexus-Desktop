"""Cross-account filing totals and evidence on an isolated, synthetic workspace."""
import json
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from capture import workspace, PASSWORD
from desktop import connect, shots
from device import grant


def seed(home):
    phone = "0962000010"
    with workspace(home, create=True) as call:
        for code, role in [("", "monitor"), ("A", "assistant"), ("B", "assistant"), ("S", "support")]:
            call("maintenance.account", operation="bind", code=code, role=role, scope="all", binding="测试"+code)
        call("customers.save", phone=phone, name="归档客户")
        for account, years in [("A", "3"), ("B", "5")]:
            call("assistant.authorize", account=account, archive=True)
            rows = [dict(id="Q", phone=phone, direction="回复", body="How long have you been investing?",
                         at="2026-01-02 10:01", archived=True),
                    dict(id="A", phone=phone, direction="来信", body=years+" saal", at="2026-01-02 10:02")]
            if account == "A":
                rows.append(dict(rows[1], id="P", phone="0962000020", body="等待匹配"))
            payload = dict(account=account, generation=1, file="sample.json", content=json.dumps(rows))
            assert call("automation.receive", **payload)["applied"] == 2
            assert call("automation.receive", **payload)["duplicate"]
            assert call("assistant.analyze", account=account)["added"] == 1
            fact, = call("assistant.facts", account=account)["rows"]
            call("assistant.resolve", id=fact["id"], customerId=fact["customerId"], version=fact["version"],
                 result="accept", value=years+" 年", replace=account=="B")
    with workspace(home) as call:
        report = call("automation.filing")
        assert "saal" not in str(report) and phone not in str(report)
        assert [r["account"] for r in report["rows"]] == ["A", "B"]
        assert [r["fields"] for r in report["rows"]] == [1, 1]
        assert [r["waiting"] for r in report["rows"]] == [1, 0]
        totals = report["totals"]
        assert [totals[k] for k in ("messages", "conversations", "waiting", "archived",
                                    "customers", "filed", "fields")] == [5, 3, 1, 2, 1, 1, 1], totals
        call("maintenance.exclude", phone=phone)
        filtered = call("automation.filing")["totals"]
        assert filtered["messages"] == 1 and filtered["customers"] == filtered["fields"] == 0
        call("maintenance.exclude", phone=phone, remove=True)
        call("automation.feed", account="B", generation=1, paused=True)

        folder = Path(home) / "retry"
        folder.mkdir()
        sample = folder / "repair.json"
        sample.write_text("[false]")
        call("automation.feed", account="A", generation=1, folder=str(folder), authorize=True)
        assert call("automation.tick")["failed"] == 1
        scope = dict(account="A", state="失败")
        row, = call("automation.batches", **scope)["rows"]
        plan = call("automation.retryPlan", all=True, **scope)
        # Enabling the archive has already invalidated the original binding revision.
        call("maintenance.account", operation="pause", code="A", role="assistant", revision=1, expect_error="账号已变化")
        for action in ("pause", "resume"):
            call("maintenance.account", operation=action, code="A", role="assistant", revision=grant(call)["revision"])
        sample.write_text(json.dumps([dict(id="new", phone=phone, direction="来信",
                                           at="2026-01-02 10:03", body="补收")]))
        assert call("automation.retryNext", token=plan["token"], index=0, confirm=True)["status"] == "已跳过"
        call("automation.retryPlan", items=[row], expect_error="授权已变化")
        plan = call("automation.retryPlan", all=True, **scope)
        assert call("automation.retryNext", token=plan["token"], index=0, confirm=True)["status"] == "已恢复"


def check(context, home):
    page, process, errors = connect(context, home)
    page.set_default_timeout(18000)
    expect.set_options(timeout=18000)
    report = page.locator(".auto-filing")
    enrich = page.locator("[data-screen=enrich]")

    def click(name, within=page):
        within.get_by_role("button", name=name, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入")
        click("更多模块")
        page.locator("[data-launch=automation]").click()
        click("接收诊断")
        click("多助理归档")
        expect(report.locator("tbody tr")).to_have_count(2)
        expect(report.locator("tbody tr").last).to_contain_text("接收已暂停")
        expect(report.locator("tbody tr").first).to_contain_text("2026-01-02 10:01")
        if shots:
            page.screenshot(path=shots / "auto-archives.png")
        click("审核历史", report.locator("tbody tr").last)
        expect(enrich.get_by_label("筛选助理")).to_have_value("B")
        click("查看", enrich)
        dialog = page.get_by_role("dialog")
        expect(dialog).to_contain_text("5 saal")
        expect(dialog).not_to_contain_text("3 saal")
        page.keyboard.press("Escape")
        page.locator("[data-tab=automation]").click()
        click("归档核对", report.locator("tbody tr").first)
        expect(enrich.get_by_label("归档助理")).to_have_value("A")
        expect(enrich).to_contain_text("尚未找到同号客户")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, sync_playwright() as pw:
        seed(home)
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home)
        browser.close()
    print("Imported archive counts, exclusion, account scope, customer deduplication and review evidence passed.")
