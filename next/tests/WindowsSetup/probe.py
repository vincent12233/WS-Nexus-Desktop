"""Linux only. Run the Windows startup-check JavaScript on a local build's embedded
page via offline Chromium and the real pipe. This does not load WinUI or WebView2.
"""
from pathlib import Path
import json
import re
import shutil
import sys
import tempfile
import time
from playwright.sync_api import sync_playwright

if len(sys.argv) != 2:
    raise SystemExit('用法 python next/tests/WindowsSetup/probe.py 自包含发布目录')
package = Path(sys.argv.pop())
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import desktop
from windows_package import embedded_html

# Reuse the disposable Linux bridge. Require the exact tested UI inside the assembly.
code = (package / 'Nexus.Windows.dll').read_bytes()
# Only the appended license notices can have different checkout line endings.
embedded = embedded_html(code).decode('utf-8')
body, end, notices = embedded.rpartition('</body>')
assert end and body + end + notices.replace('\r\n', '\n') == desktop.html, '内嵌页面与本次构建不符'
desktop.html = embedded
check = (desktop.root / 'Windows/StartupCheck.cs').read_text(encoding='utf-8')
open_demo, rendered, follow = re.findall(r'const string \w+ = """(.+?)""";', check, re.S)

payload = json.loads(re.search(r'await OpenTargetAsync\("""(.+?)"""\)', check).group(1))
host = (desktop.root / 'Windows/Program.cs').read_text(encoding='utf-8')
flush = re.search(r'const string flush = """(.+?)""";', host, re.S).group(1)

# A cold-start notification can be delivered on the first desk.version reply. An
# early request loses the click; a missing request prevents the installer from finishing.
desktop.html = desktop.html.replace('<script>', '''<script>(()=>{
let mounted = false, first = 0
const listen = window.addEventListener.bind(window)
window.addEventListener = (name, ...args) => {
    if (name === 'nexus-activate') mounted = true
    listen(name, ...args)
}
const bridge = window.chrome.webview
const {postMessage, addEventListener} = bridge
window.probe = {actions: []}
bridge.postMessage = req => {
    if (req === 'nexus-drafts-queued') {
        window.probe.actions.push(req)
        return
    }
    window.probe.actions.push(req.action)
    if (req.action === 'workspace.draft') window.probe.draft = req.id
    if (req.action === 'desk.version' && !first) {
        first = req.id
        window.probe.mounted = mounted
    }
    postMessage(req)
}
bridge.addEventListener = (name, receive) => addEventListener(name, event => {
    if (first && event.data.id === first) window.probe.ready = !!event.data.result
    if (event.data.id === window.probe.draft) window.probe.saved = !!event.data.result && !event.data.result.draftConflict
    receive(event)
})
})()</script><script>''', 1)

with tempfile.TemporaryDirectory() as tmp, sync_playwright() as playwright:
    browser = playwright.chromium.launch(executable_path=shutil.which('chromium'))
    context = browser.new_context(offline=True)
    page, process, errors = desktop.connect(context, tmp)
    try:
        end = time.monotonic() + 45
        def wait(step):
            while not page.evaluate(step):
                if errors or time.monotonic() > end:
                    raise AssertionError((page.evaluate('window.probe'), errors))
                page.wait_for_timeout(150)
        wait(open_demo)
        wait('window.probe.ready !== undefined')
        wait(rendered)
        page.evaluate("detail => window.dispatchEvent(new CustomEvent('nexus-activate',{detail}))", payload)
        wait(follow)
        wait(rendered)
        page.locator('[data-tab=chat]').click()
        composer = page.locator('.compose textarea')
        composer.fill("合成退出草稿")
        page.evaluate(flush)
        wait('window.probe.saved')
        probe = page.evaluate('window.probe')
        actions = probe['actions']
        assert actions[:2] == ['session.status', 'session.demo'], actions
        assert probe['mounted'] and probe['ready'], probe
        assert actions.index('desk.alerts') < actions.index('desk.version'), actions
        assert actions.index('workspace.draft') < actions.index('nexus-drafts-queued'), actions

        # Relaunching from the tray can deliver an old notification. A locked renderer
        # must stay on the password prompt and still acknowledge native shutdown.
        page.keyboard.press("Control+l")
        page.locator('.entry input[name=password]').wait_for()
        page.evaluate("detail => window.dispatchEvent(new CustomEvent('nexus-activate',{detail}))", payload)
        page.evaluate(flush)
        assert page.locator('.entry input[name=password]').input_value() == ''
        assert page.locator('[data-screen=chat]').count() == 0
        actions = page.evaluate('window.probe.actions')
        assert actions[actions.index('session.lock'):] == ['session.lock', 'nexus-drafts-queued'], actions
        assert not errors, errors
        print('示例自检、通知就绪、到期提醒定位和返回、退出前草稿排队通过。仍需在 Windows 验收原生窗口和 WebView2。')
    finally:
        browser.close()
        process.stdin.close()
        process.wait(timeout=10)
