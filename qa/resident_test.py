"""Use synthetic data, a hidden loopback receiver and the portable adapter together."""
import argparse
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import time

from v2_test import Lab, EXE, HERE, PHOTO, MARKS, NOTE

ADAPTER = HERE.parent / "skills/photo-relay/scripts/inbox.py"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", type=Path, default=EXE)
    args = parser.parse_args()
    if not __debug__ or not args.exe.is_file():
        parser.error("Use a published v2 executable and Python without -O")
    with tempfile.TemporaryDirectory(prefix="resident-", dir=HERE) as tmp:
        lab = Lab(Path(tmp).resolve(), args.exe.resolve())

        def portable(*cmd):
            output = subprocess.check_output(
                [sys.executable, "-B", str(ADAPTER), "--root", str(lab.photos), *cmd],
                timeout=10,
            )
            return json.loads(output)

        with lab.start("--resident") as app:
            try:
                lab.ready(app)
                time.sleep(3.6)  # Longer than the test-mode idle timer.
                assert lab.cli("--snapshot")["everShown"] is False
                ticket = lab.state()["ticket"]
                draft = lab.draft(ticket)
                assert portable("--read")["status"] == "empty"
                marks = [dict(mark) for mark in MARKS]
                marks[0]["label"] = "供电接口"
                marks[2]["label"] = "待检查"
                job = lab.finish(ticket, draft, NOTE, marks)
                event = lab.cli("--read")
                assert event == portable("--read", job["id"][:8])
                assert event["labels"] == [
                    dict(number=1, kind="ellipse", label="供电接口"),
                    dict(number=3, kind="arrow", label="待检查"),
                ]
                waiter = lab.wait()
                assert lab.cli("--wait", "2")["status"] == "busy"
                grab = lab.http("photo", waiter, PHOTO)
                assert lab.collect()["id"] == grab["id"]
                assert lab.state()["mode"] == "manual"
                assert lab.cli("--snapshot")["everShown"] is False
            finally:
                if app.poll() is None:
                    lab.cli("--stop-test")
                    app.wait(timeout=10)
        entry = lab.cli("--read")
        assert entry["id"] == job["id"] and entry["note"] == NOTE
        assert entry == portable("--read")
        assert portable("--ack", entry["id"])["status"] == "acknowledged"
        assert lab.cli("--read")["status"] == "empty"
        assert lab.cli("--read", entry["id"]) == entry
        assert lab.cli("--status")["status"] == "offline"
        Path(entry["markedPath"]).unlink()
        assert lab.cli("--read", entry["id"])["status"] == "unavailable"
        print("PASS manual hidden resident, passive handoff, offline inbox and portable adapter")


if __name__ == "__main__":
    main()
