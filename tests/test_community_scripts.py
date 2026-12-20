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


if __name__ == "__main__":
    unittest.main()
