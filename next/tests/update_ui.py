"""Exercise the Windows version screen offline. All update commands end in the page."""
from hashlib import sha256
from io import BytesIO
import shutil
from tempfile import TemporaryDirectory
from zipfile import ZipFile

from playwright.sync_api import expect, sync_playwright
from capture import PASSWORD, workspace
from desktop import connect, shots


MOCK = """release => {
  const local=window.dispatch
  const u=window.updates={calls:[],state:'checking',next:0}
  window.dispatch=async req=>{
    const {action,args,id}=req
    if(!action.startsWith('update.'))return local(req)
    u.calls.push([action,args])
    if(action==='update.check'){
      const ticket='test-'+(++u.next)
      if(u.state==='delay')await new Promise(resolve=>{u.resume=resolve})
      return {id,result:{ticket}}
    }
    if(action==='update.stop')return {id,result:{}}
    if(action==='update.download'){
      u.state='downloading'
      return {id,result:{ticket:args.ticket}}
    }
    if(action!=='update.poll')return {id,error:'Unexpected update command'}
    switch(u.state){
      case 'bad':return {id,error:'测试签名无效'}
      case 'new':case 'current':
        return {id,result:{...release,state:'checked',newer:u.state==='new'}}
      case 'downloading':return {id,result:{state:u.state,bytes:524288}}
      case 'saved':return {id,result:{state:u.state,path:'C:/Downloads/'+release.filename}}
      default:return {id,result:{state:'checking'}}
    }
  }
}"""


def check(context, home):
    page, process, errors = connect(context, home)
    page.set_default_timeout(15000)
    panel = page.locator(".version-check")
    online = panel.locator(".online-version")
    token = online.locator("input[type=password]")
    download = online.get_by_role("button", name="确认下载到本机")
    name = "WS-Nexus-99.0.0-Windows-x64.zip"
    data = BytesIO()
    with ZipFile(data, "w") as package:
        package.writestr("sample.txt", "synthetic")
    digest = sha256(data.getvalue()).hexdigest()

    def click(label, scope=page):
        scope.get_by_role("button", name=label, exact=True).click()

    def start(state, secret="fixture-token"):
        expect(token).to_have_value("")
        expect(download).to_have_count(0)
        page.evaluate("state=>updates.state=state", state)
        token.fill(secret)
        click("检查 GitHub 正式版")
        if state == "new":
            expect(download).to_be_enabled()
            expect(token).to_be_disabled()
            expect(online).to_contain_text(digest)

    def stopped(job):
        page.wait_for_function("""ticket=>updates.calls.some(([op,args])=>
            op==='update.stop' && args.ticket===ticket)""", arg=f"test-{job}")
        expect(token).to_have_value("")
        expect(download).to_have_count(0)

    try:
        page.evaluate(MOCK, dict(version="99.0.0", filename=name, digest=digest, size=1048576))
        click("打开示例工作区")
        click("工作区设置")
        click("版本检查")
        expect(panel).to_contain_text("校验本机文件")
        expect(online).to_have_count(0)
        click("工作区")
        click("退出示例工作区")
        page.locator(".entry input[name=password]").fill(PASSWORD)
        click("解锁并进入")
        click("工作区设置")
        click("版本检查")
        expect(token).to_be_visible()
        assert page.evaluate("updates.calls") == []

        start("bad")
        expect(online.get_by_role("alert")).to_contain_text("测试签名无效")
        stopped(1)
        start("current")
        expect(online).to_contain_text("当前无需升级")
        stopped(2)
        start("checking")
        expect(online).to_contain_text("正在检查")
        expect(download).to_have_count(0)
        click("取消", online)
        stopped(3)
        start("delay")
        click("取消", online)
        page.evaluate("updates.resume()")
        stopped(4)
        start("new")
        click("断开更新源")
        stopped(5)
        start("new", "")
        click("断开更新源")
        stopped(6)
        for job in (7, 8):
            start("new")
            # Inspect the detached field too. A newly mounted empty input alone proves little.
            previous = token.element_handle()
            if job == 7:
                click("工作区")
            else:
                click("取消", page.locator(".desk-preferences > .form-actions"))
                click("工作区设置")
            click("版本检查")
            stopped(job)
            assert previous.evaluate("input=>input.value") == ""
        assert not page.evaluate("updates.calls.some(([op])=>op==='update.download')")

        for job in (9, 10):
            start("new")
            download.click()
            progress = online.get_by_label("下载进度")
            expect(progress).to_have_attribute("value", "524288")
            expect(progress).to_have_attribute("max", "1048576")
            if job == 9:
                click("取消", online)
                stopped(job)
        page.evaluate("updates.state='saved'")
        expect(online).to_contain_text("安装包已通过签名清单和文件校验")
        expect(online).to_contain_text("C:/Downloads/" + name)
        expect(token).to_have_value("")
        expect(download).to_have_count(0)
        calls = page.evaluate("updates.calls")
        checks = [args for op, args in calls if op == "update.check"]
        assert [a["token"] for a in checks] == ["fixture-token"] * 5 + [""] + ["fixture-token"] * 4
        assert all(a["confirmed"] for a in checks)
        assert [a for op, a in calls if op == "update.download"] == [
            dict(confirmed=True, ticket=f"test-{job}", digest=digest, token="fixture-token") for job in (9, 10)]
        assert all(set(a) == {"ticket"} for op, a in calls if op in ("update.poll", "update.stop"))

        panel.get_by_label("更新包（ZIP）").set_input_files(
            dict(name=name, mimeType="application/zip", buffer=data.getvalue()))
        expect(panel.get_by_role("button", name="校验更新包")).to_be_disabled()
        for checksum, result in [("0" * 64, "摘要不一致"), (digest, "摘要一致")]:
            panel.get_by_label("校验清单（SHA256.txt）").set_input_files(
                dict(name="SHA256.txt", mimeType="text/plain", buffer=f"{checksum}  {name}".encode()))
            click("校验更新包")
            expect(panel.locator(":scope > div[role=status] > strong")).to_contain_text(result)
        expect(panel.locator("p code")).to_have_text([digest, digest])
        assert page.evaluate("updates.calls") == calls
        if shots:
            page.screenshot(path=shots / "update.png")
        assert not errors, errors
    finally:
        page.close()
        process.stdin.close()
        process.wait(timeout=10)


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True), sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True, viewport={"width": 1360, "height": 860}), home)
        browser.close()
        print("Offline Windows update review, cancellation, token clearing and local ZIP checks passed.")
