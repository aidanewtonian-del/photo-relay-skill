"""Synthetic v2.1 regression tests. Run alone on Windows QA port 41784.

    python -B qa/labels_test.py [--exe PATH] [--browser] [--screenshots NEW_DIR]

Requires Pillow. Browser tests use Playwright with an isolated headless profile.
The test pairing, inbox and photos exist only in a temporary QA directory.
"""
import argparse
import json
import os
import re
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from v2_test import EXE, HERE, MARKS, NOTE, ORIGIN, PHOTO, Lab
from PIL import Image


# One intentionally unlabeled mark. The next label must keep its original number.
NAMED = [
    dict(MARKS[0], label="左侧接口 A & B"),
    MARKS[1],
    dict(MARKS[2], label="这里的方向对吗？"),
    dict(MARKS[3], label="测" * 78 + "🔍"),  # exactly 80 UTF-16 code units
]
SHAPES = {"rect": "方框", "ellipse": "圆圈", "arrow": "箭头", "pen": "画笔"}


def verify(lab, receipt, marks, note, photo):
    """Compare the HTTP receipt with the independent files and CLI views."""
    assert receipt["ok"]
    assert receipt["waiting"] == (lab.waiter is not None)
    job = receipt["id"]
    assert re.fullmatch("[0-9a-f]{32}", job)
    clean = (lab.photos / receipt["name"]).resolve()
    assert clean.parent == lab.photos and clean.name.endswith("_" + job + ".jpg")
    if photo is not None:
        assert clean.read_bytes() == photo, "Original photo changed"
    preview = lab.photos / "标注" / clean.name
    layer = preview.with_suffix(".json")
    text = preview.with_suffix(".txt")
    data = json.loads(layer.read_text(encoding="utf-8-sig"))
    assert data["id"] == job and data["original"] == clean.name
    assert data["marks"] == marks and data["note"] == note, data
    assert preview.exists() == bool(marks)
    pixels = None
    if marks:
        with Image.open(preview) as image:
            image.load()
            assert image.format == "JPEG" and image.size == (600, 360)
            pixels = image.convert("RGB").tobytes()
        assert preview.read_bytes() != clean.read_bytes()
    labels = [dict(number=i, kind=m["kind"], label=m["label"])
              for i, m in enumerate(marks, 1) if m.get("label")]
    assert text.exists() == bool(labels or note)
    if text.exists():
        content = text.read_text(encoding="utf-8-sig")
        assert clean.name in content and note in content
        rows = [line for line in content.splitlines() if re.match(r"^\d+\. ", line)]
        assert len(rows) == len(marks)
        # Compare every row to its original mark, including gaps between named marks.
        for number, (row, mark) in enumerate(zip(rows, data["marks"]), 1):
            expected = f'{number}. {SHAPES[mark["kind"]]}  {mark["color"]}'
            if "label" in mark:
                expected += "  " + mark["label"]
            assert row == expected, (row, expected)
    assert not list(lab.photos.rglob("*.part"))
    if receipt["waiting"]:
        event = lab.collect()
        assert event["origin"] == "wait" and not lab.inbox()
    else:
        assert lab.inbox() == [job]
        event = lab.cli("--read", job[:8])
        assert event["origin"] == "push" and lab.cli("--read") == event
    assert event["status"] == "received" and event["id"] == job
    assert event["labels"] == labels and event["note"] == note, event
    assert Path(event["path"]) == clean and Path(event["layerPath"]) == layer
    if marks:
        assert Path(event["markedPath"]) == preview
    if not receipt["waiting"]:
        assert lab.cli("--ack", job)["status"] == "acknowledged"
        assert not lab.inbox()
    return pixels


def api(lab):
    ticket = lab.wait()
    before = lab.files()
    draft = lab.draft(ticket)
    lab.waiting()
    assert lab.files() == before and not lab.inbox()
    baseline = verify(lab, lab.finish(ticket, draft, NOTE, NAMED), NAMED, NOTE, PHOTO)
    print("PASS --wait holds draft and returns labels 1, 3 and 4 with matching text files", flush=True)

    ticket = lab.state()["ticket"]
    draft = lab.draft(ticket)
    before = lab.files()
    for invalid in ["a" * 81, "字" * 79 + "🔍", "a\nb", "a\rb", "a\tb",
                    "a\u2028b", "a\u2029b", "a\u0000b", "a\u0085b", 99]:
        bad = dict(draftId=draft, marks=[dict(MARKS[1], label=invalid)], note="")
        lab.http("finish", ticket, bad, expect=422)
    assert lab.files() == before and not lab.inbox()
    short = [dict(mark, label=str(i)) for i, mark in enumerate(MARKS, 1)]
    long = [dict(mark, label=f"接口{i}：" + "请核对电源和信号线" * 7)
            for i, mark in enumerate(MARKS, 1)]
    # Only labels and notes change. The decoded preview must contain exactly
    # the same pixels for each fixed set of coordinates and mark numbers.
    for marks in [short, long, MARKS]:
        if marks is not short:
            ticket = lab.state()["ticket"]
            draft = lab.draft(ticket)
        pixels = verify(lab, lab.finish(ticket, draft, "", marks), marks, "", PHOTO)
        assert pixels == baseline, "Changing label text altered the numbered image"
    # The four shapes are disjoint. Changing their numbering must alter the image.
    swapped = [short[1], short[0], *short[2:]]
    ticket = lab.wait()
    draft = lab.draft(ticket)
    assert verify(lab, lab.finish(ticket, draft, "", swapped), swapped, "", PHOTO) != baseline
    print("PASS fixed image across long, short and absent labels, visible numbering changes", flush=True)
    for marks, note in [([dict(MARKS[1], label="  "), dict(MARKS[0], label="")], ""),
                        ([], NOTE)]:
        ticket = lab.state()["ticket"]
        draft = lab.draft(ticket)
        receipt = lab.finish(ticket, draft, note, marks)
        verify(lab, receipt, [MARKS[1], MARKS[0]] if marks else [], note, PHOTO)
    print("PASS --read, UTF-16 limit, single-line labels, omitted blanks and note-only TXT", flush=True)


