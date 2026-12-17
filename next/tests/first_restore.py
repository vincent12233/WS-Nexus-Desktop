"""Only disposable local homes. Test a new installation with either encrypted backup format."""
import hashlib
import shutil
from pathlib import Path
from tempfile import TemporaryDirectory
from playwright.sync_api import sync_playwright, expect
from rotation import Window
from capture import group_chat
from desktop import connect, shots

NEW = "new-synthetic-password"
PACKAGE = "synthetic-transfer-password"
OLD = "temporary-rotation-check"
expect.set_options(timeout=22000)


def click(scope, title):
    scope.get_by_role("button", name=title, exact=True).click()


def source(ctx, home):
    original = Window(home, create=True)
    try:
        phone = "0968884411"
        group_chat(original.call, name="迁移演练", phone=phone, account="A")
        batch = original.call("registry.preview", rows=[dict(phone=phone, device="设备甲", slot="007")])
        original.call("registry.import", **batch)
        origin = original.call("maintenance.backups")["origin"]
    finally:
        original.close()
    page, process, errors = connect(ctx, home)
    page.set_default_timeout(25000)
    try:
        page.locator('[name=password]').fill(OLD)
        click(page, "解锁并进入")
        expect(page.locator(".metrics strong").first).to_have_text("1")
        page.keyboard.press("Control+b")
        click(page, "立即备份")
        expect(page.locator(".mt tbody")).to_contain_text("手动快照")
        click(page, "导出换机包")
        for control in page.locator("dialog input[type=password]").all():
            control.fill(PACKAGE)
        with page.expect_download() as output:
            click(page, "生成并另存")
        package=Path(home) / "换机包.json"
        output.value.save_as(package)
        digest=page.get_by_label("换机包 SHA-256").input_value()
        assert len(digest)==64 and not errors, errors
        return origin,next(Path(home).rglob("*.wsbackup")),package,digest
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=20)


def recover(ctx, home, backup, password, digest=""):
    path=Path(home)/"WSNexus-Next"/"workspace.db"
    page, process, errors=connect(ctx,home)
    page.set_default_timeout(25000)
    def load(key, expected):
        page.get_by_label("备份文件").set_input_files(backup)
        if digest:
            page.get_by_label("来源 SHA-256").fill(expected)
        page.locator("[name=password]").fill(key)
        click(page,"校验与预览")
    try:
        click(page, "从备份创建")
        load(OLD if digest else NEW, "0"*64)
        expect(page.get_by_role("alert")).to_contain_text("摘要" if digest else "密码")
        assert not path.exists() and not list(path.parent.glob("*.part"))
        load(password,digest)
        expect(page.locator(".mt-compare")).to_contain_text("手机号登记1")
        expect(page.locator(".mt-compare")).to_contain_text("客户1")
        assert not path.exists()
        click(page,"返回")
        expect(page.get_by_role("button",name="创建并进入")).to_be_visible()
        assert not path.exists() and not list(path.parent.glob("*.part"))
        click(page,"从备份创建")
        load(password,digest)
        expect(page.get_by_label("新资料库密码")).to_be_visible()
        if shots and not digest:
            page.screenshot(path=shots/"first-restore.png")
        page.get_by_label("新资料库密码").fill(NEW)
        page.get_by_label("确认新密码").fill(NEW)
        click(page,"确认创建新库")
        expect(page.locator(".entry")).to_contain_text("已从备份创建新库")
        assert path.is_file() and not list(path.parent.glob("*.part"))
        page.locator("[name=password]").fill(OLD)
        click(page,"解锁并进入")
        expect(page.get_by_role("alert")).to_contain_text("密码")
        page.locator("[name=password]").fill(NEW)
        click(page,"解锁并进入")
        expect(page.locator(".metrics strong").first).to_have_text("1")
        page.locator("[data-tab=phone]").click()
        expect(page.locator(".ledger tbody")).to_contain_text("007")
        assert not errors,errors
    except Exception:
        print(page.locator("body").inner_text()[-400:],errors)
        raise
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=20)


if __name__=="__main__":
    with TemporaryDirectory() as old, sync_playwright() as pw:
        browser=pw.chromium.launch(executable_path=shutil.which("chromium"))
        ctx=browser.new_context(offline=True,viewport={"width":1280,"height":840})
        origin,snapshot,package,digest=source(ctx,old)
        for file,key,sha in [(snapshot,OLD,""),(package,PACKAGE,digest)]:
            original=hashlib.sha256(file.read_bytes()).digest()
            with TemporaryDirectory() as home:
                recover(ctx,home,file,key,sha)
                assert hashlib.sha256(file.read_bytes()).digest()==original
                page,process,errors=connect(ctx,home)
                try:
                    page.set_default_timeout(20000)
                    page.locator('[name=password]').fill(NEW)
                    click(page,'解锁并进入')
                    expect(page.locator(".metrics strong").first).to_have_text("1")
                    page.keyboard.press("Control+b")
                    expect(page.locator(".mt .module-side code")).to_be_visible()
                    assert page.locator(".mt .module-side code").inner_text()!=origin
                    expect(page.get_by_role("combobox",name="间隔",exact=True)).to_have_value("0")
                    assert not errors,errors
                finally:
                    page.close()
                    process.stdin.close()
                    process.wait(timeout=20)
        browser.close()
        print("Both first-run restores passed, including rejection, cancel, new password, independent phone, restart and origin.")
