"""Run the actual WebView2 profile probe against offline synthetic DOM fixtures."""
from pathlib import Path
from shutil import which

from playwright.sync_api import sync_playwright


def check(page):
    source = (Path(__file__).parents[1] / "Windows" / "WebChatPolicy.cs").read_text()
    script = source.split('const string VisibleOwner = """', 1)[1].split('"""', 1)[0]
    base = '<div id="pane-side">+12025550120</div><div id="main"><header>+12025550122</header></div>'
    field = '<div><div>Phone number</div><div>+1 (202) 555-0123</div></div>'
    profile = '<div data-testid="profile-drawer"><header>Profile</header>' + field + '</div>'

    def read(markup):
        page.set_content(base + markup)
        return page.evaluate(script)

    assert read(profile) == "+12025550123"
    assert read(profile.replace("Profile", "个人资料").replace("Phone number", "手机号")) == "+12025550123"
    for markup in ("", profile.replace("Profile", "Contact info"), profile.replace("Phone number", "About"),
                   profile.replace("+1 ", ""), profile.replace("555-0123", "555-0123@lid"),
                   '<div hidden>' + profile + '</div>', '<div id="main">' + profile + '</div>',
                   '<div data-testid="contact-info-drawer">' + profile + '</div>',
                   '<div data-testid="qrcode"></div>' + profile,
                   profile.replace(field, field + field.replace("0123", "0144")),
                   profile.replace(field, '<div contenteditable="true">' + field + '</div>')):
        assert read(markup) == "", markup
    page.context.set_offline(True)
    assert read(profile) == ""


if __name__ == "__main__":
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=which("chromium"), args=["--no-sandbox"])
        check(browser.new_page())
        browser.close()
    print("Visible self-profile, ambiguous numbers, contacts, hidden pages and QR isolation passed.")
