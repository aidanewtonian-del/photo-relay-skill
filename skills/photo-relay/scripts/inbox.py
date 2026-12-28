#!/usr/bin/env python3
"""Read committed PhotoRelay push receipts. Python 3.10+, standard library only."""
import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import stat
import sys


def require(condition):
    if not condition:
        raise ValueError("invalid receipt")


def check(path, *, directory=False):
    info = path.lstat()
    require(not (getattr(info, "st_file_attributes", 0) & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)))
    if directory:
        require(stat.S_ISDIR(info.st_mode))
    else:
        require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1)
    return info


def exists(path, *, directory=False):
    try:
        check(path, directory=directory)
        return True
    except FileNotFoundError:
        return False


def unique_keys(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs))
    return obj


def document(path, limit):
    info = check(path)
    require(0 < info.st_size <= limit)
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0)
    with os.fdopen(os.open(path, flags | getattr(os, "O_NONBLOCK", 0)), "rb") as stream:
        require(os.path.samestat(info, os.fstat(stream.fileno())))
        raw = stream.read(limit + 1)
    require(len(raw) == info.st_size)
    data = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_keys)
    require(type(data) is dict)
    return data


def number(v, low, high):
    return type(v) in (int, float) and low <= v <= high


def validate_layer(layer, entry):
    require(type(layer["version"]) is int and layer["version"] == 1)
    for field in ("id", "original", "note"):
        require(layer[field] == entry[field])
    require(layer["coordinates"] == "normalized-top-left")
    require(layer["strokeWidth"] == "fraction-of-shorter-side")
    for field in ("width", "height"):
        require(type(layer[field]) is int and layer[field] > 0)
    marks = layer["marks"]
    require(type(marks) is list and len(marks) <= 80)
    require(bool(marks) == (entry["marked"] is not None))
    require(marks or entry["note"].strip())
    total = 0
    labels = []
    regions = []
    for index, mark in enumerate(marks, start=1):
        require(mark["kind"] in ("pen", "ellipse", "rect", "arrow"))
        label = mark.get("label", "")
        require(type(label) is str and len(label.encode("utf-16-le")) <= 160)
        require(not re.search(r"[\x00-\x1f\x7f-\x9f\u2028\u2029]", label))
        if label.strip():
            labels.append(dict(number=index, kind=mark["kind"], label=label))
        require(re.fullmatch(r"#[a-fA-F0-9]{6}", mark["color"]))
        require(number(mark["width"], .001, .04))
        points = mark["points"]
        require(type(points) is list and 1 <= len(points) <= 1500)
        total += len(points)
        require(total <= 8000 and (mark["kind"] == "pen" or len(points) == 2))
        for point in points:
            require(type(point) is list and len(point) == 2)
            require(all(number(value, 0, 1) for value in point))
        xs, ys = zip(*points)
        regions.append(dict(number=index, kind=mark["kind"], color=mark["color"],
                            bounds=[min(xs), min(ys), max(xs), max(ys)],
                            tip=points[-1] if mark["kind"] == "arrow" else None))
    return labels, regions


