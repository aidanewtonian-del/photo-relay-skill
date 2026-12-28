"""Windows loopback integration tests. Reserve QA port 41784 for this run.

    python work/qa/v2_test.py [--browser] [--screenshots NEW_DIR] [--exe PATH_TO_V2_BUILD]

Pillow is required. --browser adds Playwright and a temporary headless Chrome
profile. Every photo, pairing and inbox item is synthetic. Never enable AI here.
"""
from __future__ import annotations

import argparse
import io
import json
import os
import queue
import re
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from http.client import HTTPConnection
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "tools"))
from PIL import Image, ImageChops

EXE = HERE.parent / "PhotoRelay" / "bin" / "release-app" / "PhotoRelay.exe"
IP, PORT = "127.0.0.1", 41784
ORIGIN = f"http://{IP}:{PORT}"
NOTE = "请只看圈内的接口。\n第二行 “A+B” & <test> 🔍"
MARKS = [
    dict(kind=kind, color="#FE3030", width=.02, points=points)
    for kind, points in [
        ("ellipse", [[.1, .1], [.4, .4]]),
        ("rect", [[.9, .4], [.6, .1]]),
        ("arrow", [[.1, .6], [.4, .9]]),
        ("pen", [[.6, .6], [.75, .85], [.9, .6]]),
    ]
]


def jpeg(color):
    buf = io.BytesIO()
    Image.new("RGB", (600, 360), color).save(buf, "JPEG", quality=94)
    return buf.getvalue()


PHOTO, OTHER = jpeg("#3184c7"), jpeg("#26a57b")


