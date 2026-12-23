#!/usr/bin/env python3
"""
Fetch WallArchivist community classification submissions from a 163 / IMAP mailbox,
sanitize & validate them via WallArchivist.ClassificationChecks, and save valid
submissions into community/submissions/.

Security guardrails:
- Credentials are read ONLY from gitignored community/.mail-inbox.local.json
  or environment variables WALLARCHIVIST_IMAP_EMAIL / WALLARCHIVIST_IMAP_AUTH_CODE.
- Enforces RFC822.SIZE <= 12 MB before fetching full message bodies.
- Enforces bounded GZip decompression <= 8 MB (zip-bomb protection).
- Keeps sender addresses, display names and subject lines out of repository files.
"""

from __future__ import annotations

import argparse
import datetime as dt
import email
from email.header import decode_header
from email.message import Message
import gzip
import hashlib
import imaplib
import io
import json
import os
from pathlib import Path
import posixpath
import re
import shutil
import ssl
import subprocess
import tempfile
import zlib

REPO_ROOT = Path(__file__).resolve().parent.parent
COMMUNITY_DIR = REPO_ROOT / "community"
SUBMISSIONS_DIR = COMMUNITY_DIR / "submissions"
UPLOAD_STAGING_DIR = REPO_ROOT.parent / "WallArchivist-Upload"
DEFAULT_CONFIG_PATH = COMMUNITY_DIR / ".mail-inbox.local.json"
CHECKS_PROJECT = REPO_ROOT / "tools" / "WallArchivist.CommunityCli"

MAX_EMAIL_BYTES = 12 * 1024 * 1024
MAX_PAYLOAD_BYTES = 8 * 1024 * 1024
MAX_MIME_PARTS = 200
SUBPROCESS_TIMEOUT_SECONDS = 120

COMPACT_CODE_RE = re.compile(r"WALLARCHIVIST-(?:DELTA|PACK):v1:[A-Za-z0-9+/=\s]+", re.IGNORECASE)
RFC822_SIZE_RE = re.compile(rb"RFC822\.SIZE\s+(\d+)", re.IGNORECASE)
CTRL_CHARS_RE = re.compile(r"[\x00-\x1f\x7f-\x9f]+")
VERSION_RE = re.compile(r"^[0-9A-Za-z._-]{1,48}$")

GITHUB_BLOB_BASE = "https://github.com/cloverprof/wallpaper-collection-manager/blob/main"
GITHUB_RAW_BASE = "https://raw.githubusercontent.com/cloverprof/wallpaper-collection-manager/main"
MD_IMAGE_RE = re.compile(r"!\[([^\]]*)\]\(([^)]+)\)")
HTML_IMG_SRC_RE = re.compile(
    r'(<img\b[^>]*?(?<![\w-])src\s*=\s*)(["\'])([^"\']+)\2',
    re.IGNORECASE,
)
EXTERNAL_URL_SCHEME_RE = re.compile(r"^(?:[a-z][a-z0-9+.-]*:|//|#)", re.IGNORECASE)


def load_config(config_path: Path) -> dict[str, str | int]:
    cfg: dict[str, str | int] = {
        "imapHost": os.environ.get("WALLARCHIVIST_IMAP_HOST", "imap.163.com"),
        "imapPort": int(os.environ.get("WALLARCHIVIST_IMAP_PORT", "993")),
        "email": os.environ.get("WALLARCHIVIST_IMAP_EMAIL", ""),
        "authCode": os.environ.get("WALLARCHIVIST_IMAP_AUTH_CODE", ""),
    }
    if config_path.exists():
        data = json.loads(config_path.read_text(encoding="utf-8"))
        for key in ("imapHost", "imapPort", "email", "authCode"):
            if key in data and data[key]:
                cfg[key] = data[key]
    if not cfg["email"] or not cfg["authCode"]:
        raise RuntimeError(
            f"Missing IMAP credentials. Create {config_path} (gitignored) or set "
            "WALLARCHIVIST_IMAP_EMAIL and WALLARCHIVIST_IMAP_AUTH_CODE."
        )
    return cfg


