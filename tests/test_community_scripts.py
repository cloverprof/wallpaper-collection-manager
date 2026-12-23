"""Offline checks. Only the real local .NET sanitizer runs outside this process."""
from contextlib import redirect_stdout
from email.message import EmailMessage
import io
import json
from pathlib import Path
import runpy
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch


SCRIPTS = Path(__file__).resolve().parents[1] / "scripts"


class CommunityScripts(unittest.TestCase):
    def setUp(self):
        workspace = TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name)
        self.client = Mock()
        self.client.select.return_value = ("OK", [b"1"])
        self.mail = runpy.run_path(str(SCRIPTS / "fetch-community-mail.py"))["main"]
        self.mail.__globals__.update(
            load_config=lambda _: {"email": "test@example.invalid", "imapHost": "offline"},
            connect_imap=lambda _: self.client,
            SUBMISSIONS_DIR=self.root / "submissions",
            COMMUNITY_DIR=self.root,
            UPLOAD_STAGING_DIR=self.root / "staging",
        )

    def receive(self, payload, *args, known_size=True, broken_attachment=False):
        mail = EmailMessage()
        mail["From"] = "PrivateSender <PrivateMailbox@example.invalid>"
        mail["Subject"] = "PrivateSubject"
        mail.set_content(payload)
        if broken_attachment:
            mail.add_attachment(b'{"works":[]}', maintype="application", subtype="json", filename="valid.json")
            mail.add_attachment(b"\x1f\x8b", maintype="application", subtype="gzip", filename="broken.json.gz")
        body = mail.as_bytes()
        self.commands = []

        def uid(cmd, *params):
            self.commands.append(cmd)
            if cmd == "SEARCH":
                return "OK", [b"17"]
            if cmd == "STORE":
                self.assertEqual(params, (b"17", "+FLAGS", r"(\Seen)"))
                return "OK", []
            self.assertEqual(cmd, "FETCH")
            if params[1] == "(RFC822.SIZE)":
                return "OK", [f"RFC822.SIZE {len(body)}".encode()] if known_size else []
            self.assertEqual(params[1], "(BODY.PEEK[])")
            return "OK", [(b"17", body)]

        self.client.uid.side_effect = uid
        with patch.object(sys, "argv", ["fetch", *args]), redirect_stdout(io.StringIO()) as log:
            result = self.mail()
        self.assertNotIn("private", log.getvalue().lower())
        return result

    def test_anonymous_import_and_replay(self):
        payload = '{"version":1,"works":[{"id":"sample","name":"Sample"}],"scenery":[]}'
        self.assertEqual(self.receive(payload), 0)
        self.assertEqual(self.commands[-1], "STORE")
        output, = (self.root / "submissions").glob("*.json")
        original = output.read_text(encoding="utf-8")
        self.assertNotIn("private", (output.name + original).lower())
        self.assertEqual(json.loads(original)["contributor"], "Anonymous")
        self.assertEqual(self.receive(payload, "--all"), 0)
        self.assertEqual(list(output.parent.iterdir()), [output])
        self.assertEqual(output.read_text(encoding="utf-8"), original)

    def test_rejected_submission_stays_unread(self):
        self.assertEqual(self.receive('{"works": invalid}', "--build"), 1)
        self.assertNotIn("STORE", self.commands)
        self.assertFalse(list(self.root.rglob("*.json")))

    def test_damaged_attachment_does_not_mark_partial_import_read(self):
        self.assertEqual(self.receive("two files", "--build", broken_attachment=True), 1)
        self.assertNotIn("STORE", self.commands)
        self.assertFalse(list(self.root.iterdir()))

    def test_size_must_be_verified(self):
        self.assertEqual(self.receive("anything", known_size=False), 1)
        self.assertEqual(self.commands, ["SEARCH", "FETCH"])

    def test_mail_dry_run(self):
        self.assertEqual(self.receive('{"works":[]}', "--dry-run", "--build"), 0)
        self.client.select.assert_called_once_with("INBOX", readonly=True)
        self.assertNotIn("STORE", self.commands)
        self.assertFalse(list(self.root.iterdir()))

    def test_quark_dry_run_with_missing_folders_and_existing_files(self):
        sync = runpy.run_path(str(SCRIPTS / "sync-quark-release.py"))["main"]
        (self.root / "manifest.json").write_text("{}", encoding="utf-8")
        cli = Mock(side_effect=AssertionError("unexpected write"))
        sync.__globals__.update(QUARK_CLI=Path(__file__), run_cli=cli)
        folders = [{"filename": name, "file_type": "0", "fid": name}
                   for name in ("WallArchivist", "WallArchivist-旧版归档")]
        for listing in ([], folders):
            sync.__globals__["browse_dir"] = lambda fid, _: listing if fid == "0" else [
                {"filename": "manifest.json", "file_type": "1", "fid": "old"}]
            with patch.object(sys, "argv", ["sync", "--source", str(self.root), "--dry-run"]):
                with redirect_stdout(io.StringIO()) as log:
                    self.assertEqual(sync(), 0)
            self.assertIn("Archiving 1" if listing else "Would create", log.getvalue())
            cli.assert_not_called()

    def test_quark_archives_both_old_setup_exe_and_portable_zip(self):
        mod = runpy.run_path(str(SCRIPTS / "sync-quark-release.py"))
        sync = mod["main"]
        (self.root / "WallArchivist-Setup-1.0.0-win-x64.exe").write_bytes(b"exe")
        (self.root / "WallArchivist-Setup-1.0.0-win-x64.exe.sha256").write_text("abc", encoding="utf-8")
        (self.root / "WallArchivist-1.0.0-win-x64.zip").write_bytes(b"zip")
        (self.root / "WallArchivist-1.0.0-win-x64.zip.sha256").write_text("def", encoding="utf-8")
        cli = Mock(side_effect=AssertionError("unexpected write"))
        sync.__globals__.update(QUARK_CLI=Path(__file__), run_cli=cli)
        folders = [{"filename": name, "file_type": "0", "fid": name}
                   for name in ("WallArchivist", "WallArchivist-旧版归档")]
        remote_files = [
            {"filename": "WallArchivist-Setup-0.9.0-win-x64.exe", "file_type": "1", "fid": "f1"},
            {"filename": "WallArchivist-Setup-0.9.0-win-x64.exe.sha256", "file_type": "1", "fid": "f2"},
            {"filename": "WallArchivist-0.7.0-win-x64.zip", "file_type": "1", "fid": "f3"},
            {"filename": "WallArchivist-0.7.0-win-x64.zip.sha256", "file_type": "1", "fid": "f4"},
            {"filename": "keep-unrelated.txt", "file_type": "1", "fid": "f5"},
        ]
        sync.__globals__["browse_dir"] = lambda fid, _: folders if fid == "0" else remote_files
        with patch.object(sys, "argv", ["sync", "--source", str(self.root), "--dry-run"]):
            with redirect_stdout(io.StringIO()) as log:
                self.assertEqual(sync(), 0)
        output = log.getvalue()
        self.assertIn("Archiving 4 old file(s)", output)
        self.assertIn("WallArchivist-Setup-0.9.0-win-x64.exe", output)
        self.assertIn("WallArchivist-Setup-0.9.0-win-x64.exe.sha256", output)
        self.assertIn("WallArchivist-0.7.0-win-x64.zip", output)
        self.assertIn("WallArchivist-0.7.0-win-x64.zip.sha256", output)
        self.assertNotIn("keep-unrelated.txt", output)
        cli.assert_not_called()

    def test_gzip_bomb_attachment_rejected(self):
        import gzip
        mod = runpy.run_path(str(SCRIPTS / "fetch-community-mail.py"))
        bomb = gzip.compress(b"A" * (9 * 1024 * 1024), compresslevel=9)
        with self.assertRaises(ValueError):
            mod["decompress_gzip_bounded"](bomb)

    def test_mime_part_bomb_rejected(self):
        mod = runpy.run_path(str(SCRIPTS / "fetch-community-mail.py"))
        msg = EmailMessage()
        msg.make_mixed()
        for i in range(205):
            msg.add_attachment(b"x", maintype="text", subtype="plain", filename=f"p{i}.bin")
        with self.assertRaises(ValueError):
            mod["extract_candidate_payloads"](msg)

    def test_multipart_combined_text_body_limit(self):
        mod = runpy.run_path(str(SCRIPTS / "fetch-community-mail.py"))
        msg = EmailMessage()
        msg.make_mixed()
        chunk = "A" * (5 * 1024 * 1024)
        msg.attach(EmailMessage())
        for _ in range(2):
            part = EmailMessage()
            part.set_content(chunk)
            msg.attach(part)
        with self.assertRaises(ValueError):
            mod["extract_candidate_payloads"](msg)

    def test_imap_contact_injection_sanitized(self):
        mod = runpy.run_path(str(SCRIPTS / "fetch-community-mail.py"))
        cleaned = mod["sanitize_imap_contact"]('user@example.com"\r\nA002 LOGOUT\\')
        self.assertNotIn("\r", cleaned)
        self.assertNotIn("\n", cleaned)
        self.assertNotIn('"', cleaned)
        self.assertNotIn("\\", cleaned)
        self.assertEqual(cleaned, "user@example.comA002 LOGOUT")

    def test_readme_staging_rewrites_media_screenshots_and_logo_urls(self):
        mod = runpy.run_path(str(SCRIPTS / "fetch-community-mail.py"))
        rewrite = mod["rewrite_staged_markdown"]
        raw_base = mod["GITHUB_RAW_BASE"]
        blob_base = mod["GITHUB_BLOB_BASE"]
        sample = "\n".join([
            '<img src="WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />',
            "<img alt='Gallery' src='docs/media/v10-studio-gpu-fx.png' width='600' />",
            '<img data-src="docs/media/ignored.png" src="./docs/media/v10-dock-sidebar.png" />',
            '<img src="https://example.com/external-logo.png" />',
            '<img src="http://example.com/legacy-logo.png" />',
            "![Main](docs/media/v10-main-gallery.png)",
            "![Legacy](docs/screenshots/v05-export.png)",
            "![Icon](WallArchivist/Assets/Icons/WallArchivist.png)",
            "![Badge](https://img.shields.io/badge/License-MIT-16a34a.svg)",
            "![HttpImg](http://example.com/preview.png)",
            "[User Guide](docs/User-Guide.md)",
            "[Section](#overview)",
        ])
        rewritten = rewrite(sample, is_readme=True)
        self.assertIn(f'<img src="{raw_base}/WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />', rewritten)
        self.assertIn(f"<img alt='Gallery' src='{raw_base}/docs/media/v10-studio-gpu-fx.png' width='600' />", rewritten)
        self.assertIn(f'<img data-src="docs/media/ignored.png" src="{raw_base}/docs/media/v10-dock-sidebar.png" />', rewritten)
        self.assertIn('<img src="https://example.com/external-logo.png" />', rewritten)
        self.assertIn('<img src="http://example.com/legacy-logo.png" />', rewritten)
        self.assertIn(f"![Main]({raw_base}/docs/media/v10-main-gallery.png)", rewritten)
        self.assertIn(f"![Legacy]({raw_base}/docs/screenshots/v05-export.png)", rewritten)
        self.assertIn(f"![Icon]({raw_base}/WallArchivist/Assets/Icons/WallArchivist.png)", rewritten)
        self.assertIn("![Badge](https://img.shields.io/badge/License-MIT-16a34a.svg)", rewritten)
        self.assertIn("![HttpImg](http://example.com/preview.png)", rewritten)
        self.assertIn(f"[User Guide]({blob_base}/docs/User-Guide.md)", rewritten)
        self.assertIn("[Section](#overview)", rewritten)

    def test_docs_staging_rewrites_media_screenshots_and_parent_img(self):
        mod = runpy.run_path(str(SCRIPTS / "fetch-community-mail.py"))
        rewrite = mod["rewrite_staged_markdown"]
        raw_base = mod["GITHUB_RAW_BASE"]
        blob_base = mod["GITHUB_BLOB_BASE"]
        sample = "\n".join([
            '<img src="../WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />',
            '<img src="media/v10-workshop-browser.png" width="720" />',
            '<img src="https://example.com/keep.png" />',
            "![Main](media/v10-main-gallery.png)",
            "![Export](screenshots/v05-export.png)",
            "![Escape](../../outside.png)",
            "![External](http://example.com/pic.png)",
            "[简体中文](../README.md)",
            "[User Guide](User-Guide.en.md)",
        ])
        rewritten = rewrite(sample, is_readme=False)
        self.assertIn(f'<img src="{raw_base}/WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />', rewritten)
        self.assertIn(f'<img src="{raw_base}/docs/media/v10-workshop-browser.png" width="720" />', rewritten)
        self.assertIn('<img src="https://example.com/keep.png" />', rewritten)
        self.assertIn(f"![Main]({raw_base}/docs/media/v10-main-gallery.png)", rewritten)
        self.assertIn(f"![Export]({raw_base}/docs/screenshots/v05-export.png)", rewritten)
        self.assertIn("![Escape](../../outside.png)", rewritten)
        self.assertIn("![External](http://example.com/pic.png)", rewritten)
        self.assertIn(f"[简体中文]({blob_base}/README.md)", rewritten)
        self.assertIn("[User Guide](User-Guide.en.md)", rewritten)

    def test_build_stages_rewritten_readme_and_docs(self):
        fake_repo = self.root / "repo"
        (fake_repo / "docs").mkdir(parents=True)
        (fake_repo / "README.md").write_text(
            "\n".join([
                '<img src="WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />',
                "![Main](docs/media/v10-main-gallery.png)",
                "![Legacy](docs/screenshots/v05-export.png)",
                "![Badge](https://img.shields.io/badge/a-b.svg)",
            ]),
            encoding="utf-8",
        )
        (fake_repo / "docs" / "AI-Classification-Tutorial.md").write_text(
            "\n".join([
                "![Export](screenshots/v05-export.png)",
                "![Workshop](media/v10-workshop-browser.png)",
                '<img src="../WallArchivist/Assets/Icons/WallArchivist.png" width="64" />',
                "![External](http://example.com/a.png)",
            ]),
            encoding="utf-8",
        )
        (self.root / "community-classification.json").write_text("{}", encoding="utf-8")
        (self.root / "manifest.json").write_text("{}", encoding="utf-8")
        self.client.uid.return_value = ("OK", [b""])
        self.mail.__globals__.update(
            REPO_ROOT=fake_repo,
            find_dotnet=lambda: ("dotnet", {}),
        )
        fake_proc = Mock(returncode=0)
        with patch.object(sys, "argv", ["fetch", "--build"]), \
             patch("subprocess.run", return_value=fake_proc), \
             redirect_stdout(io.StringIO()):
            self.assertEqual(self.mail(), 0)

        raw_base = self.mail.__globals__["GITHUB_RAW_BASE"]
        staged_readme = (self.root / "staging" / "使用说明-README.md").read_text(encoding="utf-8")
        self.assertIn(f'<img src="{raw_base}/WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />', staged_readme)
        self.assertIn(f"![Main]({raw_base}/docs/media/v10-main-gallery.png)", staged_readme)
        self.assertIn(f"![Legacy]({raw_base}/docs/screenshots/v05-export.png)", staged_readme)
        self.assertIn("![Badge](https://img.shields.io/badge/a-b.svg)", staged_readme)

        staged_doc = (self.root / "staging" / "AI-Classification-Tutorial.md").read_text(encoding="utf-8")
        self.assertIn(f"![Export]({raw_base}/docs/screenshots/v05-export.png)", staged_doc)
        self.assertIn(f"![Workshop]({raw_base}/docs/media/v10-workshop-browser.png)", staged_doc)
        self.assertIn(f'<img src="{raw_base}/WallArchivist/Assets/Icons/WallArchivist.png" width="64" />', staged_doc)
        self.assertIn("![External](http://example.com/a.png)", staged_doc)


if __name__ == "__main__":
    unittest.main()