class Lab:
    def __init__(self, directory, exe):
        self.exe = exe
        self.photos = directory / "photos"
        self.key = os.urandom(20).hex().upper()
        self.env = dict(os.environ, PHOTO_RELAY_TEST_ROOT=str(directory))
        self.waiter = None
        settings = dict(Token=self.key, Manual=True)
        (directory / "pairing.json").write_text(json.dumps(settings), encoding="utf-8")

    def start(self, *args):
        return subprocess.Popen(
            [str(self.exe), *args], env=self.env, stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            creationflags=subprocess.CREATE_NO_WINDOW,
        )

    def cli(self, *args):
        with self.start(*args) as p:
            try:
                out, err = p.communicate(timeout=10)
            except subprocess.TimeoutExpired:
                p.kill()
                raise
            assert out.strip(), (args, p.returncode, err.decode(errors="replace"))
            return json.loads(out.decode("utf-8-sig"))

    def ready(self, app):
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            assert app.poll() is None, "QA receiver quit"
            status = self.cli("--status")
            if status["status"] == "ready":
                assert Path(status["folder"]).resolve() == self.photos.resolve()
                self.state("manual")
                return
            time.sleep(.1)
        raise AssertionError("QA receiver did not start")

    def wait(self, seconds=40):
        assert self.waiter is None
        self.waiter = self.start("--wait", str(seconds))
        self.events = queue.Queue()

        def read(proc, events):
            for line in iter(proc.stdout.readline, b""):
                events.put(json.loads(line.decode("utf-8-sig")))
            events.put(None)

        threading.Thread(target=read, args=(self.waiter, self.events), daemon=True).start()
        first = self.events.get(timeout=10)
        assert first["status"] == "waiting", first
        return self.state("wait")["ticket"]

    def waiting(self):
        assert self.waiter.poll() is None and self.events.empty(), "Premature --wait result"
        self.state("wait")

    def collect(self, status="received"):
        result = self.events.get(timeout=10)
        assert result and result["status"] == status, result
        self.waiter.wait(timeout=5)
        assert self.events.get(timeout=3) is None, "Extra --wait result"
        self.waiter = None
        self.state("manual")
        return result

    def http(self, path, ticket=None, body=None, *, expect=200, session=True, send_id=None):
        headers = {"Origin": ORIGIN}
        if session:
            headers["X-Session"] = self.key
        if ticket is not None:
            headers["X-Ticket"] = ticket
        if send_id:
            headers["X-Send-Id"] = send_id
        if isinstance(body, bytes):
            headers["Content-Type"] = "image/jpeg"
        elif body is not None:
            headers["Content-Type"] = "application/json"
            body = json.dumps(body, ensure_ascii=False).encode("utf-8")
        conn = HTTPConnection(IP, PORT, timeout=5)
        try:
            conn.request("GET" if body is None else "POST", "/" + path, body, headers)
            response = conn.getresponse()
            content = response.read()
            assert response.status == expect, (path, response.status, expect, content[:200])
            return json.loads(content)
        finally:
            conn.close()

    def state(self, mode="manual"):
        data = self.http("state")
        assert data["ready"] and data["mode"] == mode and data["ticket"]
        assert data["waiting"] == (mode == "wait") and not data.get("ai")
        return data

    def files(self):
        return {p for p in self.photos.rglob("*") if p.is_file()}

    def inbox(self):
        reply = self.cli("--inbox")
        assert reply["status"] == "inbox", reply
        return [item["id"] for item in reply["items"]]

    def draft(self, ticket, data=PHOTO):
        before = self.files(), self.inbox()
        draft = self.http("draft", ticket, data)
        assert draft["ok"] and re.fullmatch("[a-f0-9]{32}", draft["draftId"])
        assert (self.files(), self.inbox()) == before, "Unfinished draft published"
        return draft["draftId"]

    def finish(self, ticket, draft_id, note="", marks=()):
        body = dict(draftId=draft_id, note=note, marks=marks)
        response = self.http("finish", ticket, body)
        assert response["ok"] and not response.get("ai")
        assert response["waiting"] == (self.waiter is not None)
        before = self.files()
        assert self.http("finish", ticket, body) == response
        self.http("finish", ticket, dict(body, note="changed"), expect=409)
        self.http("draft", ticket, PHOTO, expect=409)
        assert self.files() == before
        return response

    def verify(self, receipt, photo, note="", marks=()):
        job_id = receipt["id"]
        if receipt["waiting"]:
            event = self.collect()
            assert not self.inbox(), "Passive delivery duplicated in inbox"
        else:
            assert self.inbox() == [job_id]
            event = self.cli("--read", job_id[:8])
            assert self.cli("--read")["id"] == job_id and self.inbox() == [job_id]
        assert event["status"] == "received" and event["id"] == job_id, event
        assert event["origin"] == ("wait" if receipt["waiting"] else "push")
        assert (event.get("note") or "") == note
        clean = Path(event["path"]).resolve()
        assert clean.parent == self.photos and clean.name == receipt["name"]
        assert clean.name.startswith("照片_") and clean.suffix == ".jpg"
        if photo is not None:
            assert clean.read_bytes() == photo, "Original JPEG changed"
        with Image.open(clean) as im:
            im.load()
            assert im.format == "JPEG" and im.size == (600, 360)
            # Chromium may omit binary Blob data from the network inspector.
            if photo is None:
                baseline = Image.new("RGB", im.size, "#3184c7")
                assert max(high for _, high in ImageChops.difference(im, baseline).getextrema()) < 10
        assert bool(event.get("layerPath")) == bool(note or marks)
        assert bool(event.get("markedPath")) == bool(marks)
        if note or marks:
            layer = Path(event["layerPath"]).resolve()
            assert layer == self.photos / "标注" / clean.with_suffix(".json").name
            obj = json.loads(layer.read_text(encoding="utf-8-sig"))
            assert obj["original"] == clean.name and obj["id"] == job_id
            assert (obj["width"], obj["height"]) == (600, 360)
            assert obj["note"] == note and obj["marks"] == list(marks)
        if marks:
            preview = Path(event["markedPath"]).resolve()
            assert preview == self.photos / "标注" / clean.name
            with Image.open(clean) as original, Image.open(preview) as marked:
                assert marked.format == "JPEG" and marked.size == original.size
                delta = ImageChops.difference(original, marked)
                # Each shape has an observable edge near its first point.
                for mark in marks:
                    x, y = mark["points"][0]
                    if mark["kind"] == "ellipse":
                        x = (x + mark["points"][1][0]) / 2
                    x, y = round(x * 599), round(y * 359)
                    region = delta.crop((x - 5, y - 5, x + 6, y + 6))
                    assert max(hi for _, hi in region.getextrema()) > 50, mark["kind"]
        assert not list(self.photos.rglob("*.part"))
        if not receipt["waiting"]:
            assert self.cli("--ack", job_id)["status"] == "acknowledged"
            assert not self.inbox() and self.cli("--read")["status"] == "empty"

    def passive(self):
        self.http("state", session=False, expect=403)
        first = self.state()["ticket"]
        self.http("draft", first, PHOTO, session=False, expect=403)
        self.http("draft", None, PHOTO, expect=409)
        self.http("draft", first, b"not a JPEG", expect=422)
        old = self.draft(first, OTHER)
        ticket = self.wait(4)
        started = time.monotonic()
        self.http("finish", first, dict(draftId=old, note="", marks=[]), expect=409)
        self.http("finish", ticket, dict(draftId=old, note="", marks=[]), expect=409)
        abandoned = self.draft(ticket, OTHER)
        assert self.http("cancel", ticket, dict(draftId=abandoned))["ok"]
        self.http("finish", ticket, dict(draftId=abandoned, note="", marks=[]), expect=409)
        current = self.draft(ticket)
        assert self.draft(ticket) == current
        self.http("cancel", ticket, dict(draftId=uuid.uuid4().hex), expect=409)
        for patch in (dict(kind="unknown"), dict(color="red"), dict(width=1),
                      dict(points=[[.1, .1], [1.1, .2]]), dict(points=[[.1, .1]])):
            edit = dict(draftId=current, note="", marks=[dict(MARKS[0], **patch)])
            self.http("finish", ticket, edit, expect=422)
        self.http("finish", ticket, dict(draftId=current, note="a" * 2001, marks=[]), expect=422)
        # A live draft gives the user time to edit past the initial deadline.
        time.sleep(max(0, started + 4.25 - time.monotonic()))
        self.waiting()
        assert not self.inbox() and not self.files()
        self.verify(self.finish(ticket, current, NOTE, MARKS), PHOTO, NOTE, MARKS)
        print("PASS passive wait, draft isolation, cancellation, validation, retry and both layers", flush=True)

        stale = self.wait(1)
        self.collect("no_photo")
        self.http("photo", stale, PHOTO, expect=409)
        ticket = self.wait()
        receipt = self.http("photo", ticket, OTHER)  # Original v1 client, no send ID.
        self.http("photo", ticket, OTHER, expect=409)
        self.verify(receipt, OTHER)
        print("PASS wait timeout and original one-step photo flow", flush=True)

    def proactive(self):
        for note, marks in [(NOTE, []), ("", MARKS), ("", []), (NOTE, MARKS)]:
            ticket = self.state()["ticket"]
            draft_id = self.draft(ticket)
            self.verify(self.finish(ticket, draft_id, note, marks), PHOTO, note, marks)
        ticket = self.state()["ticket"]
        send_id = uuid.uuid4().hex
        receipt = self.http("photo", ticket, OTHER, send_id=send_id)
        assert self.http("photo", ticket, OTHER, send_id=send_id) == receipt
        self.http("photo", ticket, PHOTO, send_id=send_id, expect=409)
        self.verify(receipt, OTHER)
        ids = [self.http("photo", self.state()["ticket"], image)["id"] for image in (PHOTO, OTHER)]
        assert self.cli("--read")["status"] == "multiple"
        assert self.cli("--read", uuid.uuid4().hex)["status"] in ("empty", "missing")
        assert sorted(self.inbox()) == sorted(ids)
        wait_id = self.http("photo", self.wait(), OTHER)["id"]
        assert self.collect()["id"] == wait_id and sorted(self.inbox()) == sorted(ids)
        assert self.cli("--read", wait_id)["status"] in ("empty", "missing")
        assert self.cli("--read", ids[0][:8])["id"] == ids[0]
        self.cli("--ack", ids[0])
        assert self.cli("--read")["id"] == ids[1]
        self.cli("--ack", ids[1])
        assert not self.inbox()
        print("PASS proactive inbox, selective read, text only, marks only, plain, combined", flush=True)

    def run(self, browser, screenshots):
        app = self.start()
        try:
            self.ready(app)
            self.passive()
            self.proactive()
            if browser:
                mobile(self, screenshots)
        finally:
            try:
                if app.poll() is None:
                    self.cli("--stop-test")
                    app.wait(timeout=10)
            finally:
                for child in (app, self.waiter):
                    if child is not None and child.poll() is None:
                        child.kill()
                        child.wait(timeout=5)