def find_dotnet() -> tuple[str, dict[str, str]]:
    env = os.environ.copy()
    candidates = [
        shutil.which("dotnet"),
        "/opt/homebrew/bin/dotnet",
        "/usr/local/share/dotnet/dotnet",
        str(Path.home() / ".dotnet" / "dotnet"),
        str(Path.home() / "AppData" / "Local" / "CodexWallpaperDock" / "dotnet" / "dotnet.exe"),
    ]
    for cand in candidates:
        if not cand or not Path(cand).exists():
            continue
        try:
            probe = subprocess.run(
                [cand, "--list-sdks"],
                capture_output=True,
                text=True,
                timeout=10,
                check=False,
            )
            if probe.returncode == 0 and re.search(r"^10\.", probe.stdout, re.MULTILINE):
                resolved_dir = Path(cand).resolve().parent
                if (resolved_dir / "sdk").is_dir():
                    env["DOTNET_ROOT"] = str(resolved_dir)
                return cand, env
        except OSError:
            continue
    raise RuntimeError("Could not locate a working .NET SDK (need .NET 10 SDK).")


def decode_mime_header(value: str | None) -> str:
    if not value:
        return ""
    parts = []
    for chunk, charset in decode_header(value):
        if isinstance(chunk, bytes):
            parts.append(chunk.decode(charset or "utf-8", errors="replace"))
        else:
            parts.append(chunk)
    return "".join(parts).strip()


def sanitize_log_text(value: str, max_len: int = 48) -> str:
    cleaned = CTRL_CHARS_RE.sub(" ", value or "").strip().lstrip("-")
    if len(cleaned) > max_len:
        cleaned = cleaned[:max_len] + "..."
    return cleaned


def connect_imap(cfg: dict[str, str | int]) -> imaplib.IMAP4_SSL:
    if "ID" not in imaplib.Commands:
        imaplib.Commands["ID"] = ("AUTH",)
    ctx = ssl.create_default_context()
    client = imaplib.IMAP4_SSL(str(cfg["imapHost"]), int(cfg["imapPort"]), ssl_context=ctx, timeout=20)
    client.login(str(cfg["email"]), str(cfg["authCode"]))
    # NetEase 163 requires RFC 2971 IMAP ID before SELECT INBOX.
    contact = sanitize_imap_contact(str(cfg["email"]))
    id_payload = f'("name" "WallArchivist" "version" "1.0" "vendor" "WallArchivist" "contact" "{contact}")'
    client._simple_command("ID", id_payload)
    return client


def sanitize_imap_contact(value: str) -> str:
    cleaned = CTRL_CHARS_RE.sub("", value or "")
    cleaned = cleaned.replace("\\", "").replace('"', "").strip()
    return cleaned[:128]


def fetch_message_size(client: imaplib.IMAP4_SSL, uid_bytes: bytes) -> int | None:
    status, data = client.uid("FETCH", uid_bytes, "(RFC822.SIZE)")
    if status != "OK" or not data:
        return None
    for item in data:
        raw = item[0] if isinstance(item, tuple) else item
        if isinstance(raw, bytes):
            match = RFC822_SIZE_RE.search(raw)
            if match:
                return int(match.group(1))
    return None


def decompress_gzip_bounded(raw: bytes, max_bytes: int = MAX_PAYLOAD_BYTES) -> bytes:
    out = bytearray()
    with gzip.GzipFile(fileobj=io.BytesIO(raw), mode="rb") as gz:
        while True:
            chunk = gz.read(16 * 1024)
            if not chunk:
                break
            out.extend(chunk)
            if len(out) > max_bytes:
                raise ValueError(f"Decompressed GZip payload exceeds {max_bytes // (1024 * 1024)} MB limit")
    return bytes(out)


def decode_bytes_auto(raw: bytes) -> str:
    if len(raw) > MAX_PAYLOAD_BYTES:
        raise ValueError(f"Attachment exceeds {MAX_PAYLOAD_BYTES // (1024 * 1024)} MB limit")
    if raw[:2] == b"\x1f\x8b":
        raw = decompress_gzip_bounded(raw, MAX_PAYLOAD_BYTES)
    for enc in ("utf-8-sig", "utf-8", "gb18030", "latin-1"):
        try:
            return raw.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", errors="replace")