def load(root, box, key):
    entry = document(box / (key + ".json"), 32768)
    require(entry["schema"] == "photo-relay/2" and entry["origin"] == "push" and entry["id"] == key)
    created = entry["createdAt"]
    # DateTimeOffset may carry 7 fractional digits. Python 3.10 accepts only 3 or 6.
    date = re.fullmatch(r"([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})"
                        r"(?:\.[0-9]{1,7})?(Z|[+-][0-9]{2}:[0-5][0-9])", created)
    require(date)
    datetime.fromisoformat(date[1] + date[2].replace("Z", "+00:00"))
    note = entry["note"]
    require(type(note) is str and len(note.encode("utf-16-le")) <= 4000)
    require(not re.search(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]", note))
    name = entry["original"]
    require(re.fullmatch(r"照片_[0-9]{8}_[0-9]{6}_[0-9]{3}_" + key + r"\.jpg", name))
    photo = root / name
    require(check(photo).st_size > 0)
    preview = layer = None
    labels, regions = [], []
    if entry["layer"] is None:
        require(entry["marked"] is None and not note)
    else:
        # Derive paths only from the validated original, never arbitrary JSON fields.
        folder = root / "标注"
        check(folder, directory=True)
        layer = folder / (name[:-4] + ".json")
        require(entry["layer"] == "标注/" + layer.name)
        if entry["marked"] is not None:
            require(entry["marked"] == "标注/" + name)
            preview = folder / name
            require(check(preview).st_size > 0)
        labels, regions = validate_layer(document(layer, 2 * 1024 * 1024), entry)
    return dict(status="received", id=key, createdAt=created, origin="push", path=str(photo),
                markedPath=str(preview) if preview else None, layerPath=str(layer) if layer else None,
                note=note, labels=labels, regions=regions)


def inbox(root, command, prefix):
    if prefix and not re.fullmatch(r"[0-9a-f]{8}(?:[0-9a-f]{24})?", prefix):
        return {"status": "invalid"}
    box = root / "收件箱"
    items = []
    count = 0
    # The inbox may not exist before the first submission. Do not inspect other folders.
    if all(exists(parent, directory=True) for parent in reversed(box.parents)) and exists(box, directory=True):
        with os.scandir(box) as files:
            for file in files:
                if not file.name.startswith(prefix) or not re.fullmatch(r"[0-9a-f]{32}\.json", file.name):
                    continue
                key = file.name[:-5]
                if not prefix and exists(box / (key + ".read")):
                    continue
                # Count incomplete receipts too, so a damaged item never causes
                # --read to silently select another photo.
                info = check(box / file.name)
                count += 1
                if len(items) < 100:
                    modified = datetime.fromtimestamp(info.st_mtime, timezone.utc).isoformat()
                    items.append(dict(id=key, shortId=key[:8], createdAt=modified.replace("+00:00", "Z")))
    if command == "--inbox" or count > 1:
        return dict(status="inbox" if command == "--inbox" else "multiple", count=count, items=items)
    if not items:
        return {"status": "empty"}
    key = items[0]["id"]
    received = load(root, box, key)
    if command == "--read":
        return received
    marker = box / (key + ".read")
    check(box, directory=True)
    try:
        with marker.open("xb"):
            pass
    except FileExistsError:
        check(marker)
    return dict(status="acknowledged", id=key)


class Parser(argparse.ArgumentParser):
    def error(self, message):
        raise ValueError(message)


def run(argv):
    parser = Parser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--root", required=True, help="Path to the 拍给电脑 folder")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--inbox", action="store_true", help="List up to 100 unread receipts")
    group.add_argument("--read", nargs="?", const="", metavar="ID", help="Select one receipt without acknowledging")
    group.add_argument("--ack", metavar="ID", help="Mark one receipt read using 8 or 32 hex characters")
    try:
        args = parser.parse_args(argv)
        if not args.root or args.ack == "" or "" in argv or "--read=" in argv:
            return {"status": "invalid"}
        flags = [arg.split("=", 1)[0] for arg in argv]
        if flags.count("--root") != 1 or sum(flags.count(k) for k in ("--inbox", "--read", "--ack")) != 1:
            return {"status": "invalid"}
    except ValueError:
        return {"status": "invalid"}
    command = "--inbox" if args.inbox else "--ack" if args.ack else "--read"
    return inbox(Path(os.path.abspath(args.root)), command, (args.ack or args.read or "").lower())


if __name__ == "__main__":
    try:
        result = run(sys.argv[1:])
    except (OSError, ValueError, KeyError, TypeError, RecursionError, OverflowError):
        result = {"status": "unavailable"}
    sys.stdout.buffer.write((json.dumps(result, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8"))
    sys.exit(3 if result["status"] == "unavailable" else 0)
