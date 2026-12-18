"""Check a single group and recover a dropped event stream on a synthetic local peer."""
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots
from group_recheck import peer
from group_sync import FIRST, SECOND, OPAQUE, SELF


def check(context, home, server):
    with workspace(home, create=True) as call:
        call("maintenance.account", operation="bind", role="monitor", scope="all", code="",
             binding="模拟监控号", transport="waha")
        call("groups.save", generation=1, name="暂停监测群", externalId="local-group", watched=False)
    page, proc, errors = connect(context, home)
    page.set_default_timeout(30000)
    dialog = page.locator("dialog[open]")
    groups = page.locator(".grp:visible")
    panel = groups.locator(".grp-main")
    check_button = panel.get_by_role("button", name="补核本群名册", exact=True)
    status = panel.locator(".grp-recheck")
    issues = dialog.get_by_role("region", name="待核名册")

    def press(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    def select(key):
        groups.locator(".grp-links button").filter(has_text=key).click()
        expect(panel).to_contain_text(key)

    try:
        page.locator("input[name=password]").fill(PASSWORD)
        press("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        expect(check_button).to_have_count(0)
        press("同步群组", groups)
        dialog.get_by_label("本机端口").fill(str(server.server_port))
        dialog.get_by_label("会话名称").fill("watch")
        dialog.locator("input[name=secret]").fill("synthetic")
        dialog.get_by_label("我同意核对").check()
        press("核对身份")
        expect(dialog).to_contain_text(SELF)
        dialog.get_by_label("同步范围").select_option("members")
        dialog.get_by_label("同步频率").select_option("15")
        dialog.get_by_label("我同意在工作区").check()
        dialog.get_by_label("我同意实时监测").check()
        dialog.get_by_label("查询并补齐成员姓名和头像").uncheck()
        dialog.get_by_label("我已核实").check()
        dialog.get_by_label("我允许读取").check()
        press("开始同步")
        expect(dialog).to_contain_text("等待下一轮")
        stream = server.peers.get(timeout=15)
        expect(issues).to_contain_text("WAHA 不提供名册完整性标记")
        expect(issues).to_contain_text(FIRST)
        press("查看群组", issues.locator(".grp-line").filter(has_text=SECOND))
        expect(panel).to_contain_text(SECOND)
        select("暂停监测群")
        expect(check_button).to_have_count(0)

        select(FIRST)
        expect(check_button).to_be_enabled()
        expect(groups.locator(".module-subtitle")).to_contain_text("后台同步")
        panel.get_by_label("全选本页").check()
        expect(check_button).to_be_disabled()
        panel.get_by_label("全选本页").uncheck()
        expect(check_button).to_be_enabled()
        server.requests.clear()
        server.rosters[FIRST] = [dict(id="12025550131@c.us", role="participant"), OPAQUE]
        server.block = True
        check_button.click()
        expect(check_button).to_be_disabled()
        assert server.started.wait(10)
        select(SECOND)
        expect(status).not_to_contain_text("新建客户 1 位")
        server.release.set()
        server.block = False
        select(FIRST)
        expect(status).to_contain_text("新建客户 1 位")
        expect(status).to_contain_text("待核对 1 项")
        expect(status).to_contain_text("完整性未确认")
        expect(panel.locator(".grp-facts")).to_contain_text("在群 2")
        assert [p for p in server.requests if "/groups" in p] == [f"/api/watch/groups/{FIRST}/participants/v2"]
        if shots:
            page.screenshot(path=shots / "group-roster.png")

        server.fail = FIRST
        check_button.click()
        expect(status.get_by_role("alert")).to_be_visible()
        press("同步群组", groups)
        failed = issues.locator(".grp-line").filter(has_text=FIRST)
        expect(failed).to_contain_text("读取失败")
        press("查看群组", failed)
        expect(panel).to_contain_text(FIRST)
        server.fail = ""
        check_button.click()
        expect(status).to_contain_text("名册无变化")
        select(SECOND)
        expect(status).not_to_contain_text("名册无变化")

        # Locking cancels a manual request without disconnecting the authorized monitor.
        server.started.clear()
        server.release.clear()
        server.rosters[SECOND] = [dict(id="12025550132@c.us", role="participant")]
        server.block = True
        check_button.click()
        assert server.started.wait(10)
        page.keyboard.press("Control+l")
        password = page.locator("input[name=password]")
        expect(password).to_be_visible()
        server.release.set()
        server.block = False
        assert not stream.closed.is_set()
        password.fill(PASSWORD)
        press("解锁并进入", page)
        page.locator("nav [data-page=groups]").click()
        select(SECOND)
        expect(status).to_contain_text("已取消本次单群补核")
        expect(panel.locator(".grp-facts")).to_contain_text("在群 1")

        stream.drop()
        server.peers.get(timeout=30)
        press("同步群组", groups)
        expect(dialog).to_contain_text("重连后已复核 1 轮")
        expect(issues).to_contain_text("读取失败 0 群")
        page.set_viewport_size({"width": 390, "height": 800})
        assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
        if shots:
            page.screenshot(path=shots / "group-reconnected.png")
        press("停止同步")
        press("返回群目录")
        expect(check_button).to_have_count(0)
        assert not errors, errors
    finally:
        server.release.set()
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)


if __name__ == "__main__":
    expect.set_options(timeout=30000)
    with peer() as server, TemporaryDirectory() as home, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1280, "height": 800}), home, server)
        browser.close()
    print("Single roster, group identity, busy state, retry and reconnect summary passed.")
