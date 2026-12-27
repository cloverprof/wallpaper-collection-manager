#!/usr/bin/env python3
"""
Sync WallArchivist-Upload/ to Quark Drive /WallArchivist cleanly:
Before uploading, automatically moves any older same-named files (and older WallArchivist release
installers/ZIPs) out of /WallArchivist into the sibling archive folder /WallArchivist-旧版归档 so
the permanent public share link always shows clean, single-copy latest files with zero "(1)" duplicates.
"""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

REPO_ROOT = Path(__file__).resolve().parent.parent
UPLOAD_DIR = REPO_ROOT.parent / "WallArchivist-Upload"
_ENV_CLI = os.environ.get("QUARK_DRIVE_CLI", "").strip()
QUARK_CLI_CANDIDATES = (
    *([Path(_ENV_CLI)] if _ENV_CLI else []),
    Path.home() / ".gemini" / "config" / "skills" / "quarkclouddrive" / "scripts" / "quark-drive.cjs",
    Path.home() / ".codex" / "skills" / "quarkclouddrive" / "scripts" / "quark-drive.cjs",
)
QUARK_CLI = next((p for p in QUARK_CLI_CANDIDATES if p.exists()), QUARK_CLI_CANDIDATES[0])
CLI_TIMEOUT_SECONDS = 300

PUBLIC_FOLDER_NAME = "WallArchivist"
ARCHIVE_FOLDER_NAME = "WallArchivist-旧版归档"
OLD_RELEASE_RE = re.compile(
    r"^WallArchivist-(?:Setup-.*-win-x64.*\.exe|.*-win-x64.*\.zip)(?:\.sha256)?$",
    re.IGNORECASE,
)


def run_cli(*args: str) -> dict:
    proc = subprocess.run(
        ["node", str(QUARK_CLI), *args],
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=CLI_TIMEOUT_SECONDS,
        check=False,
    )
    lines = [line.strip() for line in proc.stdout.splitlines() if line.strip().startswith("{")]
    result = None
    for line in reversed(lines):
        try:
            obj = json.loads(line)
            if obj.get("type") == "result":
                result = obj
                break
        except json.JSONDecodeError:
            continue
    if proc.returncode != 0:
        raise RuntimeError(f"Quark CLI exited {proc.returncode}: {proc.stderr or proc.stdout}")
    if result is None:
        raise RuntimeError(f"Quark CLI returned no JSON result: {proc.stderr or proc.stdout}")
    if result.get("code") != 0:
        raise RuntimeError(f"Quark CLI error ({result.get('code')}): {result.get('msg')}")
    return result


def browse_dir(parent_fid: str, task_dir: Path) -> list[dict]:
    res = run_cli("browse", "--parent-fid", parent_fid, "--all", "--task-dir", str(task_dir))
    jsonl = Path(res["data"]["file_path"])
    if not jsonl.exists():
        return []
    items = []
    for line in jsonl.read_text(encoding="utf-8").splitlines():
        if line.strip():
            items.append(json.loads(line))
    return items


def find_or_create_folder(parent_fid: str, name: str, task_dir: Path, *, dry_run: bool) -> str | None:
    for item in browse_dir(parent_fid, task_dir):
        if item.get("filename") == name and str(item.get("file_type")) == "0":
            return item["fid"]
    if dry_run:
        print(f"Would create /{name}")
        return None
    created = run_cli("create-folder", "--dir-path", name, "--parent-fid", parent_fid)
    return created["data"]["fid"]


def main() -> int:
    parser = argparse.ArgumentParser(description="Clean old versions and sync WallArchivist-Upload to Quark Drive.")
    parser.add_argument("--source", type=Path, default=UPLOAD_DIR, help="Local staging folder to upload.")
    parser.add_argument("--dry-run", action="store_true", help="Show which old files would be archived and which files uploaded.")
    args = parser.parse_args()

    if not QUARK_CLI.exists():
        raise RuntimeError(f"Quark CLI not found at {QUARK_CLI}")
    if not args.source.exists():
        raise RuntimeError(f"Upload folder not found: {args.source}")

    local_files = sorted([p for p in args.source.iterdir() if p.is_file()], key=lambda p: p.name.lower())
    if not local_files:
        print(f"No files to upload in {args.source}")
        return 0

    local_names = {p.name.lower() for p in local_files}
    uploading_release = any(OLD_RELEASE_RE.match(p.name) for p in local_files)

    with tempfile.TemporaryDirectory(prefix="wallarchivist-quark-sync-") as tmp:
        task_dir = Path(tmp)
        public_fid = find_or_create_folder("0", PUBLIC_FOLDER_NAME, task_dir, dry_run=args.dry_run)
        archive_fid = find_or_create_folder("0", ARCHIVE_FOLDER_NAME, task_dir, dry_run=args.dry_run)

        existing = browse_dir(public_fid, task_dir) if public_fid else []
        stale = [
            item
            for item in existing
            if str(item.get("file_type")) != "0"
            and (
                (item.get("filename") or "").lower() in local_names
                or (uploading_release and OLD_RELEASE_RE.match(item.get("filename") or ""))
            )
        ]

        if stale:
            print(f"Archiving {len(stale)} old file(s) from /{PUBLIC_FOLDER_NAME} -> /{ARCHIVE_FOLDER_NAME}:")
            for item in stale:
                print(f"  - {item['filename']}")
            if not args.dry_run:
                run_cli("move", *[item["fid"] for item in stale], "--target-fid", archive_fid)
        else:
            print(f"No stale files to archive in /{PUBLIC_FOLDER_NAME}.")

        print(f"Uploading {len(local_files)} fresh file(s) to /{PUBLIC_FOLDER_NAME}:")
        for p in local_files:
            print(f"  + {p.name} ({p.stat().st_size:,} bytes)")
        if not args.dry_run:
            run_cli("upload", *[str(p) for p in local_files], "--parent-fid", public_fid)
            print("Quark Drive sync complete.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