def extract_candidate_payloads(msg: Message) -> list[tuple[str, str]]:
    """Return list of (source_label, raw_text) candidates from attachments or plain text body."""
    candidates: list[tuple[str, str]] = []
    text_bodies: list[str] = []
    text_body_bytes = 0
    part_count = 0

    for part in msg.walk():
        part_count += 1
        if part_count > MAX_MIME_PARTS:
            raise ValueError(f"email exceeds maximum MIME part limit ({MAX_MIME_PARTS})")
        if part.is_multipart():
            continue
        disp = (part.get("Content-Disposition") or "").lower()
        filename = sanitize_log_text(decode_mime_header(part.get_filename()), max_len=64)
        ctype = (part.get_content_type() or "").lower()
        payload = part.get_payload(decode=True)
        if not payload:
            continue

        if filename or "attachment" in disp:
            lower_name = filename.lower()
            if lower_name.endswith((".json", ".json.gz", ".gz", ".txt", ".md")) or "json" in ctype:
                try:
                    text = decode_bytes_auto(payload)
                except (ValueError, OSError, EOFError, zlib.error) as err:
                    raise ValueError("unreadable or oversized submission attachment") from err
                if looks_like_submission(text):
                    candidates.append(("attachment", text))
                elif lower_name.endswith((".json", ".json.gz", ".gz")) or "json" in ctype:
                    raise ValueError("unrecognized classification attachment")
            continue

        if ctype == "text/plain":
            if text_body_bytes + len(payload) > MAX_PAYLOAD_BYTES:
                raise ValueError("combined text body exceeds payload size limit")
            text_body_bytes += len(payload)
            charset = part.get_content_charset() or "utf-8"
            try:
                text_bodies.append(payload.decode(charset, errors="replace"))
            except LookupError:
                text_bodies.append(payload.decode("utf-8", errors="replace"))

    if not candidates and text_bodies:
        combined_body = "\n".join(text_bodies).strip()
        if len(combined_body.encode("utf-8")) <= MAX_PAYLOAD_BYTES and looks_like_submission(combined_body):
            candidates.append(("body", combined_body))

    return candidates


def looks_like_submission(text: str) -> bool:
    if not text:
        return False
    if COMPACT_CODE_RE.search(text):
        return True
    if "{" in text and "}" in text:
        lower = text.lower()
        return any(
            marker in lower
            for marker in (
                '"items"',
                '"works"',
                '"scenery"',
                "wallarchivist-community-submission-v1",
                "wallarchivist-share-pack-v1",
            )
        )
    return False


def resolve_repo_relative_image(target: str, *, is_readme: bool) -> str | None:
    """Resolve a repo-relative image reference from README.md or docs/*.md to a normalized POSIX path."""
    stripped = target.strip()
    if not stripped or EXTERNAL_URL_SCHEME_RE.match(stripped):
        return None
    suffix_idx = len(stripped)
    for sep in ("?", "#"):
        idx = stripped.find(sep)
        if idx != -1 and idx < suffix_idx:
            suffix_idx = idx
    path_part = stripped[:suffix_idx].replace("\\", "/")
    query_or_frag = stripped[suffix_idx:]
    if not path_part:
        return None
    if path_part.startswith("/"):
        joined = path_part.lstrip("/")
    elif is_readme:
        joined = path_part
    else:
        joined = posixpath.join("docs", path_part)
    normalized = posixpath.normpath(joined)
    if normalized in ("", ".") or normalized == ".." or normalized.startswith("../"):
        return None
    return normalized + query_or_frag


def rewrite_staged_markdown(
    text: str,
    *,
    is_readme: bool,
    blob_base: str = GITHUB_BLOB_BASE,
    raw_base: str = GITHUB_RAW_BASE,
) -> str:
    """Rewrite relative image and document links to GitHub raw/blob URLs for upload staging."""
    raw_root = raw_base.rstrip("/")
    blob_root = blob_base.rstrip("/")

    def _rewrite_md_image(match: re.Match[str]) -> str:
        alt, raw_target = match.group(1), match.group(2)
        target_match = re.match(r"^(\s*)(<[^>]+>|\S+)(.*)$", raw_target, re.DOTALL)
        if not target_match:
            return match.group(0)
        lead, dest, tail = target_match.group(1), target_match.group(2), target_match.group(3)
        wrapped = dest.startswith("<") and dest.endswith(">")
        inner_dest = dest[1:-1] if wrapped else dest
        resolved = resolve_repo_relative_image(inner_dest, is_readme=is_readme)
        if resolved is None:
            return match.group(0)
        rewritten = f"<{raw_root}/{resolved}>" if wrapped else f"{raw_root}/{resolved}"
        return f"![{alt}]({lead}{rewritten}{tail})"

    def _rewrite_html_img(match: re.Match[str]) -> str:
        prefix, quote, src = match.group(1), match.group(2), match.group(3)
        resolved = resolve_repo_relative_image(src, is_readme=is_readme)
        if resolved is None:
            return match.group(0)
        return f"{prefix}{quote}{raw_root}/{resolved}{quote}"

    text = MD_IMAGE_RE.sub(_rewrite_md_image, text)
    text = HTML_IMG_SRC_RE.sub(_rewrite_html_img, text)
    if is_readme:
        text = re.sub(
            r"(?<!!)\[([^\]]+)\]\((?!https?://|mailto:|#)([^)]+)\)",
            rf"[\1]({blob_root}/\2)",
            text,
        )
    else:
        text = re.sub(
            r"(?<!!)\[([^\]]+)\]\(\.\./([^)]+)\)",
            rf"[\1]({blob_root}/\2)",
            text,
        )
    return text


