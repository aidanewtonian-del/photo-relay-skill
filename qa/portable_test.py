"""Offline CLI checks using only temporary synthetic PhotoRelay data."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / "skills/photo-relay/scripts/inbox.py"
ID = "a0b1c2d3" + "e" * 24


def write(path, obj):
    path.write_text(json.dumps(obj, ensure_ascii=False), encoding="utf-8")


class Portable(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve() / "拍给电脑"
        self.box = self.root / "收件箱"
        self.box.mkdir(parents=True)
        self.record = self.box / (ID + ".json")
        self.marker = self.box / (ID + ".read")

    def cli(self, expected, *args, root=True):
        cmd = [sys.executable, "-B", str(SCRIPT)]
        if root:
            cmd.extend(["--root", str(self.root)])
        result = subprocess.run(cmd + list(args), capture_output=True, timeout=15)
        self.assertEqual(result.stderr, b"")
        data = json.loads(result.stdout.decode("utf-8"))
        self.assertEqual(data["status"], expected, data)
        self.assertEqual(result.returncode, 3 if expected == "unavailable" else 0)
        return data

    def commit(self, key=ID, note="", draw=False):
        name = f"照片_20261220_154612_112_{key}.jpg"
        item = dict(schema="photo-relay/2", id=key, origin="push", note=note,
                    createdAt="2026-12-20T15:46:12.0123456+00:00",
                    original=name, marked=None, layer=None)
        # The adapter should only stat photos, never decode or upload them.
        (self.root / name).write_bytes(b"synthetic original")
        if note or draw:
            (self.root / "标注").mkdir(exist_ok=True)
            item["layer"] = "标注/" + name[:-4] + ".json"
            marks = []
            if draw:
                item["marked"] = "标注/" + name
                (self.root / item["marked"]).write_bytes(b"synthetic preview")
                marks.append(dict(kind="rect", color="#FF394B", width=.015, points=[[0, 0], [.25, 1]]))
            write(self.root / item["layer"], dict(version=1, id=key, original=name, note=note, marks=marks,
                  width=700, height=800, coordinates="normalized-top-left", strokeWidth="fraction-of-shorter-side"))
        write(self.box / (key + ".json"), item)
        return item

    def test_empty_and_unrelated(self):
        (self.box / "对话").mkdir()
        (self.box / "对话" / self.record.name).write_bytes(b"unrelated")
        (self.box / (ID + ".json.part")).write_bytes(b"unfinished")
        (self.root / "照片_20261220_154612_112_old.jpg").write_bytes(b"unrelated")
        self.assertEqual(self.cli("inbox", "--inbox"), dict(status="inbox", count=0, items=[]))
        self.cli("empty", "--read")
        self.cli("empty", "--ack", ID)
        self.assertFalse(self.marker.exists())

    def test_read_ack(self):
        entry = self.commit()
        data = self.cli("received", "--read")
        self.assertEqual(data, dict(status="received", id=ID, createdAt=entry["createdAt"],
                         origin="push", path=str(self.root / entry["original"]), markedPath=None,
                         layerPath=None, note="", labels=[], regions=[]))
        self.assertFalse(self.marker.exists())
        listed = self.cli("inbox", "--inbox")
        self.assertEqual(listed["count"], 1)
        self.assertEqual(listed["items"][0]["shortId"], ID[:8])
        self.assertEqual(set(listed["items"][0]), {"id", "shortId", "createdAt"})
        self.assertEqual(self.cli("acknowledged", "--ack", ID[:8].upper())["id"], ID)
        self.assertEqual(self.marker.read_bytes(), b"")
        self.cli("empty", "--read")
        self.cli("acknowledged", "--ack", ID)
        self.assertEqual(data, self.cli("received", "--read", ID))

    def test_numbered_labels(self):
        item = self.commit(note="检修记录", draw=True)
        layer = self.root / item["layer"]
        data = json.loads(layer.read_bytes())
        blank = data["marks"][0]
        data["marks"] = [dict(blank, label="接口 A"), blank, dict(blank, kind="arrow", label="中文 🔧")]
        write(layer, data)
        result = self.cli("received", "--read")
        self.assertEqual(result["labels"], [
            dict(number=1, kind="rect", label="接口 A"),
            dict(number=3, kind="arrow", label="中文 🔧"),
        ])
        self.assertEqual(result["note"], "检修记录")
        self.assertEqual([r["number"] for r in result["regions"]], [1, 2, 3])
        self.assertEqual(result["regions"][1]["bounds"], [0, 0, .25, 1])
        self.assertEqual(result["regions"][2]["tip"], [.25, 1])
        for invalid in ("a\nb", "x\u2028y", "\x7f", "一" * 81, "🔧" * 41, 5, [], None):
            data["marks"][0]["label"] = invalid
            write(layer, data)
            self.cli("unavailable", "--read")
        self.assertFalse(self.marker.exists())

    def test_layer(self):
        item = self.commit(note="请看\n红框😀")
        response = self.cli("received", "--read")
        self.assertEqual(response["note"], item["note"])
        self.assertIsNone(response["markedPath"])
        self.assertEqual(response["layerPath"], str(self.root / item["layer"]))
        item = self.commit(draw=True)
        response = self.cli("received", "--read", ID[:8])
        self.assertEqual(response["markedPath"], str(self.root / item["marked"]))
        layer = self.root / item["layer"]
        data = json.loads(layer.read_bytes())
        for field, value in [("id", "0" * 32), ("note", "wrong"), ("marks", []), ("original", "wrong.jpg")]:
            write(layer, {**data, field: value})
            self.cli("unavailable", "--read")
        data["marks"][0]["points"][0][0] = 1.2
        write(layer, data)
        self.cli("unavailable", "--read")
        item = self.commit(draw=True)
        (self.root / item["marked"]).unlink()
        self.cli("unavailable", "--ack", ID)
        self.assertFalse(self.marker.exists())
        item = self.commit(note="文字")
        (self.root / item["layer"]).unlink()
        self.cli("unavailable", "--read")

    def test_ambiguous_and_damaged(self):
        self.commit()
        second = ID[:8] + "f" * 24
        item = self.commit(second)
        (self.root / item["original"]).unlink()
        self.assertEqual(self.cli("multiple", "--read")["count"], 2)
        self.cli("multiple", "--ack", ID[:8])
        self.cli("multiple", "--read", ID[:8])
        self.cli("unavailable", "--read", second)
        self.cli("received", "--read", ID)
        for index in range(101):
            (self.box / f"{index:032x}.json").write_bytes(b"bad")
        listed = self.cli("inbox", "--inbox")
        self.assertEqual((listed["count"], len(listed["items"])), (103, 100))

    def test_reject_manifest(self):
        item = self.commit()
        for key, value in (("origin", "wait"), ("id", "0" * 32), ("schema", "other"),
                           ("createdAt", "bad"), ("note", "mismatch"), ("marked", item["original"]),
                           ("layer", "../escape.json"), ("original", "../" + item["original"]),
                           ("original", str(self.root / item["original"]))):
            write(self.record, {**item, key: value})
            self.cli("unavailable", "--read")
        for raw in (b"{", b"{}" + b" " * 32767, b"\xff"):
            self.record.write_bytes(raw)
            self.cli("unavailable", "--ack", ID)
        self.assertFalse(self.marker.exists())

    def test_hardlink(self):
        item = self.commit()
        try:
            os.link(self.root / item["original"], self.root.parent / "elsewhere")
        except OSError as exc:
            self.skipTest(str(exc))
        self.cli("unavailable", "--read")

    def test_link(self):
        self.commit()
        if os.name != "nt":
            outside = self.root.parent / "outside"
            outside.write_bytes(b"")
            self.marker.symlink_to(outside)
            self.cli("unavailable", "--read")
            self.cli("unavailable", "--ack", ID)
            self.marker.unlink()
        folder = self.root.parent / "elsewhere"
        self.box.rename(folder)
        if os.name == "nt":
            # Junctions exercise Windows reparse-point handling without requiring
            # developer mode or administrator rights to create a symbolic link.
            import _winapi
            _winapi.CreateJunction(str(folder), str(self.box))
            self.addCleanup(self.box.rmdir)
        else:
            self.box.symlink_to(folder, target_is_directory=True)
        self.cli("unavailable", "--inbox")
        self.cli("unavailable", "--ack", ID)
        self.assertFalse((folder / (ID + ".read")).exists())

    def test_arguments(self):
        self.cli("invalid", "--read", root=False)
        for args in [("--read", "../abc12"), ("--read", ID[:9]), ("--ack",), ("--inbox", ID),
                     ("--read", "--inbox"), ("--read", ID, "--read", ID), ("--root", ".", "--inbox")]:
            self.cli("invalid", *args)


if __name__ == "__main__":
    unittest.main(verbosity=2)
