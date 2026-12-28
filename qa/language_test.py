"""Photo Relay v2.2 bilingual desktop and phone tests, using an isolated Windows QA receiver.

    python -B qa/language_test.py --browser [--exe PATH] [--screenshots NEW_DIR]

Run alone on loopback port 41784. Requires Pillow. Browser tests use Playwright
and an isolated, headless Chrome or Edge profile. All data is synthetic.
"""
import argparse
import os
import re
import tempfile
from pathlib import Path

from v2_test import EXE, HERE, Lab, NOTE, ORIGIN, PHOTO


def desktop(exe):
    with tempfile.TemporaryDirectory(prefix="lang-desktop-", dir=HERE) as tmp:
        root = Path(tmp).resolve()
        lab = Lab(root, exe)
        pref = root / "ui-language.txt"

        def check(english, waiting=False):
            snap = lab.cli("--snapshot")
            assert not snap["everShown"] and not snap["visible"], snap
            assert snap["title"] == ("Photo Relay" if english else "拍给电脑")
            required = {"中文", "Copy link", "Open annotations", "Open photos",
                        "Refresh", "Reset pairing", "Temporary IP",
                        "Cancel request" if waiting else "Pause inbox"} if english else {
                        "English", "复制链接", "打开标注文件夹", "打开照片文件夹",
                        "刷新网络", "重置配对", "临时 IP 入口",
                        "取消本次等待" if waiting else "暂停主动接收"}
            assert required == set(snap["buttons"]), snap

        pref.write_text("zh-CN", encoding="utf-8")
        for restart in (False, True):
            with lab.start("--resident") as app:
                try:
                    lab.ready(app)
                    check(restart)
                    if not restart:
                        request = lab.wait(45)
                        draft = lab.draft(request)
                        check(False, waiting=True)
                        for english in (True, False, True):
                            assert lab.cli("--toggle-language-test")["status"] == "ok"
                            check(english, waiting=True)
                            assert lab.state("wait")["ticket"] == request
                            assert pref.read_text(encoding="utf-8") == ("en" if english else "zh-CN")
                        lab.waiting()
                        receipt = lab.finish(request, draft, NOTE)
                        lab.verify(receipt, PHOTO, NOTE)
                        check(True)
                    else:
                        lab.cli("--toggle-language-test")
                        check(False)
                        assert pref.read_text(encoding="utf-8") == "zh-CN"
                finally:
                    if app.poll() is None:
                        lab.cli("--stop-test")
                        app.wait(timeout=10)
                    if lab.waiter is not None and lab.waiter.poll() is None:
                        lab.waiter.kill()
                        lab.waiter.wait(timeout=5)
        print("PASS desktop language controls, persistence and uninterrupted live draft", flush=True)


def api(lab):
    ticket = lab.state()["ticket"]
    for error in [lab.http("state", session=False, expect=403),
                  lab.http("draft", ticket, b"not a jpeg", expect=422),
                  lab.http("photo", None, PHOTO, expect=409)]:
        assert error["ok"] is False
        assert re.search("[\u4e00-\u9fff]", error["message"])
        assert re.search("[A-Za-z]", error["messageEn"])
    assert not lab.files() and not lab.inbox()
    print("PASS bilingual errors, no files committed", flush=True)


def layout(page):
    """Ignore intentional, scrollable overflow inside the chip list."""
    issues = page.evaluate("""() => {
        const root = document.documentElement, issues = [];
        if (root.scrollWidth > root.clientWidth + 1) issues.push('page');
        for (const el of document.querySelectorAll('button, #status, #title, #result, #editState')) {
            if (el.closest('#markList') || !el.getClientRects().length) continue;
            const box = el.getBoundingClientRect();
            if (box.left < -1 || box.right > root.clientWidth + 1 ||
                el.scrollWidth > el.clientWidth + 2 || el.scrollHeight > el.clientHeight + 2)
                issues.push([el.id || el.outerHTML.slice(0, 80), el.scrollWidth, el.clientWidth]);
        }
        return issues;
    }""")
    assert not issues, (page.viewport_size, issues)