def main() -> int:
    parser = argparse.ArgumentParser(description="Fetch WallArchivist community submissions via IMAP.")
    parser.add_argument("--config", type=Path, default=DEFAULT_CONFIG_PATH, help="Path to local gitignored IMAP JSON config.")
    parser.add_argument("--dry-run", action="store_true", help="Inspect unread messages without writing files or marking read.")
    parser.add_argument("--all", action="store_true", help="Scan ALL messages in INBOX instead of only UNSEEN.")
    parser.add_argument("--build", action="store_true", help="Run --build-community after importing new submissions.")
    parser.add_argument("--sync-assets", action="store_true", help="Also copy rebuilt community-classification.json to WallArchivist/Assets/ClassificationRules.json.")
    parser.add_argument("--version", type=str, default=None, help="Optional explicit version when --build is set.")
    args = parser.parse_args()

    if args.version and not VERSION_RE.match(args.version):
        raise ValueError("Invalid --version format (allowed: 1-48 chars of A-Za-z0-9._-).")

    cfg = load_config(args.config)
    dotnet, dotnet_env = find_dotnet()

    client = connect_imap(cfg)
    try:
        status, select_data = client.select("INBOX", readonly=args.dry_run)
        if status != "OK":
            raise RuntimeError(f"IMAP SELECT INBOX failed: {status} {select_data}")

        total_in_inbox = select_data[0].decode("ascii", errors="ignore") if select_data and select_data[0] else "?"
        criteria = "ALL" if args.all else "UNSEEN"
        status, search_data = client.uid("SEARCH", None, criteria)
        if status != "OK":
            raise RuntimeError(f"IMAP UID SEARCH {criteria} failed: {status} {search_data}")

        uids = search_data[0].split() if search_data and search_data[0] else []
        print(f"Connected to {cfg['imapHost']} as {cfg['email']} (INBOX total={total_in_inbox}, matched {criteria}={len(uids)}).")

        imported_files: list[Path] = []
        skipped = 0
        failed = 0

        for uid_bytes in uids:
            uid = uid_bytes.decode("ascii", errors="ignore")
            msg_size = fetch_message_size(client, uid_bytes)
            if msg_size is None:
                failed += 1
                print(f"[REJECTED] UID {uid} | unable to verify message size")
                continue
            if msg_size > MAX_EMAIL_BYTES:
                skipped += 1
                print(f"[SKIP] UID {uid} | oversized email ({msg_size:,} bytes > {MAX_EMAIL_BYTES:,} limit)")
                continue

            # RFC822 fetch sets \Seen before the payload has passed validation.
            status, msg_data = client.uid("FETCH", uid_bytes, "(BODY.PEEK[])")
            if status != "OK" or not msg_data or not isinstance(msg_data[0], tuple):
                failed += 1
                continue
            msg = email.message_from_bytes(msg_data[0][1])
            message_key = hashlib.sha256(msg_data[0][1]).hexdigest()[:20]
            try:
                candidates = extract_candidate_payloads(msg)
            except (ValueError, LookupError) as err:
                failed += 1
                print(f"[REJECTED] UID {uid} | {sanitize_log_text(str(err))}")
                continue

            if not candidates:
                skipped += 1
                print(f"[SKIP] UID {uid} | no classification payload detected")
                continue

            print(f"[MAIL] UID {uid} | payloads={len(candidates)}")
            if args.dry_run:
                for label, raw_text in candidates:
                    print(f"  - candidate {label} ({len(raw_text):,} chars)")
                continue

            SUBMISSIONS_DIR.mkdir(parents=True, exist_ok=True)
            today = dt.datetime.now().strftime("%Y-%m-%d")
            all_succeeded = True

            for idx, (label, raw_text) in enumerate(candidates, start=1):
                suffix = f"-{idx}" if len(candidates) > 1 else ""
                out_path = SUBMISSIONS_DIR / f"{today}-mail-{message_key}{suffix}.json"
                if any(SUBMISSIONS_DIR.glob(f"*-mail-{message_key}{suffix}.json")):
                    print(f"  [SKIP] UID {uid} candidate {idx} already imported")
                    continue
                with tempfile.NamedTemporaryFile("w", encoding="utf-8", suffix=".txt", delete=False) as tmp:
                    tmp.write(raw_text)
                    tmp_path = Path(tmp.name)
                pending = out_path.with_suffix(".tmp")
                try:
                    cmd = [
                        dotnet,
                        "run",
                        "--project",
                        str(CHECKS_PROJECT),
                        "-c",
                        "Release",
                        "--",
                        "--sanitize-submission",
                        str(tmp_path),
                        str(pending),
                        "--baseline",
                        str(COMMUNITY_DIR / "community-classification.json"),
                        "--contributor",
                        "Anonymous",
                        "--note",
                        f"Email submission ({label})",
                    ]
                    proc = subprocess.run(cmd, cwd=str(REPO_ROOT), env=dotnet_env, capture_output=True,
                                          text=True, encoding="utf-8", errors="replace",
                                          timeout=SUBPROCESS_TIMEOUT_SECONDS)
                    if proc.returncode == 0 and pending.exists():
                        pending.replace(out_path)
                        imported_files.append(out_path)
                        print(f"  [OK] Imported {out_path.name}")
                    else:
                        all_succeeded = False
                        failed += 1
                        err_summary = sanitize_log_text(proc.stderr or proc.stdout, max_len=200)
                        print(f"  [REJECTED] {label}: {err_summary}")
                finally:
                    tmp_path.unlink(missing_ok=True)
                    pending.unlink(missing_ok=True)

            if all_succeeded:
                status, _ = client.uid("STORE", uid_bytes, "+FLAGS", r"(\Seen)")
                if status != "OK":
                    failed += 1
                    print(f"[WARNING] UID {uid} | could not mark imported message as read")

        print(f"Done. imported={len(imported_files)}, skipped_non_submission={skipped}, rejected={failed}.")

        if failed:
            return 1
        if args.build and not args.dry_run:
            build_cmd = [
                dotnet,
                "run",
                "--project",
                str(CHECKS_PROJECT),
                "-c",
                "Release",
                "--",
                "--build-community",
                str(COMMUNITY_DIR),
            ]
            if args.version:
                build_cmd.extend(["--version", args.version])
            proc = subprocess.run(build_cmd, cwd=str(REPO_ROOT), env=dotnet_env, check=False,
                                  timeout=SUBPROCESS_TIMEOUT_SECONDS)
            if proc.returncode != 0:
                return proc.returncode
            if args.sync_assets:
                shutil.copy2(
                    COMMUNITY_DIR / "community-classification.json",
                    REPO_ROOT / "WallArchivist" / "Assets" / "ClassificationRules.json",
                )
                print("Synced community-classification.json -> WallArchivist/Assets/ClassificationRules.json")
            UPLOAD_STAGING_DIR.mkdir(parents=True, exist_ok=True)
            shutil.copy2(COMMUNITY_DIR / "community-classification.json", UPLOAD_STAGING_DIR / "community-classification.json")
            shutil.copy2(COMMUNITY_DIR / "manifest.json", UPLOAD_STAGING_DIR / "manifest.json")
            for src_rel, dst_name, is_readme in (
                ("docs/AI-Classification-Tutorial.md", "AI-Classification-Tutorial.md", False),
                ("docs/AI-Classification.md", "AI-Classification.md", False),
                ("docs/Community-Classification.md", "Community-Classification.md", False),
                ("docs/library-classification.md", "library-classification.md", False),
                ("docs/User-Guide.md", "User-Guide.md", False),
                ("docs/User-Guide.en.md", "User-Guide.en.md", False),
                ("README.md", "使用说明-README.md", True),
            ):
                src_file = REPO_ROOT / src_rel
                if src_file.exists():
                    text = src_file.read_text(encoding="utf-8")
                    text = rewrite_staged_markdown(text, is_readme=is_readme)
                    (UPLOAD_STAGING_DIR / dst_name).write_text(text, encoding="utf-8")
            print(f"Synced latest community pack & guides -> {UPLOAD_STAGING_DIR}")
            print("Review newly added works/conflicts and run `git diff --stat` before pushing or uploading.")
        return 0
    finally:
        try:
            client.logout()
        except Exception:
            pass


if __name__ == "__main__":
    raise SystemExit(main())