def mobile(lab, screenshots):
    from playwright.sync_api import expect, sync_playwright

    candidates = (
        Path(os.environ.get("ProgramFiles", "C:/Program Files")) / "Google/Chrome/Application/chrome.exe",
        Path(os.environ.get("ProgramFiles(x86)", "C:/Program Files (x86)")) / "Microsoft/Edge/Application/msedge.exe",
    )
    binary = next((path for path in candidates if path.is_file()), None)
    if screenshots:
        screenshots.mkdir(parents=True, exist_ok=False)
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(
            executable_path=str(binary) if binary else None, headless=True,
            args=["--no-proxy-server", "--disable-background-networking", "--disable-sync"],
        )
        page = browser.new_page(viewport={"width": 390, "height": 844}, is_mobile=True,
                                has_touch=True, locale="zh-CN", service_workers="block")
        page.route("**/*", lambda r: r.continue_() if r.request.url.startswith(ORIGIN + "/") else r.abort())
        errors = []
        page.on("pageerror", lambda err: errors.append(str(err)))
        page.on("dialog", lambda d: d.accept())
        page.set_default_timeout(8000)

        def screenshot(name):
            if screenshots:
                page.screenshot(path=screenshots / (name + ".png"), full_page=True)

        def capture(button, path):
            expect(page.locator(button)).to_be_visible()
            with page.expect_response(ORIGIN + path) as result:
                with page.expect_file_chooser() as choice:
                    page.locator(button).tap()
                choice.value.set_files(dict(name="synthetic.jpg", mimeType="image/jpeg", buffer=PHOTO))
            response = result.value
            assert response.ok, (path, response.status)
            data = response.request.post_data_buffer or None
            return response.json(), data

        def submit(button, path="/finish"):
            with page.expect_response(ORIGIN + path) as result:
                page.locator(button).tap()
            response = result.value
            assert response.ok, (path, response.status)
            expect(page.locator("#editor")).to_be_hidden()
            expect(page.locator("#result")).to_be_visible()
            return response.json(), response.request.post_data_json

        def ellipse():
            canvas = page.locator("#drawing")
            canvas.scroll_into_view_if_needed()
            box = canvas.bounding_box()
            assert box and box["width"] > 100 and box["height"] > 50
            page.mouse.move(box["x"] + .25 * box["width"], box["y"] + .2 * box["height"])
            page.mouse.down()
            page.mouse.move(box["x"] + .75 * box["width"], box["y"] + .8 * box["height"], steps=8)
            page.mouse.up()
            expect(page.locator("#undo")).to_be_enabled()

        lab.wait()
        page.goto(ORIGIN + "/?k=" + lab.key)
        expect(page.get_by_text("Codex 正在等图", exact=True)).to_be_visible()
        expect(page.locator("#annotate")).not_to_be_checked()
        screenshot("passive")
        page.locator("#editSwitch").tap()
        expect(page.locator("#annotate")).to_be_checked()
        before = lab.files()
        draft, data = capture("#camera", "/draft")
        expect(page.locator("#editor")).to_be_visible()
        expect(page.locator("#finish")).to_be_disabled()
        page.locator("button[data-tool=ellipse]").tap()
        ellipse()
        page.locator("#undo").tap()
        expect(page.locator("#undo")).to_be_disabled()
        ellipse()
        page.locator("#clear").tap()
        expect(page.locator("#undo")).to_be_disabled()
        ellipse()
        page.locator("#note").fill(NOTE)
        lab.waiting()
        assert not lab.inbox() and lab.files() == before
        screenshot("editor")
        receipt, edit = submit("#finish")
        assert edit["draftId"] == draft["draftId"] and edit["note"] == NOTE
        assert len(edit["marks"]) == 1 and edit["marks"][0]["kind"] == "ellipse"
        for point, expected in zip(edit["marks"][0]["points"], [(.25, .2), (.75, .8)]):
            assert all(abs(a - b) < .02 for a, b in zip(point, expected))
        lab.verify(receipt, data, NOTE, edit["marks"])
        screenshot("delivered")

        page.reload()
        expect(page.locator("#album")).to_be_visible()
        expect(page.locator("#annotate")).not_to_be_checked()
        screenshot("proactive")
        receipt, data = capture("#album", "/photo")
        lab.verify(receipt, data)
        page.locator("#editSwitch").tap()
        before = lab.files()
        capture("#album", "/draft")
        submit("#cancel", "/cancel")
        assert not lab.inbox() and lab.files() == before
        expect(page.locator("#camera")).to_be_visible()
        if not page.locator("#annotate").is_checked():
            page.locator("#editSwitch").tap()
        _, data = capture("#camera", "/draft")
        page.locator("#note").fill("应当丢弃这段文字")
        receipt, edit = submit("#plain")
        assert edit["note"] == "" and edit["marks"] == []
        lab.verify(receipt, data)
        assert not errors, errors
        browser.close()
        print("PASS headless mobile camera/album, ellipse, undo, clear, note, cancel and plain", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=EXE)
    parser.add_argument("--browser", action="store_true")
    parser.add_argument("--screenshots", type=Path, help="Save synthetic mobile screenshots in a new directory")
    args = parser.parse_args()
    if not __debug__ or os.name != "nt" or not args.exe.is_file():
        parser.error("Use Windows Python without -O and specify a published v2 executable")
    with tempfile.TemporaryDirectory(prefix="v2-", dir=HERE) as tmp:
        Lab(Path(tmp).resolve(), args.exe.resolve()).run(args.browser or args.screenshots, args.screenshots)


if __name__ == "__main__":
    main()