def mobile(lab, screenshots):
    from playwright.sync_api import expect, sync_playwright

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
        page = browser.new_page(viewport={"width": 390, "height": 844}, is_mobile=True,
                                has_touch=True, locale="zh-CN", service_workers="block")
        page.route("**/*", lambda r: r.continue_() if r.request.url.startswith(ORIGIN + "/") else r.abort())
        errors = []
        page.on("pageerror", lambda err: errors.append(str(err)))
        page.on("dialog", lambda d: d.accept())
        page.set_default_timeout(8000)
        el = page.locator
        label = el("#markLabel")
        chips = el("#markList [data-mark]")

        def shot(name):
            if screenshots:
                page.screenshot(path=screenshots / (name + ".png"), full_page=True)

        def capture():
            page.goto(ORIGIN + "/?k=" + lab.key)
            expect(el("#editSwitch")).to_be_visible()
            if not el("#annotate").is_checked():
                el("#editSwitch").tap()
            with page.expect_response(ORIGIN + "/draft") as response:
                with page.expect_file_chooser() as choice:
                    el("#camera").tap()
                choice.value.set_files(dict(name="sample.jpg", mimeType="image/jpeg", buffer=PHOTO))
            assert response.value.ok
            expect(el("#editor")).to_be_visible()
            el("button[data-tool=rect]").tap()
            return response.value.request.post_data_buffer or None

        def rectangle(x, text):
            canvas = el("#drawing")
            canvas.scroll_into_view_if_needed()
            box = canvas.bounding_box()
            page.mouse.move(box["x"] + x * box["width"], box["y"] + .25 * box["height"])
            page.mouse.down()
            page.mouse.move(box["x"] + (x + .21) * box["width"],
                            box["y"] + .71 * box["height"], steps=8)
            page.mouse.up()
            expect(el("#markEditor")).to_be_visible()
            expect(label).to_have_attribute("maxlength", "80")
            label.fill(text)

        def select(number, expected):
            chip = el(f'#markList [data-mark="{number}"]')
            chip.tap()
            expect(chip).to_have_attribute("aria-pressed", "true")
            expect(label).to_have_value(expected)

        def send(data, names, note=""):
            with page.expect_response(ORIGIN + "/finish") as response:
                el("#finish").tap()
            assert response.value.ok
            body = response.value.request.post_data_json
            marks = body["marks"]
            assert [m.get("label") for m in marks] == names
            assert all(m["kind"] == "rect" and ("label" not in m or m["label"]) for m in marks)
            expect(el("#result")).to_be_visible()
            verify(lab, response.value.json(), marks, note, data)
            return marks

        lab.wait()
        data = capture()
        rectangle(.08, "电源")
        rectangle(.40, "待删除")
        rectangle(.71, "输出端")
        expect(chips).to_have_count(3)
        select(1, "电源")
        label.fill("电源输入")
        select(2, "待删除")
        el("#deleteMark").tap()
        expect(chips).to_have_count(2)
        select(2, "输出端")
        select(1, "电源输入")
        expect(el("#badges [data-badge]")).to_have_text(["1", "2"])
        el("#note").fill("请比较两个方框内的接口。")
        shot("named-boxes")
        lab.waiting()
        marks = send(data, ["电源输入", "输出端"], "请比较两个方框内的接口。")
        assert abs(marks[1]["points"][0][0] - .71) < .02

        data = capture()
        long_name = "请观察左侧电源接口的方向，检查这个位置是否有明显异常。"
        rectangle(.08, long_name)
        rectangle(.71, "这段不保留")
        el("#clearLabel").tap()
        expect(label).to_have_value("")
        expect(chips).to_have_count(2)
        expect(el("#badges [data-badge]")).to_have_text(["1", "2"])
        select(1, long_name)
        shot("inbox-labels")
        send(data, [long_name, None])
        shot("inbox-complete")
        assert not errors, errors
        browser.close()
        print("PASS mobile add/edit/clear/delete, numbered badges, passive wait and push", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=EXE)
    parser.add_argument("--browser", action="store_true")
    parser.add_argument("--screenshots", type=Path, help="Run mobile tests, save screenshots in a new directory")
    args = parser.parse_args()
    if not __debug__ or os.name != "nt" or not args.exe.is_file():
        parser.error("Specify a Windows v2.1 build and run Python without -O")
    with tempfile.TemporaryDirectory(prefix="labels-", dir=HERE) as tmp:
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