def scenario(lab, browser, locale, width, waiting, screenshots):
    from playwright.sync_api import expect

    page = browser.new_page(viewport={"width": width, "height": 760}, locale=locale,
                            is_mobile=True, has_touch=True, service_workers="block")
    page.set_default_timeout(8000)
    page.route("**/*", lambda route: route.continue_()
               if route.request.url.startswith(ORIGIN + "/") else route.abort())
    errors = []
    page.on("pageerror", lambda err: errors.append(str(err)))
    el = page.locator
    toggle = el("#language")

    def check(chinese, stage):
        expect(toggle).to_be_visible()
        expect(toggle).to_have_text("English" if chinese else "中文")
        expect(el("html")).to_have_attribute("lang", re.compile("^zh" if chinese else "^en"))
        if stage == "home":
            expect(el("#camera")).to_be_visible()
            if chinese:
                expect(el("#title")).to_have_text("Codex 正在等图" if waiting else "电脑已准备好")
                expect(el("#cameraLabel")).to_have_text("拍照发送")
            else:
                expect(el("#title")).to_contain_text(re.compile("wait" if waiting else "ready", re.I))
                expect(el("#cameraLabel")).to_have_text(re.compile("^[^\u4e00-\u9fff]*[a-zA-Z]+[^\u4e00-\u9fff]*$"))
        elif stage == "edit":
            expect(el("#editor")).to_be_visible()
            expect(el("#finish")).to_have_text("发送标注和说明" if chinese else re.compile("send", re.I))
            expect(el("#markLabel")).to_have_value(names[1])
            expect(el("#note")).to_have_value(NOTE)
            expect(el("#badges [data-badge]")).to_have_text(["1", "2"])
            expect(el("[data-tool=rect]")).to_have_attribute("aria-pressed", "true")
            expect(el('#markList [data-mark="2"]')).to_have_attribute("aria-pressed", "true")
        elif stage == "receipt":
            expect(el("#result")).to_contain_text("照片编号" if chinese else re.compile("photo ID", re.I))
            expect(el("#result")).to_contain_text(receipt["id"][:8])
        layout(page)
        if screenshots:
            tag = "zh" if chinese else "en"
            page.screenshot(path=screenshots / f"{width}-{stage}-{tag}.png", full_page=True)

    if waiting:
        lab.wait(60)
    chinese = locale.startswith("zh")
    page.goto(ORIGIN + "/?k=" + lab.key)
    check(chinese, "home")
    toggle.tap()
    check(not chinese, "home")
    page.reload()
    check(not chinese, "home")

    before = lab.files()
    el("#editSwitch").tap()
    with page.expect_response(ORIGIN + "/draft") as draft:
        with page.expect_file_chooser() as chooser:
            el("#camera").tap()
        chooser.value.set_files(dict(name="sample.jpg", mimeType="image/jpeg", buffer=PHOTO))
    assert draft.value.ok
    expect(el("#editor")).to_be_visible()
    el("button[data-tool=rect]").tap()
    names = ["Power 电源", "Data 数据 & <A>"]
    for x, name in zip((.1, .6), names):
        canvas = el("#drawing")
        canvas.scroll_into_view_if_needed()
        box = canvas.bounding_box()
        page.mouse.move(box["x"] + x * box["width"], box["y"] + .2 * box["height"])
        page.mouse.down()
        page.mouse.move(box["x"] + (x + .25) * box["width"],
                        box["y"] + .7 * box["height"], steps=8)
        page.mouse.up()
        el("#markLabel").fill(name)
    el("#note").fill(NOTE)
    check(not chinese, "edit")
    toggle.tap()
    check(chinese, "edit")
    assert lab.files() == before and not lab.inbox()
    if waiting:
        lab.waiting()
    with page.expect_response(ORIGIN + "/finish") as response:
        el("#finish").tap()
    assert response.value.ok
    body = response.value.request.post_data_json
    assert body["draftId"] == draft.value.json()["draftId"]
    assert [mark.get("label") for mark in body["marks"]] == names
    assert body["note"] == NOTE
    receipt = response.value.json()
    assert receipt["waiting"] == waiting
    check(chinese, "receipt")
    toggle.tap()
    check(not chinese, "receipt")
    lab.verify(receipt, draft.value.request.post_data_buffer or None, NOTE, body["marks"])
    assert not errors, errors
    page.close()
    print(f"PASS {locale} at {width}px, override and reload, live draft and receipt "
          f"switching, {'wait' if waiting else 'push'} delivery", flush=True)


def private_mode(browser):
    """An expired link and blocked storage must still allow an in-page switch."""
    from playwright.sync_api import expect
    page = browser.new_page(viewport={"width": 320, "height": 720}, locale="zh-TW",
                            is_mobile=True, has_touch=True, service_workers="block")
    page.route("**/*", lambda route: route.continue_()
               if route.request.url.startswith(ORIGIN + "/") else route.abort())
    page.add_init_script("""Object.defineProperty(window, 'localStorage', {
        get() { throw new DOMException('storage disabled', 'SecurityError'); }
    })""")
    page.goto(ORIGIN + "/")
    expect(page.locator("#title")).to_have_text("请重新扫码")
    page.locator("#language").tap()
    expect(page.locator("html")).to_have_attribute("lang", "en")
    expect(page.locator("#title")).to_contain_text(re.compile("scan|pair", re.I))
    layout(page)
    page.close()
    print("PASS expired link and switching with browser storage disabled", flush=True)


def mobile(lab, screenshots):
    from playwright.sync_api import sync_playwright

    candidates = [
        Path(os.environ.get("ProgramFiles", "C:/Program Files")) / "Google/Chrome/Application/chrome.exe",
        Path(os.environ.get("ProgramFiles(x86)", "C:/Program Files (x86)")) / "Microsoft/Edge/Application/msedge.exe",
    ]
    binary = next((str(path) for path in candidates if path.is_file()), None)
    if screenshots:
        screenshots.mkdir(parents=True, exist_ok=False)
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(
            executable_path=binary, headless=True,
            args=["--no-proxy-server", "--disable-background-networking", "--disable-sync"])
        try:
            # Separate, unsynchronized browser contexts simulate two phones on one PC.
            private_mode(browser)
            scenario(lab, browser, "fr-FR", 320, False, screenshots)
            scenario(lab, browser, "zh-CN", 390, True, screenshots)
        finally:
            browser.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=EXE)
    parser.add_argument("--browser", action="store_true")
    parser.add_argument("--screenshots", type=Path, help="Save synthetic browser screenshots in a new directory")
    args = parser.parse_args()
    if not __debug__ or os.name != "nt" or not args.exe.is_file():
        parser.error("Specify a Windows v2.2 build and run Python without -O")
    desktop(args.exe.resolve())
    with tempfile.TemporaryDirectory(prefix="language-", dir=HERE) as tmp:
        lab = Lab(Path(tmp).resolve(), args.exe.resolve())
        app = lab.start("--resident")
        try:
            lab.ready(app)
            api(lab)
            if args.browser or args.screenshots:
                mobile(lab, args.screenshots)
        finally:
            try:
                if app.poll() is None:
                    lab.cli("--stop-test")
                    app.wait(timeout=10)
            finally:
                for child in (app, lab.waiter):
                    if child is not None and child.poll() is None:
                        child.kill()
                        child.wait(timeout=5)


if __name__ == "__main__":
    main()
