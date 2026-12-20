using System.IO;
using System.IO.Compression;
using System.Text;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class InstallerUpdaterChecks
{
    internal static void Run(Action<bool, string> check)
    {
        RunSemVerChecks(check);
        RunReleaseParsingChecks(check);
        RunSha256AndZipSafetyChecks(check);
        RunPreservedFileAndSwapperChecks(check);
        RunDiagnosticsPrivacyAndCrashLogChecks(check);
        Console.WriteLine("Installer, updater & diagnostics checks passed (5 suites).");
    }

    private static void RunSemVerChecks(Action<bool, string> check)
    {
        check(AppSemVer.TryParse("0.7.0", out var v070)
            && AppSemVer.TryParse("v0.8.0", out var v080)
            && AppSemVer.TryParse("0.7.0.0", out var v070Four)
            && v070 < v080
            && v070 == v070Four
            && v070.CompareTo(v070Four) == 0,
            "SemVer parses v-prefixed and 4-part assembly zero-revision versions and compares 0.7.0 < 0.8.0");

        check(AppSemVer.TryParse("v1.0.0-alpha", out var alpha)
            && AppSemVer.TryParse("v1.0.0-alpha.1", out var alpha1)
            && AppSemVer.TryParse("v1.0.0-beta.1", out var beta1)
            && AppSemVer.TryParse("v1.0.0-beta.2", out var beta2)
            && AppSemVer.TryParse("v1.0.0-beta.11", out var beta11)
            && AppSemVer.TryParse("v1.0.0-rc.1", out var rc1)
            && AppSemVer.TryParse("1.0.0", out var stable)
            && alpha < alpha1 && alpha1 < beta1 && beta1 < beta2 && beta2 < beta11 && beta11 < rc1 && rc1 < stable,
            "SemVer orders prerelease tags strictly before stable 1.0.0 with numeric identifier comparison");

        check(AppSemVer.TryParse("1.2.3+build.1", out var b1)
            && AppSemVer.TryParse("1.2.3+build.99", out var b2)
            && b1 == b2,
            "SemVer ignores build metadata in equality and ordering");

        string[] malformed = ["", "   ", "abc", "1.2", "v1.2.x", "-1.0.0", "1.0.0.5", "01.2.3", new string('1', 80)];
        check(malformed.All(raw => !AppSemVer.TryParse(raw, out _)),
            "SemVer rejects malformed, negative, partial, and oversized version strings");

        var current = AppUpdateService.GetCurrentVersion();
        check(current.Major >= 0 && (current.Major > 0 || current.Minor > 0 || current.Patch > 0),
            "Current app version resolves cleanly from assembly metadata");
    }

    private static void RunReleaseParsingChecks(Action<bool, string> check)
    {
        const string releaseJson = """
        {
          "tag_name": "v0.8.0",
          "name": "WallArchivist v0.8.0",
          "draft": false,
          "prerelease": false,
          "html_url": "https://github.com/cloverprof/wallpaper-collection-manager/releases/tag/v0.8.0",
          "published_at": "2026-12-20T08:00:00Z",
          "body": "### What's New\n![banner](https://example.com/pic.png)\n- **One-click installer** for Windows\n- Lossless in-app updater\n- Sanitized diagnostics",
          "assets": [
            {
              "name": "WallArchivist-0.8.0-win-x64.zip",
              "browser_download_url": "https://github.com/cloverprof/wallpaper-collection-manager/releases/download/v0.8.0/WallArchivist-0.8.0-win-x64.zip",
              "size": 123456789
            },
            {
              "name": "WallArchivist-0.8.0-win-x64.zip.sha256",
              "browser_download_url": "https://github.com/cloverprof/wallpaper-collection-manager/releases/download/v0.8.0/WallArchivist-0.8.0-win-x64.zip.sha256",
              "size": 98
            },
            {
              "name": "WallArchivist-Setup-0.8.0-win-x64.exe",
              "browser_download_url": "https://github.com/cloverprof/wallpaper-collection-manager/releases/download/v0.8.0/WallArchivist-Setup-0.8.0-win-x64.exe",
              "size": 98765432
            },
            {
              "name": "WallArchivist-Setup-0.8.0-win-x64.exe.sha256",
              "browser_download_url": "https://github.com/cloverprof/wallpaper-collection-manager/releases/download/v0.8.0/WallArchivist-Setup-0.8.0-win-x64.exe.sha256",
              "size": 104
            },
            {
              "name": "Evil-0.8.0-win-x64.zip",
              "browser_download_url": "https://evil.example.com/Evil-0.8.0-win-x64.zip",
              "size": 999
            }
          ]
        }
        """;

        var parsed = AppUpdateService.ParseLatestReleaseJson(releaseJson);
        check(parsed is not null
            && parsed.TagName == "v0.8.0"
            && parsed.Version == new AppSemVer(0, 8, 0)
            && parsed.HasPortablePayload
            && parsed.HasInstallerPayload
            && parsed.PortableZipAsset?.Name == "WallArchivist-0.8.0-win-x64.zip"
            && parsed.PortableZipSha256Asset?.Name == "WallArchivist-0.8.0-win-x64.zip.sha256"
            && parsed.InstallerAsset?.Name == "WallArchivist-Setup-0.8.0-win-x64.exe"
            && parsed.InstallerSha256Asset?.Name == "WallArchivist-Setup-0.8.0-win-x64.exe.sha256",
            "GitHub release JSON matches portable zip, sha256, and Setup.exe assets accurately");

        string notesPreview = AppUpdateService.FormatReleaseNotesPreview(parsed!.Body);
        check(notesPreview.Contains("One-click installer", StringComparison.Ordinal)
            && !notesPreview.Contains("![banner]", StringComparison.Ordinal)
            && !notesPreview.Contains("**", StringComparison.Ordinal),
            "Changelog preview strips image links and markdown noise concisely");

        const string draftJson = """{"tag_name":"v9.9.9","draft":true,"assets":[]}""";
        check(AppUpdateService.ParseLatestReleaseJson(draftJson) is null,
            "Draft releases are ignored");

        const string untrustedOnlyJson = """
        {
          "tag_name": "v0.8.1",
          "html_url": "http://insecure.example.com/release",
          "assets": [
            { "name": "WallArchivist-0.8.1-win-x64.zip", "browser_download_url": "https://attacker.example.com/a.zip", "size": 100 }
          ]
        }
        """;
        var untrusted = AppUpdateService.ParseLatestReleaseJson(untrustedOnlyJson);
        check(untrusted is not null
            && untrusted.PortableZipAsset is null
            && untrusted.HtmlUrl == AppUpdateService.ReleasesPageUrl,
            "Untrusted download hosts and non-HTTPS html_url are rejected cleanly");

        // 24h silent check throttle + AppearanceSettings persistence
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-upd-throttle-");
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
            check(AppUpdateService.ShouldRunSilentCheck(tempDir.FullName, t0),
                "Silent update check runs when no previous timestamp exists");
            AppUpdateService.RecordSilentCheckAttempt(tempDir.FullName, t0);
            check(!AppUpdateService.ShouldRunSilentCheck(tempDir.FullName, t0.AddHours(12)),
                "Silent update check is throttled within 24 hours");
            check(AppUpdateService.ShouldRunSilentCheck(tempDir.FullName, t0.AddHours(24).AddSeconds(1)),
                "Silent update check runs again after 24 hours");
            check(AppUpdateService.ShouldRunSilentCheck(tempDir.FullName, t0.AddHours(-2)),
                "Silent update check recovers cleanly when system clock moves backward past recorded timestamp");

            var defaults = AppearanceSettings.Read(tempDir.FullName);
            check(defaults.AutoCheckUpdates, "AutoCheckUpdates defaults to true");
            (defaults with { AutoCheckUpdates = false }).Save(tempDir.FullName);
            check(!AppearanceSettings.Read(tempDir.FullName).AutoCheckUpdates,
                "AutoCheckUpdates persists cleanly in AppearanceSettings");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void RunSha256AndZipSafetyChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-upd-zip-");
        try
        {
            // 1. Valid ZIP + SHA-256 verification
            string goodZip = Path.Combine(tempDir.FullName, "WallArchivist-0.8.0-win-x64.zip");
            using (var archive = ZipFile.Open(goodZip, ZipArchiveMode.Create))
            {
                var exeEntry = archive.CreateEntry("WallArchivist-0.8.0-win-x64/WallArchivist.exe");
                using (var w = new StreamWriter(exeEntry.Open())) w.Write("NEW-EXE-BINARY");
                var assetEntry = archive.CreateEntry("WallArchivist-0.8.0-win-x64/Assets/theme.dat");
                using (var w = new StreamWriter(assetEntry.Open())) w.Write("THEME-DATA");
            }

            string realHash = AppUpdateService.ComputeFileSha256Async(goodZip).GetAwaiter().GetResult();
            string shaSumLine = $"{realHash}  WallArchivist-0.8.0-win-x64.zip\n";
            string multiSha = $"0000000000000000000000000000000000000000000000000000000000000000  other.zip\n{realHash.ToUpperInvariant()} *WallArchivist-0.8.0-win-x64.zip\n";

            check(AppUpdateService.VerifyFileSha256Async(goodZip, shaSumLine, "WallArchivist-0.8.0-win-x64.zip").GetAwaiter().GetResult(),
                "SHA-256 verification passes on matching sha256sum file");
            check(AppUpdateService.VerifyFileSha256Async(goodZip, multiSha, "WallArchivist-0.8.0-win-x64.zip").GetAwaiter().GetResult(),
                "SHA-256 verification passes on multi-entry SHA256SUMS.txt");
            check(AppUpdateService.VerifyFileSha256Async(goodZip, realHash, "WallArchivist-0.8.0-win-x64.zip").GetAwaiter().GetResult(),
                "SHA-256 verification passes on bare 64-hex hash");

            string wrongHash = new string('f', 64);
            check(!AppUpdateService.VerifyFileSha256Async(goodZip, $"{wrongHash}  WallArchivist-0.8.0-win-x64.zip", "WallArchivist-0.8.0-win-x64.zip").GetAwaiter().GetResult(),
                "SHA-256 verification rejects mismatched digest");
            check(!AppUpdateService.VerifyFileSha256Async(goodZip, "not-a-valid-hash", "WallArchivist-0.8.0-win-x64.zip").GetAwaiter().GetResult(),
                "SHA-256 verification rejects malformed checksum text");
            check(!AppUpdateService.VerifyFileSha256Async(goodZip, $"{realHash}  different-file.zip", "WallArchivist-0.8.0-win-x64.zip").GetAwaiter().GetResult(),
                "SHA-256 verification rejects checksum listing a different filename");

            string extractGood = Path.Combine(tempDir.FullName, "extract-good");
            AppUpdateService.ExtractZipSafely(goodZip, extractGood);
            string appRoot = AppUpdateService.LocateExtractedAppRoot(extractGood);
            check(File.Exists(Path.Combine(appRoot, "WallArchivist.exe"))
                && File.Exists(Path.Combine(appRoot, "Assets", "theme.dat")),
                "Safe ZIP extractor unpacks nested root and locates WallArchivist.exe");

            // 2. ZipSlip traversal archive must be rejected before writing any bytes
            string slipZip = Path.Combine(tempDir.FullName, "zipslip.zip");
            using (var archive = ZipFile.Open(slipZip, ZipArchiveMode.Create))
            {
                var safe = archive.CreateEntry("WallArchivist.exe");
                using (var w = new StreamWriter(safe.Open())) w.Write("SAFE");
                var evil = archive.CreateEntry("../../escaped-zipslip.txt");
                using (var w = new StreamWriter(evil.Open())) w.Write("PWNED");
            }
            string extractSlip = Path.Combine(tempDir.FullName, "extract-slip");
            bool slipBlocked = false;
            try { AppUpdateService.ExtractZipSafely(slipZip, extractSlip); }
            catch (InvalidDataException) { slipBlocked = true; }
            check(slipBlocked
                && !File.Exists(Path.Combine(tempDir.FullName, "escaped-zipslip.txt"))
                && !File.Exists(Path.Combine(extractSlip, "WallArchivist.exe")),
                "ZipSlip traversal is rejected cleanly before writing any entry to disk");

            // 3. Rooted / drive-qualified ZIP entry must be rejected
            string rootedZip = Path.Combine(tempDir.FullName, "rooted.zip");
            using (var archive = ZipFile.Open(rootedZip, ZipArchiveMode.Create))
            {
                var evil = archive.CreateEntry(@"C:\Windows\Temp\evil.dll");
                using (var w = new StreamWriter(evil.Open())) w.Write("EVIL");
            }
            bool rootedBlocked = false;
            try { AppUpdateService.ExtractZipSafely(rootedZip, Path.Combine(tempDir.FullName, "extract-rooted")); }
            catch (InvalidDataException) { rootedBlocked = true; }
            check(rootedBlocked, "Rooted / drive-qualified ZIP entry is rejected");

            // 4. Uncompressed byte cap (ZipBomb guard)
            bool bombBlocked = false;
            try { AppUpdateService.ExtractZipSafely(goodZip, Path.Combine(tempDir.FullName, "extract-bomb"), maxTotalBytes: 8); }
            catch (InvalidDataException) { bombBlocked = true; }
            check(bombBlocked, "ZIP exceeding max uncompressed size cap is rejected");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void RunPreservedFileAndSwapperChecks(Action<bool, string> check)
    {
        check(AppUpdateService.ShouldPreserveRelativePath("wall_glass.dll")
            && AppUpdateService.ShouldPreserveRelativePath("WALL_GLASS.DLL")
            && AppUpdateService.ShouldPreserveRelativePath("WallArchivist.profile.txt")
            && AppUpdateService.ShouldPreserveRelativePath("WallArchivist.recovery.txt")
            && AppUpdateService.ShouldPreserveRelativePath("Library\\rules.json")
            && AppUpdateService.ShouldPreserveRelativePath("AutoBackup/snap.json")
            && !AppUpdateService.ShouldPreserveRelativePath("WallArchivist.exe")
            && !AppUpdateService.ShouldPreserveRelativePath("Assets\\Icons\\WallArchivist.ico"),
            "Preserved-file matcher protects wall_glass.dll, profile, recovery, Library, and AutoBackup");

        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-upd-swap-");
        try
        {
            string appDir = Path.Combine(tempDir.FullName, "App");
            string payloadDir = Path.Combine(tempDir.FullName, "Payload");
            string backupDir = Path.Combine(tempDir.FullName, "Backup-before-update-test");
            Directory.CreateDirectory(Path.Combine(appDir, "Library"));
            Directory.CreateDirectory(Path.Combine(payloadDir, "Assets"));
            Directory.CreateDirectory(Path.Combine(payloadDir, "Library"));

            File.WriteAllText(Path.Combine(appDir, "WallArchivist.exe"), "OLD-EXE");
            File.WriteAllText(Path.Combine(appDir, "wall_glass.dll"), "USER-WALL-GLASS");
            File.WriteAllText(Path.Combine(appDir, "WallArchivist.profile.txt"), "D:\\MyProfile");
            File.WriteAllText(Path.Combine(appDir, "WallArchivist.recovery.txt"), "D:\\MyRecovery");
            File.WriteAllText(Path.Combine(appDir, "Library", "user-data.json"), "PRECIOUS-LIBRARY");

            File.WriteAllText(Path.Combine(payloadDir, "WallArchivist.exe"), "NEW-EXE-v0.8.0");
            File.WriteAllText(Path.Combine(payloadDir, "wall_glass.dll"), "PAYLOAD-GLASS");
            File.WriteAllText(Path.Combine(payloadDir, "WallArchivist.profile.txt"), "BAD-OVERWRITE");
            File.WriteAllText(Path.Combine(payloadDir, "Library", "user-data.json"), "BAD-LIBRARY-OVERWRITE");
            File.WriteAllText(Path.Combine(payloadDir, "Assets", "new-asset.txt"), "NEW-ASSET");

            AppUpdateService.ApplyStagedPayload(payloadDir, appDir, backupDir);

            check(File.ReadAllText(Path.Combine(appDir, "WallArchivist.exe")) == "NEW-EXE-v0.8.0"
                && File.ReadAllText(Path.Combine(appDir, "Assets", "new-asset.txt")) == "NEW-ASSET",
                "In-place swapper replaces app binaries and copies new assets");
            check(File.ReadAllText(Path.Combine(appDir, "wall_glass.dll")) == "USER-WALL-GLASS"
                && File.ReadAllText(Path.Combine(appDir, "WallArchivist.profile.txt")) == "D:\\MyProfile"
                && File.ReadAllText(Path.Combine(appDir, "WallArchivist.recovery.txt")) == "D:\\MyRecovery",
                "In-place swapper preserves wall_glass.dll, WallArchivist.profile.txt, and WallArchivist.recovery.txt");
            check(File.ReadAllText(Path.Combine(appDir, "Library", "user-data.json")) == "PRECIOUS-LIBRARY"
                && !Directory.Exists(Path.Combine(backupDir, "Library"))
                && File.ReadAllText(Path.Combine(backupDir, "WallArchivist.exe")) == "OLD-EXE",
                "In-place swapper backs up old binaries and never touches Library");

            // Verify staged PowerShell script structure & escaping
            string scriptPath = AppUpdateService.StageInPlaceSwapScript(
                tempDir.FullName, payloadDir, appDir, 42424, ["--windowed", "--profile", "C:\\My O'Reilly Dir"]);
            string scriptText = File.ReadAllText(scriptPath);
            check(File.Exists(scriptPath)
                && scriptText.Contains("$CurrentPid = 42424", StringComparison.Ordinal)
                && scriptText.Contains("Backup-before-update-", StringComparison.Ordinal)
                && scriptText.Contains("wall_glass.dll", StringComparison.Ordinal)
                && scriptText.Contains("WallArchivist.profile.txt", StringComparison.Ordinal)
                && scriptText.Contains("WallArchivist.recovery.txt", StringComparison.Ordinal)
                && scriptText.Contains("'Library'", StringComparison.Ordinal)
                && scriptText.Contains("'C:\\My O''Reilly Dir'", StringComparison.Ordinal)
                && scriptText.Contains("Test-IsExeUnlocked", StringComparison.Ordinal)
                && scriptText.Contains("if (-not $readyToSwap)", StringComparison.Ordinal)
                && scriptText.Contains("Get-UnprotectedFiles", StringComparison.Ordinal)
                && scriptText.Contains("update-rollback.log", StringComparison.Ordinal)
                && scriptText.Contains("Start-WallArchivistRelaunch", StringComparison.Ordinal),
                "Staged PowerShell swapper script enforces lock-abort, top-level protected-dir pruning, copy rollback, and argument escaping");

            // Install mode detection
            check(AppUpdateService.DetectInstallMode(appDir) == AppInstallMode.Portable,
                "Directory without unins000.exe is detected as Portable mode");
            File.WriteAllText(Path.Combine(appDir, "unins000.exe"), "stub");
            check(AppUpdateService.DetectInstallMode(appDir) == AppInstallMode.Installed,
                "Directory with Inno Setup unins000.exe is detected as Installed mode");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void RunDiagnosticsPrivacyAndCrashLogChecks(Action<bool, string> check)
    {
        const string fakeUser = "SecretAlice99";
        const string fakeHome = @"C:\Users\SecretAlice99";

        string dirty = """
            Install: C:\Users\SecretAlice99\AppData\Local\Programs\WallArchivist
            Forward: C:/Users/SecretAlice99/Documents/notes.txt
            OtherUser: D:\Users\BobPrivate\Desktop\secret.png
            Account: DESKTOP\SecretAlice99 logged in as SecretAlice99
            """;

        string clean = DiagnosticsExporter.SanitizeText(dirty, fakeHome, fakeUser);
        check(!clean.Contains(fakeUser, StringComparison.OrdinalIgnoreCase)
            && !clean.Contains("BobPrivate", StringComparison.OrdinalIgnoreCase)
            && clean.Contains(@"C:\Users\<USER>\AppData\Local\Programs\WallArchivist", StringComparison.Ordinal)
            && clean.Contains("C:/Users/<USER>/Documents/notes.txt", StringComparison.Ordinal)
            && clean.Contains(@"D:\Users\<USER>\Desktop\secret.png", StringComparison.Ordinal)
            && clean.Contains(@"DESKTOP\<USER>", StringComparison.Ordinal),
            "Diagnostics sanitizer scrubs %USERPROFILE%, forward/back paths, other user paths, and standalone username");

        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-diag-");
        try
        {
            string crashPath = Path.Combine(tempDir.FullName, "last-crash.log");
            string hugeMsg = $"Boom at {fakeHome}\\AppData\\file.cs " + new string('X', 120 * 1024);
            DiagnosticsExporter.WriteBoundedCrashLog(
                "App.UnhandledException",
                new InvalidOperationException(hugeMsg),
                overrideLogPath: crashPath,
                userProfileOverride: fakeHome,
                userNameOverride: fakeUser);

            byte[] writtenBytes = File.ReadAllBytes(crashPath);
            string writtenText = Encoding.UTF8.GetString(writtenBytes);
            check(writtenBytes.Length > 0
                && writtenBytes.Length <= DiagnosticsExporter.MaxCrashLogBytes
                && writtenText.Contains("[truncated at 64 KB]", StringComparison.Ordinal)
                && !writtenText.Contains(fakeUser, StringComparison.OrdinalIgnoreCase),
                "Crash log hook writes sanitized report strictly bounded to 64 KB");

            var snapshot = new DiagnosticsSnapshot(
                AppVersion: "0.7.0",
                Architecture: "X64",
                RuntimeVersion: ".NET 10.0.0",
                OsDescription: "Microsoft Windows 10.0.22631",
                OsBuild: "10.0.22631",
                InstallMode: AppInstallMode.Installed,
                InstallDirectory: $@"{fakeHome}\AppData\Local\Programs\WallArchivist",
                ProfileDirectory: $@"{fakeHome}\AppData\Local\WallArchivist",
                WallGlassPresent: true,
                WallGlassAvailable: true,
                WindowFinish: "Glass",
                LowMemoryMode: false,
                AutoCheckUpdates: true,
                LastUpdateCheckUtc: new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero),
                LibraryWallpaperCount: 2267,
                Monitors: [new DiagnosticsMonitorSnapshot(1, 2560, 1440, 150, true)],
                BundledModels: [new DiagnosticsModelStatus("anime_face_v1.4_n.onnx", true, 5 * 1024 * 1024)],
                RecentCrashTail: DiagnosticsExporter.ReadCrashLogTail(crashPath, 512, fakeHome, fakeUser));

            string report = DiagnosticsExporter.BuildReport(snapshot, fakeHome, fakeUser);
            check(report.Contains("AppVersion: v0.7.0 (X64)", StringComparison.Ordinal)
                && report.Contains("InstallMode: Installed", StringComparison.Ordinal)
                && report.Contains("LibraryItemCount: 2267", StringComparison.Ordinal)
                && report.Contains("2560x1440 @ 150% DPI", StringComparison.Ordinal)
                && report.Contains("WallGlassDll: Present & Available", StringComparison.Ordinal)
                && report.Contains("anime_face_v1.4_n.onnx: Present", StringComparison.Ordinal)
                && !report.Contains(fakeUser, StringComparison.OrdinalIgnoreCase)
                && !report.Contains("R-18", StringComparison.OrdinalIgnoreCase),
                "Diagnostics report contains all required environment metrics with zero usernames, titles, or R-18 tags");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
