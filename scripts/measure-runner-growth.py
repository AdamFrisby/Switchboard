#!/usr/bin/env python3
"""Read-only Linux allocation supplement for a completed --runner-growth-sizing run.

Usage: python3 scripts/measure-runner-growth.py artifacts/runner-growth-ID
Reports metadata only; does not read receipt contents or remove/compact files.
"""
import json
import os
import pathlib
import sys


def main():
    if sys.platform != "linux" or len(sys.argv) != 2:
        raise SystemExit("Require Linux and exactly one completed runner fixture directory")
    root = pathlib.Path(sys.argv[1]).resolve(strict=True)
    result = json.loads((root / "runner-growth-results.json").read_text())
    if result["status"] != "completed" or result["completedCohorts"] != 16:
        raise SystemExit("Fixture has not completed its sixteen cohorts")
    measured = []
    for project in range(15):
        state = root / f"state-{project}"
        paths = [state, *state.rglob("*")]
        if any(p.is_symlink() for p in paths):
            raise SystemExit("Unexpected symlink in isolated fixture")
        stats = [p.lstat() for p in paths]
        measured.append({
            "project": project,
            "files": sum(p.is_file() for p in paths),
            "directories": sum(p.is_dir() for p in paths),
            "logicalBytes": sum(p.stat().st_size for p in paths if p.is_file()),
            "allocatedBytesIncludingDirectories": sum(s.st_blocks * 512 for s in stats),
            "inodesIncludingDirectories": len({(s.st_dev, s.st_ino) for s in stats}),
            "retainedReceipts": sum(p.is_dir() for p in (state / "requests").iterdir()),
        })
    if sum(x["retainedReceipts"] for x in measured) != 1120:
        raise SystemExit("Actual receipt count does not match completed fixture")
    print(json.dumps({
        "schema": 1, "syntheticActualRunnerReceipts": True,
        "filesystemMeasurement": "Linux st_blocks*512 and distinct st_dev/st_ino; includes state directories",
        "retainedReceipts": 1120, "perRootReceiptLimit": 4096,
        "logicalBytes": sum(x["logicalBytes"] for x in measured),
        "allocatedBytesIncludingDirectories": sum(x["allocatedBytesIncludingDirectories"] for x in measured),
        "inodesIncludingDirectories": sum(x["inodesIncludingDirectories"] for x in measured),
        "files": sum(x["files"] for x in measured),
        "directories": sum(x["directories"] for x in measured),
        "roots": measured,
        "limits": "No receipt archival performed. Excludes broker database, workspaces, backups, logs, filesystem metadata outside st_blocks, and untested longer-run growth."
    }, indent=2))


if __name__ == "__main__":
    main()
