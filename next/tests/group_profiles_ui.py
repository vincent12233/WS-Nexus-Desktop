"""Offline monitor consent, lazy local member portraits and a CSV with no image data."""
import csv
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots
from device import jid
from group_profiles import ProfileService
from group_recheck import peer
from group_sync import FIRST, SECOND, PIXEL


def check(context, home, server):
    server.RequestHandlerClass = ProfileService
    server.member = "+12025550147"
    server.lookups = []
    saved = "+12025550148"
    server.rosters[FIRST] = [dict(id=jid(saved), role="participant", pushName="群内昵称")]
    server.rosters[SECOND] = [dict(id=jid(server.member), role="participant")]
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", role="monitor", scope="all", code="",
             binding="模拟监控", transport="waha")
        call("groups.save", generation=1, name="同名班", externalId=FIRST, channel="原群渠道")
        call("customers.save", name="已有姓名", phone=saved, photo=PIXEL, channel="手工登记")

    page, proc, errors = connect(context, home, secure=True)
    page.set_default_timeout(20000)
    dialog = page.locator("dialog[open]")
    groups = page.locator(".grp:visible")

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        click("同步群组", groups)
        dialog.get_by_label("本机端口").fill(str(server.server_port))
        dialog.get_by_label("会话名称").fill("watch")
        dialog.locator("input[name=secret]").fill("synthetic")
        dialog.get_by_label("我同意核对").check()
        click("核对身份")
        scope = dialog.get_by_label("同步范围")
        expect(scope).to_be_visible()
        profile = dialog.get_by_label("查询并补齐成员姓名和头像")
        default = dialog.get_by_label("默认建档渠道")
        expect(profile).to_have_count(0)
        expect(default).to_have_count(0)
        scope.select_option("members")
        expect(profile).to_be_checked()
        consent = dialog.get_by_label("我已核实")
        roster = dialog.get_by_label("我允许读取")
        consent.check()
        roster.check()
        profile.uncheck()
        expect(consent).not_to_be_checked()
        expect(roster).not_to_be_checked()
        profile.check()
        consent.check()
        roster.check()
        default.fill("  公开课  ")
        expect(consent).not_to_be_checked()
        expect(roster).not_to_be_checked()
        expect(dialog.get_by_role("button", name="开始同步")).to_be_disabled()
        consent.check()
        roster.check()
        assert not server.lookups
        if shots:
            page.screenshot(path=shots / "group-profile-consent.png")
        click("开始同步")
        expect(dialog).to_contain_text("本轮同步完成")
        result = dialog.get_by_role("region", name="客户资料更新")
        expect(result).to_contain_text("「公开课」")
        expect(result).to_contain_text("补齐姓名 1 位")
        expect(result).to_contain_text("补齐头像 1 位")
        click("返回群目录")
        for group, name, channel in [(FIRST, "已有姓名", "手工登记"), (SECOND, "服务昵称", "公开课")]:
            groups.locator(".grp-links button").filter(has_text=group).click()
            member = groups.locator(".grp-member").filter(has_text=name)
            expect(member.locator("img.avatar")).to_be_visible()
            expect(groups.locator(".grp-channel")).to_have_text(channel)
            if group == FIRST:
                expect(member).to_contain_text("群内昵称")
            if shots:
                page.screenshot(path=shots / ("group-profile-" + group + ".png"))
            with page.expect_download() as export:
                click("导出筛选结果", groups)
            with export.value.path().open(encoding="utf-8-sig") as stream:
                row, = csv.DictReader(stream)
            assert (row["群标识"], row["客户姓名"], row["建档渠道"], row["已存头像"]) == (group, name, channel, "是")
            assert "data:image" not in str(row)
        assert server.lookups == ["/api/contacts", "/api/contacts/profile-picture"]
        assert not errors, errors
    except Exception:
        print(errors, page.locator("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with peer() as server, TemporaryDirectory() as home, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1440, "height": 900}), home, server)
        browser.close()
    print("Monitor consent, profile progress, local portraits, channel precedence and export passed.")
