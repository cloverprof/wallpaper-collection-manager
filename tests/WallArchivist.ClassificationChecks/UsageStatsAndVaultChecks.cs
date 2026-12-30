using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.Views;

namespace WallArchivist.ClassificationChecks;

internal static class UsageStatsAndVaultChecks
{
    public static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("wallarchivist-usage-vault-");
        try
        {
            TestActiveScreenPauseResume(root.FullName, check);
            TestMultiDayRebootContinuityAndExternalSwitch(root.FullName, check);
            TestStableIdentityRandomSourceRingBufferAndRecovery(root.FullName, check);
            TestFavoriteRankingWorkCharacterAggregationAndNeverUsed(root.FullName, check);
            TestVaultExportCurationAndSecurityHardening(root.FullName, check);
            TestVaultReplaceAndSmartCrossPcMerge(root.FullName, check);
            TestLayer1RollingRetentionRecoverableAndLayer3Mirror(root.FullName, check);
            TestAppearanceBackupSettingsNormalization(root.FullName, check);
            TestWin32SystemHooksLifecycleSmoke(root.FullName, check);
            TestNewCuratedStoresSmartMergeExclusionsAndConfigReload(root.FullName, check);
            TestAutoBackupProfileIsolation(root.FullName, check);
            TestFormattersAndLocalization(root.FullName, check);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void TestActiveScreenPauseResume(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "active-clock");
        Directory.CreateDirectory(profile);

        var now = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        using var tracker = new WallpaperUsageTracker(
            profile,
            utcNow: () => now,
            enableSystemHooks: false,
            enableBackgroundTimer: false);

        tracker.RecordWallpaperSwitch(@"D:\SteamLibrary\steamapps\workshop\content\431960\10001\project.json", "Sakura Rain");
        now = now.AddSeconds(120);
        tracker.Tick();
        var s1 = tracker.GetStatus();
        check(s1.IsActivelyViewing && s1.CurrentSessionActiveSeconds == 120 && s1.CurrentStreakSeconds == 120,
            "Active screen time accumulates while unlocked, awake, and display is ON");

        // Lock session: active screen pauses, calendar span keeps advancing
        tracker.OnSessionLockChanged(true);
        now = now.AddSeconds(300);
        tracker.Tick();
        var s2 = tracker.GetStatus();
        check(!s2.IsActivelyViewing && s2.CurrentSessionActiveSeconds == 120 && s2.CurrentStreakSeconds == 420,
            "Active screen pauses while session is locked while calendar span continues");

        // Unlock: resumes active screen
        tracker.OnSessionLockChanged(false);
        now = now.AddSeconds(60);
        tracker.Tick();
        check(tracker.GetStatus().CurrentSessionActiveSeconds == 180,
            "Active screen resumes immediately upon session unlock");

        // Power suspend: pauses active screen
        tracker.OnPowerSuspendChanged(true);
        now = now.AddSeconds(600);
        tracker.Tick();
        check(!tracker.IsActivelyViewing && tracker.GetStatus().CurrentSessionActiveSeconds == 180,
            "Active screen pauses while system is suspended");

        tracker.OnPowerSuspendChanged(false);
        now = now.AddSeconds(30);
        tracker.Tick();
        check(tracker.GetStatus().CurrentSessionActiveSeconds == 210,
            "Active screen resumes after power resume");

        // Display off pauses; overlapping lock + display-on stays paused until unlocked
        tracker.OnDisplayStateChanged(ConsoleDisplayState.Off);
        now = now.AddSeconds(400);
        tracker.Tick();
        check(!tracker.IsActivelyViewing && tracker.GetStatus().CurrentSessionActiveSeconds == 210,
            "Active screen pauses when monitor turns OFF");

        tracker.OnSessionLockChanged(true);
        tracker.OnDisplayStateChanged(ConsoleDisplayState.On);
        now = now.AddSeconds(200);
        tracker.Tick();
        check(!tracker.IsActivelyViewing && tracker.GetStatus().CurrentSessionActiveSeconds == 210,
            "Display turning ON while still locked keeps active screen paused");

        tracker.OnSessionLockChanged(false);
        tracker.OnDisplayStateChanged(ConsoleDisplayState.Dimmed);
        now = now.AddSeconds(90);
        tracker.Tick();
        var finalStatus = tracker.GetStatus();
        check(finalStatus.IsActivelyViewing
              && finalStatus.CurrentSessionActiveSeconds == 300
              && finalStatus.CurrentStreakSeconds == 1800,
            "Unlocking resumes active clock cleanly with exact active vs calendar separation");
    }

    private static void TestMultiDayRebootContinuityAndExternalSwitch(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "reboot-continuity");
        Directory.CreateDirectory(profile);

        string wpA = @"D:\Steam\steamapps\workshop\content\431960\20001\project.json";
        string wpB = @"D:\Steam\steamapps\workshop\content\431960\20002\project.json";

        var day1 = new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);
        var now = day1;

        // Session 1: User applies A, views 1 hour, then shuts down PC cleanly
        using (var run1 = new WallpaperUsageTracker(profile, () => now, enableSystemHooks: false, enableBackgroundTimer: false))
        {
            run1.RecordWallpaperSwitch(wpA, "Alpha Dawn");
            now = now.AddHours(1);
            run1.Tick();
        }

        // Simulate PC off / app closed for 3 full days (72h offline)
        now = now.AddDays(3);

        // Session 2: App restarts; desktop STILL has A active -> resumes original StartUtc!
        using (var run2 = new WallpaperUsageTracker(profile, () => now, enableSystemHooks: false, enableBackgroundTimer: false))
        {
            run2.ReconcileDesktopState(wpA, "Alpha Dawn");
            var resumedInsights = run2.BuildInsights();
            long expectedSpan = (long)TimeSpan.FromHours(73).TotalSeconds;
            check(resumedInsights.CurrentActiveWallpaperKey == "workshop:20001"
                  && resumedInsights.CurrentSessionStartUtc == day1
                  && resumedInsights.CurrentStreakSeconds == expectedSpan
                  && resumedInsights.TotalCalendarSpanSeconds == expectedSpan
                  && resumedInsights.TotalActiveScreenSeconds == 3600
                  && resumedInsights.TotalSwitches == 1,
                "Restart with same wallpaper seamlessly resumes original StartUtc without crediting offline time to active screen");

            // View another 30 minutes
            now = now.AddMinutes(30);
            run2.Tick();
        }

        var lastSeenA = now; // Day 4 09:30 UTC (total span = 73.5h, active = 5400s)

        // Simulate 2 more days offline, and user switched to B while WallArchivist was closed!
        now = now.AddDays(2);

        using (var run3 = new WallpaperUsageTracker(profile, () => now, enableSystemHooks: false, enableBackgroundTimer: false))
        {
            run3.ReconcileDesktopState(wpB, "Beta Night");
            var insights = run3.BuildInsights();
            var recA = insights.RankedWallpapers.Single(i => i.WallpaperKey == "workshop:20001");
            var recB = insights.RankedWallpapers.Single(i => i.WallpaperKey == "workshop:20002");
            long expectedSpanA = (long)(lastSeenA - day1).TotalSeconds;

            check(recA.CalendarSpanSeconds == expectedSpanA
                  && recA.LongestStreakSeconds == expectedSpanA
                  && recA.ActiveScreenSeconds == 5400
                  && recA.SwitchCount == 1
                  && !recA.IsCurrentlyActive,
                "Restart with changed wallpaper conservatively finalizes old session at LastSeenUtc");

            check(recB.IsCurrentlyActive
                  && recB.SwitchCount == 1
                  && recB.CurrentStreakSeconds == 0
                  && insights.RecentSessions.Count == 1
                  && insights.RecentSessions[0].WallpaperKey == "workshop:20001"
                  && insights.RecentSessions[0].EndUtc == lastSeenA,
                "Restart with changed wallpaper starts fresh session for new wallpaper and records closed session");
        }

        // Regression (P1-7): Tick() running with desktop probe OR RecordWallpaperSwitch before explicit ReconcileDesktopState
        // must still conservatively finalize the previous wallpaper at LastSeenUtc (never attributing multi-day offline gaps!).
        string reconcileProfile = Path.Combine(root, "reconcile-tick-race");
        Directory.CreateDirectory(reconcileProfile);
        var rNow = new DateTimeOffset(2026, 6, 10, 8, 0, 0, TimeSpan.Zero);
        using (var first = new WallpaperUsageTracker(reconcileProfile, () => rNow, enableSystemHooks: false, enableBackgroundTimer: false))
        {
            first.RecordWallpaperSwitch(wpA, "Alpha Dawn");
            rNow = rNow.AddMinutes(30);
            first.Tick();
        }
        var lastSeenBeforeGap = rNow;
        rNow = rNow.AddDays(5); // 5 days offline
        using (var second = new WallpaperUsageTracker(
            reconcileProfile,
            () => rNow,
            enableSystemHooks: false,
            enableBackgroundTimer: false,
            desktopProbe: () => (wpB, "Monitor0")))
        {
            second.Tick(); // Tick runs BEFORE any explicit ReconcileDesktopState!
            var ins = second.BuildInsights();
            var recA = ins.RankedWallpapers.Single(i => i.WallpaperKey == "workshop:20001");
            check(recA.CalendarSpanSeconds == 1800 && recA.LongestStreakSeconds == 1800,
                "Startup Tick() with desktop probe preserves startup reconcile and does not attribute 5-day offline gap to old wallpaper");
        }

        // Regression (P1-8): Capped single-step active clock delta prevents Modern Standby / clock jump inflation,
        // and backward clock skew does not stall auto-flush.
        string clampProfile = Path.Combine(root, "clock-clamp");
        Directory.CreateDirectory(clampProfile);
        var cNow = new DateTimeOffset(2026, 6, 20, 10, 0, 0, TimeSpan.Zero);
        using (var clamped = new WallpaperUsageTracker(
            clampProfile,
            () => cNow,
            enableSystemHooks: false,
            enableBackgroundTimer: false,
            flushIntervalSeconds: 60,
            maxActiveStepSeconds: 60))
        {
            clamped.RecordWallpaperSwitch(wpA, "Alpha Dawn");
            cNow = cNow.AddHours(6); // Simulated missed Modern Standby / NTP jump
            clamped.Tick();
            check(clamped.GetStatus().CurrentSessionActiveSeconds == 60,
                "Active clock clamps single-tick delta to prevent Modern Standby / clock-jump inflation");

            // Backward clock skew by 2 hours then advance 65s -> must still flush cleanly
            cNow = cNow.AddHours(-2);
            clamped.Tick();
            cNow = cNow.AddSeconds(65);
            clamped.Tick();
            check(File.Exists(Path.Combine(clampProfile, WallpaperUsageTracker.FileName)),
                "Backward clock skew resets flush watermark cleanly without stalling auto-flush");
        }
    }

    private static void TestStableIdentityRandomSourceRingBufferAndRecovery(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "identity-ring");
        Directory.CreateDirectory(profile);

        var now = new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
        using (var tracker = new WallpaperUsageTracker(profile, () => now, enableSystemHooks: false, enableBackgroundTimer: false))
        {
            // Cross-drive move of same Workshop ID maps to identical key
            string driveD = @"D:\SteamLibrary\steamapps\workshop\content\431960\998877\project.json";
            string driveE = @"E:\Games\Steam\steamapps\workshop\content\431960\998877\project.json";
            tracker.MarkPendingSwitchSource(driveD, UsageSwitchSource.Random);
            tracker.RecordWallpaperSwitch(driveD, "Moved Wallpaper", UsageSwitchSource.App);
            now = now.AddSeconds(45);
            tracker.ObserveExternalDesktopWallpaper(driveE, "Moved Wallpaper");

            var state = tracker.GetLiveStateSnapshot();
            check(state.Records.Count == 1
                  && state.Records.ContainsKey("workshop:998877")
                  && state.Records["workshop:998877"].SwitchCount == 1
                  && state.ActiveSession?.Source == UsageSwitchSource.Random,
                "Workshop ID stays stable across drive moves, preserves Random source, and deduplicates external echo");

            // Stress-test bounded ring buffer (> 250 sessions)
            for (int i = 0; i < 270; i++)
            {
                now = now.AddSeconds(10);
                string key = i % 2 == 0 ? "workshop:30001" : "workshop:30002";
                tracker.RecordWallpaperSwitch(key, $"WP-{i}");
            }
            var bounded = tracker.GetLiveStateSnapshot();
            check(bounded.RecentSessions.Count == WallpaperUsageTracker.MaxRecentSessions,
                "RecentSessions ring buffer stays strictly bounded at 250 entries");
        }

        // Crash recovery from .previous when primary usage-stats.json is corrupted
        string primary = Path.Combine(profile, WallpaperUsageTracker.FileName);
        string backup = primary + ".previous";
        check(File.Exists(primary) && File.Exists(backup), "Atomic persistence maintains .previous backup");
        File.WriteAllText(primary, "{corrupted-json");
        using (var recovered = new WallpaperUsageTracker(profile, () => now, enableSystemHooks: false, enableBackgroundTimer: false))
        {
            var snap = recovered.GetLiveStateSnapshot();
            check(snap.Records.ContainsKey("workshop:30001") && snap.Records.ContainsKey("workshop:30002"),
                "Corrupt primary usage-stats.json recovers cleanly from .previous backup");
        }
    }

    private static void TestFavoriteRankingWorkCharacterAggregationAndNeverUsed(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "insights");
        Directory.CreateDirectory(profile);

        const string rulesJson = """
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "characters": [
              { "id": "phrolova", "name": "弗洛洛" }
            ] },
            { "id": "genshin", "name": "原神", "characters": [
              { "id": "hu-tao", "name": "胡桃", "requiresWork": true }
            ] }
          ],
          "scenery": []
        }
        """;
        var rules = ClassificationRules.Parse(rulesJson);

        var wp1 = new WallpaperInfo
        {
            WorkshopId = "5001",
            Title = "鸣潮 弗洛洛 4K",
            ProjectJsonPath = @"D:\Steam\steamapps\workshop\content\431960\5001\project.json"
        };
        var wp2 = new WallpaperInfo
        {
            WorkshopId = "5002",
            Title = "原神 胡桃 夜景",
            ProjectJsonPath = @"D:\Steam\steamapps\workshop\content\431960\5002\project.json"
        };
        var wp3 = new WallpaperInfo
        {
            WorkshopId = "5003",
            Title = "鸣潮 弗洛洛 动态",
            ProjectJsonPath = @"D:\Steam\steamapps\workshop\content\431960\5003\project.json"
        };
        var wp4NeverUsed = new WallpaperInfo
        {
            WorkshopId = "5004",
            Title = "原神 未使用壁纸",
            ProjectJsonPath = @"D:\Steam\steamapps\workshop\content\431960\5004\project.json"
        };
        var library = new[] { wp1, wp2, wp3, wp4NeverUsed };
        var inputs = library.Select(w => new ClassificationInput(w.ProjectJsonPath!, w.WorkshopId, w.Title!, null, "Scene", [], [], null, null));
        var index = new ClassificationIndex(inputs, rules);

        var now = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        using var tracker = new WallpaperUsageTracker(profile, () => now, enableSystemHooks: false, enableBackgroundTimer: false);

        // wp1: highest ActiveScreenSeconds (5 hours awake)
        tracker.RecordWallpaperSwitch(wp1.ProjectJsonPath, wp1.Title);
        now = now.AddHours(5);
        tracker.Tick();

        // wp2: highest CalendarSpanSeconds (48h locked span, only 1h awake)
        tracker.RecordWallpaperSwitch(wp2.ProjectJsonPath, wp2.Title);
        now = now.AddHours(1);
        tracker.OnSessionLockChanged(true);
        now = now.AddHours(47);
        tracker.OnSessionLockChanged(false);

        // wp3: highest SwitchCount (switch back and forth 4 times, short duration)
        for (int i = 0; i < 4; i++)
        {
            tracker.RecordWallpaperSwitch(wp3.ProjectJsonPath, wp3.Title);
            now = now.AddMinutes(5);
            tracker.RecordWallpaperSwitch(wp1.ProjectJsonPath, wp1.Title);
            now = now.AddMinutes(1);
        }

        var insights = tracker.BuildInsights(library, index, UsageRankBy.Composite);
        var byActive = insights.GetRanked(UsageRankBy.ActiveScreen);
        var bySpan = insights.GetRanked(UsageRankBy.CalendarSpan);
        var bySwitches = insights.GetRanked(UsageRankBy.Switches);

        check(byActive[0].WallpaperKey == "workshop:5001", "ActiveScreen ranking places highest active-screen wallpaper first");
        check(bySpan[0].WallpaperKey == "workshop:5002", "CalendarSpan ranking places longest wall-clock wallpaper first");
        check(bySwitches[0].WallpaperKey == "workshop:5001" && bySwitches[0].SwitchCount == 5 && bySwitches[1].WallpaperKey == "workshop:5003" && bySwitches[1].SwitchCount == 4,
            "Switches ranking orders wallpapers accurately by switch count");
        check(insights.RankedWallpapers.All(r => r.CompositeScore is >= 0 and <= 100),
            "Composite Favorite Score stays bounded in [0, 100]");

        var wavesWork = insights.FavoriteWorks.SingleOrDefault(w => w.Key == new FacetKey(FacetKind.Work, "waves"));
        var genshinWork = insights.FavoriteWorks.SingleOrDefault(w => w.Key == new FacetKey(FacetKind.Work, "genshin"));
        var phrolovaChar = insights.FavoriteCharacters.SingleOrDefault(c => c.Key == new FacetKey(FacetKind.Character, "waves/phrolova"));
        var huTaoChar = insights.FavoriteCharacters.SingleOrDefault(c => c.Key == new FacetKey(FacetKind.Character, "genshin/hu-tao"));

        check(wavesWork is { WallpaperCount: 2, TotalSwitchCount: 9 }
              && genshinWork is { WallpaperCount: 1, TotalSwitchCount: 1 },
            "FavoriteWorks aggregates tracked wallpapers by Work via ClassificationIndex");
        check(phrolovaChar is { WallpaperCount: 2 } && huTaoChar is { WallpaperCount: 1 },
            "FavoriteCharacters aggregates tracked wallpapers by Character via ClassificationIndex");
        check(insights.LibraryTotalCount == 4
              && insights.DistinctUsedCount == 3
              && insights.NeverUsedCount == 1
              && insights.NeverUsedWallpapers.Single().WorkshopId == "5004",
            "Insights computes LibraryTotalCount, DistinctUsedCount, and NeverUsedCount accurately");
    }

    private static void TestVaultExportCurationAndSecurityHardening(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "vault-source");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(Path.Combine(profile, "theme-cache"));
        Directory.CreateDirectory(Path.Combine(profile, "Backups"));

        // Write personal JSONs
        var now = new DateTimeOffset(2026, 8, 1, 10, 0, 0, TimeSpan.Zero);
        using (var tracker = new WallpaperUsageTracker(profile, () => now, enableSystemHooks: false, enableBackgroundTimer: false))
        {
            tracker.RecordWallpaperSwitch("workshop:777", "Vault Hero");
            now = now.AddMinutes(15);
            tracker.RecordWallpaperSwitch("workshop:778", "Vault Second");
        }
        File.WriteAllText(Path.Combine(profile, "classification.rules.json"), """{"version":1,"works":[{"id":"w1","name":"TestWork"}],"scenery":[]}""");
        File.WriteAllText(Path.Combine(profile, "wallpaper-theme-overrides.json"),
            JsonSerializer.Serialize(new Dictionary<string, WallpaperThemeOverride>
            {
                ["workshop:777"] = new WallpaperThemeOverride { FocusX = 33, UpdatedUtc = now }
            }, ClassificationRules.JsonOptions));
        File.WriteAllText(Path.Combine(profile, "saved-views.json"),
            JsonSerializer.Serialize(new[]
            {
                new SavedGalleryView("Cozy Night", [], new(), 1, false, "", "", true, true, [])
            }, ClassificationRules.JsonOptions));

        // Write excluded heavy/temp/backup junk
        File.WriteAllBytes(Path.Combine(profile, "theme-cache", "big-frame.jpg"), new byte[64 * 1024]);
        File.WriteAllText(Path.Combine(profile, "usage-stats.json.tmp"), "temp junk");
        File.WriteAllText(Path.Combine(profile, "CrashLog_Test.txt"), "crash log");
        File.WriteAllText(Path.Combine(profile, "Backups", "old.zip"), "old backup");

        using var vault = new PersonalDataVaultService(profile, Path.Combine(root, "auto-sec"), () => now);
        string exportZip = Path.Combine(root, "exported" + PersonalDataVaultService.BackupExtension);
        var manifest = vault.ExportBackupPackage(profile, exportZip, "TEST-PC");

        check(manifest.SchemaVersion == PersonalDataVaultService.CurrentSchemaVersion
              && manifest.Files.Any(f => f.RelativePath == "usage-stats.json")
              && manifest.Files.Any(f => f.RelativePath == "wallpaper-theme-overrides.json")
              && manifest.Files.Any(f => f.RelativePath == "saved-views.json")
              && manifest.Files.All(f => !f.RelativePath.Contains("theme-cache", StringComparison.OrdinalIgnoreCase))
              && manifest.Files.All(f => !f.RelativePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
              && manifest.Files.All(f => !f.RelativePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
              && manifest.Files.All(f => !f.RelativePath.StartsWith("Backups", StringComparison.OrdinalIgnoreCase)),
            "Vault export includes curated personal JSONs and strictly excludes theme-cache/*.jpg, .tmp, logs, and Backups");

        var inspected = vault.InspectBackupPackage(exportZip);
        check(inspected.Manifest.Summary.TrackedWallpaperCount == 2
              && inspected.Manifest.Summary.ThemeOverrideCount == 1
              && inspected.Manifest.Summary.SavedViewCount == 1
              && inspected.Manifest.Summary.RuleWorkCount == 1,
            "InspectBackupPackage verifies SHA-256 checksums and reports manifest item counts");

        // Security Test 1: ZipSlip path traversal rejected
        string zipSlipPath = Path.Combine(root, "malicious-zipslip.zip");
        using (var z = ZipFile.Open(zipSlipPath, ZipArchiveMode.Create))
        {
            var e1 = z.CreateEntry("../../evil.txt");
            using (var w = new StreamWriter(e1.Open())) w.Write("pwned");
        }
        bool zipSlipRejected = !vault.TryInspectBackupPackage(zipSlipPath, out _, out string? zipSlipErr)
            && !string.IsNullOrEmpty(zipSlipErr);
        check(zipSlipRejected, "InspectBackupPackage strictly rejects ZipSlip traversal entries");

        // Security Test 2: payload/../../ traversal rejected
        string nestedSlipPath = Path.Combine(root, "malicious-nested-slip.zip");
        using (var z = ZipFile.Open(nestedSlipPath, ZipArchiveMode.Create))
        {
            var e1 = z.CreateEntry("payload/../../outside.json");
            using (var w = new StreamWriter(e1.Open())) w.Write("{}");
        }
        check(!vault.TryInspectBackupPackage(nestedSlipPath, out _, out _),
            "InspectBackupPackage strictly rejects nested payload ZipSlip traversal");

        // Security Test 3: Tampered payload fails SHA-256 verification
        string tamperedZip = Path.Combine(root, "tampered.zip");
        File.Copy(exportZip, tamperedZip, overwrite: true);
        using (var z = ZipFile.Open(tamperedZip, ZipArchiveMode.Update))
        {
            var target = z.GetEntry("payload/usage-stats.json")!;
            target.Delete();
            var forged = z.CreateEntry("payload/usage-stats.json");
            using var w = new StreamWriter(forged.Open());
            w.Write("""{"version":1,"records":{},"recentSessions":[]}""");
        }
        check(!vault.TryInspectBackupPackage(tamperedZip, out _, out _),
            "InspectBackupPackage rejects archives whose payload fails SHA-256 verification");

        // Security Test 4: Non-curated binary entry inside payload/ rejected
        string binaryInjectionZip = Path.Combine(root, "binary-inject.zip");
        using (var z = ZipFile.Open(binaryInjectionZip, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("payload/theme-cache/evil.jpg");
            using var s = e.Open();
            s.Write(new byte[] { 1, 2, 3, 4 });
        }
        check(!vault.TryInspectBackupPackage(binaryInjectionZip, out _, out _),
            "InspectBackupPackage rejects non-curated binary entries inside payload/");
    }

    private static void TestVaultReplaceAndSmartCrossPcMerge(string root, Action<bool, string> check)
    {
        var t1 = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 9, 2, 10, 0, 0, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 9, 3, 10, 0, 0, TimeSpan.Zero);

        // Build PC A (local) profile
        string pcA = Path.Combine(root, "pc-a");
        Directory.CreateDirectory(pcA);
        var stateA = new PersistedUsageState
        {
            Version = 1,
            Records = new(StringComparer.OrdinalIgnoreCase)
            {
                ["workshop:1001"] = new WallpaperUsageRecord
                {
                    WallpaperKey = "workshop:1001",
                    TitleSnapshot = "Shared Hero",
                    SwitchCount = 2,
                    ActiveScreenSeconds = 180, // S1 (60) + S2 (120)
                    CalendarSpanSeconds = 300, // S1 (100) + S2 (200)
                    LongestStreakSeconds = 200,
                    FirstUsedUtc = t1,
                    LastUsedUtc = t2.AddSeconds(200)
                }
            },
            RecentSessions =
            [
                new WallpaperUsageSession
                {
                    WallpaperKey = "workshop:1001", TitleSnapshot = "Shared Hero",
                    StartUtc = t1, EndUtc = t1.AddSeconds(100), CalendarSpanSeconds = 100, ActiveScreenSeconds = 60, Source = UsageSwitchSource.App
                },
                new WallpaperUsageSession
                {
                    WallpaperKey = "workshop:1001", TitleSnapshot = "Shared Hero",
                    StartUtc = t2, EndUtc = t2.AddSeconds(200), CalendarSpanSeconds = 200, ActiveScreenSeconds = 120, Source = UsageSwitchSource.Random
                }
            ],
            UpdatedUtc = t2.AddSeconds(200)
        };
        File.WriteAllText(Path.Combine(pcA, WallpaperUsageTracker.FileName), JsonSerializer.Serialize(stateA, ClassificationRules.JsonOptions));
        File.WriteAllText(Path.Combine(pcA, WallpaperThemeOverrideStore.FileName),
            JsonSerializer.Serialize(new Dictionary<string, WallpaperThemeOverride>
            {
                ["workshop:1001"] = new WallpaperThemeOverride { FocusX = 20, UpdatedUtc = t1 }
            }, ClassificationRules.JsonOptions));
        File.WriteAllText(Path.Combine(pcA, "saved-views.json"),
            JsonSerializer.Serialize(new[]
            {
                new SavedGalleryView("Morning", [], new(), 1, false, "", "", true, true, [])
            }, ClassificationRules.JsonOptions));
        var setStoreA = new WallpaperSetStore(pcA);
        var folderA = setStoreA.CreateFolder(null, "Favorites Set");
        setStoreA.AddWallpapers(folderA, [new WallpaperSetItem("workshop:1001", "Shared Hero")]);
        File.WriteAllText(Path.Combine(pcA, "playlists.json"), """["Morning List"]""");
        File.WriteAllText(Path.Combine(pcA, "playlist_contents.json"),
            """{"Morning List":[{"Title":"Shared Hero","WorkshopId":"1001","ProjectJsonPath":"D:\\Steam\\431960\\1001\\project.json"}]}""");
        File.WriteAllText(Path.Combine(pcA, "classification.workshop.json"),
            JsonSerializer.Serialize(new WorkshopCache
            {
                Items = new() { ["1001"] = new WorkshopItemMetadata("authorA", ["Anime"], t1) },
                Names = new() { ["authorA"] = "Alice" }
            }, ClassificationRules.JsonOptions));

        // Build PC B (imported) profile: shares identical Session S1 (StartUtc = t1) + distinct Session S3 (StartUtc = t3)
        string pcB = Path.Combine(root, "pc-b");
        Directory.CreateDirectory(pcB);
        var stateB = new PersistedUsageState
        {
            Version = 1,
            Records = new(StringComparer.OrdinalIgnoreCase)
            {
                // Intentionally use E:\ path to verify cross-PC Workshop ID normalization during merge!
                [@"E:\OtherDrive\steamapps\workshop\content\431960\1001\project.json"] = new WallpaperUsageRecord
                {
                    WallpaperKey = @"E:\OtherDrive\steamapps\workshop\content\431960\1001\project.json",
                    TitleSnapshot = "Shared Hero New",
                    SwitchCount = 2,
                    ActiveScreenSeconds = 240, // S1 (60) + S3 (180)
                    CalendarSpanSeconds = 400, // S1 (100) + S3 (300)
                    LongestStreakSeconds = 300,
                    FirstUsedUtc = t1,
                    LastUsedUtc = t3.AddSeconds(300)
                },
                ["workshop:2002"] = new WallpaperUsageRecord
                {
                    WallpaperKey = "workshop:2002",
                    TitleSnapshot = "PC-B Exclusive",
                    SwitchCount = 1,
                    ActiveScreenSeconds = 90,
                    CalendarSpanSeconds = 90,
                    LongestStreakSeconds = 90,
                    FirstUsedUtc = t3,
                    LastUsedUtc = t3.AddSeconds(90)
                }
            },
            RecentSessions =
            [
                new WallpaperUsageSession
                {
                    WallpaperKey = @"E:\OtherDrive\steamapps\workshop\content\431960\1001\project.json", TitleSnapshot = "Shared Hero",
                    StartUtc = t1, EndUtc = t1.AddSeconds(100), CalendarSpanSeconds = 100, ActiveScreenSeconds = 60, Source = UsageSwitchSource.App
                },
                new WallpaperUsageSession
                {
                    WallpaperKey = @"E:\OtherDrive\steamapps\workshop\content\431960\1001\project.json", TitleSnapshot = "Shared Hero New",
                    StartUtc = t3, EndUtc = t3.AddSeconds(300), CalendarSpanSeconds = 300, ActiveScreenSeconds = 180, Source = UsageSwitchSource.App
                }
            ],
            UpdatedUtc = t3.AddSeconds(300)
        };
        File.WriteAllText(Path.Combine(pcB, WallpaperUsageTracker.FileName), JsonSerializer.Serialize(stateB, ClassificationRules.JsonOptions));
        File.WriteAllText(Path.Combine(pcB, WallpaperThemeOverrideStore.FileName),
            JsonSerializer.Serialize(new Dictionary<string, WallpaperThemeOverride>
            {
                ["workshop:1001"] = new WallpaperThemeOverride { FocusX = 75, UpdatedUtc = t3 }, // Newer -> wins
                ["workshop:2002"] = new WallpaperThemeOverride { Zoom = 140, UpdatedUtc = t3 }   // Unioned
            }, ClassificationRules.JsonOptions));
        File.WriteAllText(Path.Combine(pcB, "saved-views.json"),
            JsonSerializer.Serialize(new[]
            {
                new SavedGalleryView("Evening", [], new(), 1, false, "", "", true, true, [])
            }, ClassificationRules.JsonOptions));
        var setStoreB = new WallpaperSetStore(pcB);
        var folderB1 = setStoreB.CreateFolder(null, "Favorites Set");
        setStoreB.AddWallpapers(folderB1, [new WallpaperSetItem("workshop:2002", "PC-B Exclusive")]);
        var folderB2 = setStoreB.CreateFolder(null, "Cyberpunk Set");
        setStoreB.AddWallpapers(folderB2, [new WallpaperSetItem("workshop:2002", "PC-B Exclusive")]);
        File.WriteAllText(Path.Combine(pcB, "playlists.json"), """["Morning List","Night List"]""");
        File.WriteAllText(Path.Combine(pcB, "playlist_contents.json"),
            """{"Morning List":[{"Title":"Shared Hero","WorkshopId":"1001","ProjectJsonPath":"E:\\Other\\431960\\1001\\project.json"},{"Title":"PC-B Exclusive","WorkshopId":"2002","ProjectJsonPath":"E:\\Other\\431960\\2002\\project.json"}],"Night List":[{"Title":"PC-B Exclusive","WorkshopId":"2002","ProjectJsonPath":"E:\\Other\\431960\\2002\\project.json"}]}""");
        File.WriteAllText(Path.Combine(pcB, "classification.workshop.json"),
            JsonSerializer.Serialize(new WorkshopCache
            {
                Items = new()
                {
                    ["1001"] = new WorkshopItemMetadata("authorA", ["Anime", "4K"], t3),
                    ["2002"] = new WorkshopItemMetadata("authorB", ["Cyberpunk"], t3)
                },
                Names = new() { ["authorB"] = "Bob" }
            }, ClassificationRules.JsonOptions));

        using var vault = new PersonalDataVaultService(pcA, Path.Combine(root, "auto-merge"), () => t3.AddHours(1));
        string pcBZip = Path.Combine(root, "pcb" + PersonalDataVaultService.BackupExtension);
        _ = vault.ExportBackupPackage(pcB, pcBZip, "PC-B");

        // 1. Merge PC B into PC A
        var mergeResult = vault.ImportBackupPackage(pcBZip, pcA, VaultImportMode.Merge);
        check(File.Exists(mergeResult.RollbackBackupPath) && mergeResult.FilesMerged >= 4,
            "Merge creates pre-import rollback snapshot and merges existing files");

        var mergedUsage = WallpaperUsageTracker.TryReadPersistedState(Path.Combine(pcA, WallpaperUsageTracker.FileName));
        check(mergedUsage is not null
              && mergedUsage.Records.TryGetValue("workshop:1001", out var r1001)
              && r1001.SwitchCount == 3
              && r1001.ActiveScreenSeconds == 360
              && r1001.CalendarSpanSeconds == 600
              && r1001.LongestStreakSeconds == 300
              && mergedUsage.Records.ContainsKey("workshop:2002")
              && mergedUsage.RecentSessions.Count == 3,
            "Cross-PC Merge deduplicates identical StartUtc sessions while summing distinct sessions across drive paths");

        // 2. Re-importing the exact same backup a second time must be idempotent (zero double-counting!)
        _ = vault.ImportBackupPackage(pcBZip, pcA, VaultImportMode.Merge);
        var reMergedUsage = WallpaperUsageTracker.TryReadPersistedState(Path.Combine(pcA, WallpaperUsageTracker.FileName));
        check(reMergedUsage is not null
              && reMergedUsage.Records["workshop:1001"].SwitchCount == 3
              && reMergedUsage.Records["workshop:1001"].ActiveScreenSeconds == 360
              && reMergedUsage.Records["workshop:1001"].CalendarSpanSeconds == 600
              && reMergedUsage.Records["workshop:2002"].SwitchCount == 1
              && reMergedUsage.Records["workshop:2002"].ActiveScreenSeconds == 90,
            "Re-importing the same backup in Merge mode is idempotent with zero double-counting");

        // Verify unioned overrides, saved views, and wallpaper sets
        var mergedOverrides = WallpaperThemeOverrideStore.ReadFileOrEmpty(pcA);
        check(mergedOverrides.Count == 2
              && mergedOverrides["workshop:1001"].FocusX == 75
              && mergedOverrides["workshop:2002"].Zoom == 140,
            "Merge unions wallpaper-theme-overrides.json and keeps newer entry on conflict");

        var mergedViews = JsonSerializer.Deserialize<SavedGalleryView[]>(
            File.ReadAllText(Path.Combine(pcA, "saved-views.json")), ClassificationRules.JsonOptions);
        check(mergedViews is { Length: 2 }
              && mergedViews.Any(v => v.Name == "Morning")
              && mergedViews.Any(v => v.Name == "Evening"),
            "Merge unions saved-views.json cleanly");

        var mergedSetStore = new WallpaperSetStore(pcA);
        mergedSetStore.Load();
        var mergedFavFolder = mergedSetStore.AllFolders.Single(f => f.Name == "Favorites Set");
        check(mergedSetStore.AllFolders.Count == 2
              && mergedFavFolder.Wallpapers.Length == 2
              && mergedSetStore.AllFolders.Any(f => f.Name == "Cyberpunk Set"),
            "Merge unions wallpaper-sets.json folders and deduplicates sibling names cleanly");

        // Regression (P1-9): playlist_contents.json and classification.workshop.json must deep-merge cleanly!
        var mergedPlaylists = JsonSerializer.Deserialize<Dictionary<string, List<WallpaperInfo>>>(
            File.ReadAllText(Path.Combine(pcA, "playlist_contents.json")));
        check(mergedPlaylists is not null
              && mergedPlaylists.TryGetValue("Morning List", out var morningItems) && morningItems.Count == 2
              && mergedPlaylists.TryGetValue("Night List", out var nightItems) && nightItems.Count == 1 && nightItems[0].WorkshopId == "2002",
            "Smart Merge preserves and unions playlist_contents.json across playlists without duplicating canonical Workshop IDs");

        var mergedWorkshop = JsonSerializer.Deserialize<WorkshopCache>(
            File.ReadAllText(Path.Combine(pcA, "classification.workshop.json")), ClassificationRules.JsonOptions);
        check(mergedWorkshop is not null
              && mergedWorkshop.Items.ContainsKey("1001") && mergedWorkshop.Items["1001"].Tags is { Length: 2 }
              && mergedWorkshop.Items.ContainsKey("2002")
              && mergedWorkshop.Names.TryGetValue("authorA", out var nameA) && nameA == "Alice"
              && mergedWorkshop.Names.TryGetValue("authorB", out var nameB) && nameB == "Bob",
            "Smart Merge deep-merges classification.workshop.json Items and Names dictionaries");

        // 3. Test Replace mode restores exact PC-B state and creates another rollback snapshot
        var replaceResult = vault.ImportBackupPackage(pcBZip, pcA, VaultImportMode.Replace);
        check(File.Exists(replaceResult.RollbackBackupPath),
            "Replace mode creates pre-import rollback snapshot before overwriting");
        var replacedViews = JsonSerializer.Deserialize<SavedGalleryView[]>(
            File.ReadAllText(Path.Combine(pcA, "saved-views.json")), ClassificationRules.JsonOptions);
        check(replacedViews is { Length: 1 } && replacedViews[0].Name == "Evening",
            "Replace mode cleanly replaces profile files with imported archive contents");
        check(vault.ListRollbackSnapshots(pcA).Count >= 3,
            "ListRollbackSnapshots enumerates pre-import rollback archives");
    }

    private static void TestLayer1RollingRetentionRecoverableAndLayer3Mirror(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "layer1-profile");
        string autoDir = Path.Combine(root, "layer1-autobackup");
        string cloudDir = Path.Combine(root, "layer3-cloud-sync");
        Directory.CreateDirectory(profile);

        var now = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        using var vault = new PersonalDataVaultService(profile, autoDir, () => now, minAutoBackupIntervalSeconds: 60);

        // Simulate 10 days of usage changes + daily auto-backups
        for (int day = 0; day < 10; day++)
        {
            now = new DateTimeOffset(2026, 10, 1 + day, 9, 0, 0, TimeSpan.Zero);
            File.WriteAllText(Path.Combine(profile, "favorites.json"),
                JsonSerializer.Serialize(Enumerable.Range(1, day + 1).Select(i => $"workshop:{1000 + i}").ToList()));
            var res = vault.RunAutoBackup(enabled: true, extraBackupFolder: cloudDir, force: false);
            check(res.Performed && res.ExternalMirrored && File.Exists(res.ExternalMirrorPath!),
                $"Day {day + 1} auto-backup writes latest + daily snapshot and mirrors to Layer 3 cloud folder");
        }

        var dailyFiles = Directory.GetFiles(autoDir, "daily-*" + PersonalDataVaultService.BackupExtension)
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        check(dailyFiles.Length == PersonalDataVaultService.DailyRetentionCount
              && dailyFiles[0] == "daily-20261004.wallarchivist-backup.zip"
              && dailyFiles[^1] == "daily-20261010.wallarchivist-backup.zip"
              && File.Exists(Path.Combine(autoDir, PersonalDataVaultService.LatestAutoBackupFileName)),
            "Layer 1 retains exactly the latest 7 daily snapshots plus latest.wallarchivist-backup.zip");

        // Verify Layer 3 handles offline/missing drive safely without throwing
        var offlineRes = vault.RunAutoBackup(enabled: true, extraBackupFolder: @"Z:\WallArchivist_OfflineDrive_DoesNotExist\Sync", force: true);
        check(offlineRes.Performed && !offlineRes.ExternalMirrored,
            "Layer 3 external mirror fails safely without crashing when external drive is offline/missing");

        // DetectRecoverableBackup on a brand-new empty profile (simulating reinstall/overwrite)
        string freshProfile = Path.Combine(root, "fresh-reinstall");
        Directory.CreateDirectory(freshProfile);
        using var freshVault = new PersonalDataVaultService(freshProfile, autoDir, () => now);
        var recoverable = freshVault.DetectRecoverableBackup(freshProfile);
        check(recoverable is not null
              && recoverable.Manifest.Summary.FavoriteCount == 10
              && File.Exists(recoverable.BackupPath),
            "DetectRecoverableBackup detects rich AutoBackup when current profile is fresh/empty");

        // Anti-clobber guard: auto-backup on fresh empty profile MUST NOT overwrite existing AutoBackup!
        var skipped = freshVault.RunAutoBackup(enabled: true, force: true);
        check(!skipped.Performed && freshVault.DetectRecoverableBackup(freshProfile)?.Manifest.Summary.FavoriteCount == 10,
            "Anti-clobber guard refuses to overwrite existing AutoBackup from an empty fresh profile");

        // After 1-click restore, DetectRecoverableBackup returns null because profile now has data
        _ = freshVault.ImportBackupPackage(recoverable!.BackupPath, freshProfile, VaultImportMode.Replace);
        check(freshVault.DetectRecoverableBackup(freshProfile) is null,
            "DetectRecoverableBackup clears once fresh profile has been restored");
    }

    private static void TestAppearanceBackupSettingsNormalization(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "appearance-backup");
        Directory.CreateDirectory(profile);

        var defaults = new AppearanceSettings().Normalize();
        check(defaults.AutoBackupEnabled && defaults.ExtraBackupFolder == "",
            "AppearanceSettings defaults AutoBackupEnabled=true and ExtraBackupFolder empty");

        var custom = (defaults with { AutoBackupEnabled = false, ExtraBackupFolder = @"  D:\CloudSync\WallArchivist  " }).Normalize();
        custom.Save(profile);
        var loaded = AppearanceSettings.Read(profile);
        check(!loaded.AutoBackupEnabled && loaded.ExtraBackupFolder == @"D:\CloudSync\WallArchivist",
            "AppearanceSettings persists AutoBackupEnabled and ExtraBackupFolder cleanly");

        var bad = (defaults with { ExtraBackupFolder = "bad\0path" }).Normalize();
        check(bad.ExtraBackupFolder == "", "AppearanceSettings sanitizes control characters in ExtraBackupFolder");
    }

    private static void TestWin32SystemHooksLifecycleSmoke(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "win32-hooks-smoke");
        Directory.CreateDirectory(profile);

        // Verify live Win32 WTS + RegisterPowerSettingNotification hooks register and cleanly unregister on Dispose()
        using (var liveTracker = new WallpaperUsageTracker(profile, enableSystemHooks: true, enableBackgroundTimer: true))
        {
            var status = liveTracker.GetStatus();
            check(status.SystemHooksRegistered && status.IsActivelyViewing,
                "Win32 session & GUID_CONSOLE_DISPLAY_STATE hooks register cleanly on Windows");
            liveTracker.RecordWallpaperSwitch("workshop:88888", "Hook Smoke Test");
        }
        check(File.Exists(Path.Combine(profile, WallpaperUsageTracker.FileName)),
            "Live tracker cleanly unregisters Win32 hooks and flushes usage-stats.json synchronously on Dispose");

        // Also verify PascalCase wallpaper-config.json preset merging & manifest count
        string cfgA = Path.Combine(root, "cfg-a");
        string cfgB = Path.Combine(root, "cfg-b");
        Directory.CreateDirectory(cfgA);
        Directory.CreateDirectory(cfgB);
        File.WriteAllText(Path.Combine(cfgA, "wallpaper-config.json"),
            """{"Version":1,"PresetsByWallpaper":{"workshop:1":[{"Name":"Chill","Properties":{"speed":1},"UpdatedAt":"2026-01-01T00:00:00Z"}]}}""");
        File.WriteAllText(Path.Combine(cfgB, "wallpaper-config.json"),
            """{"Version":1,"PresetsByWallpaper":{"workshop:1":[{"Name":"Chill","Properties":{"speed":2},"UpdatedAt":"2026-02-01T00:00:00Z"},{"Name":"Fast","Properties":{"speed":5},"UpdatedAt":"2026-02-01T00:00:00Z"}]}}""");
        using var vault = new PersonalDataVaultService(cfgA, Path.Combine(root, "cfg-auto"));
        string zipB = Path.Combine(root, "cfg-b" + PersonalDataVaultService.BackupExtension);
        var m = vault.ExportBackupPackage(cfgB, zipB);
        check(m.Summary.PresetWallpaperCount == 1, "Manifest counts PascalCase PresetsByWallpaper in wallpaper-config.json");
        _ = vault.ImportBackupPackage(zipB, cfgA, VaultImportMode.Merge);
        string mergedCfg = File.ReadAllText(Path.Combine(cfgA, "wallpaper-config.json"));
        check(mergedCfg.Contains("\"Fast\"", StringComparison.Ordinal) && mergedCfg.Contains("\"speed\": 2", StringComparison.Ordinal),
            "Merge updates newer PascalCase wallpaper-config.json presets and unions distinct presets");
    }

    private static void TestNewCuratedStoresSmartMergeExclusionsAndConfigReload(string root, Action<bool, string> check)
    {
        // 1. Verify newly curated stores are included and sensitive/transient Bilibili files are STRICTLY excluded
        check(PersonalDataVaultService.IsCuratedPayloadFile(InteractiveTourState.FileName)
              && PersonalDataVaultService.IsCuratedPayloadFile(BilibiliHarvestHistoryStore.FileName)
              && PersonalDataVaultService.IsCuratedPayloadFile(WallpaperUsageHistoryStore.FileName)
              && PersonalDataVaultService.IsCuratedPayloadFile("language.txt"),
            "PersonalDataVaultService curates tour.state.json, bilibili-harvest-history.json, random-deck-history.json, and language.txt");

        check(!PersonalDataVaultService.IsCuratedPayloadFile("bilibili-session.dpapi")
              && !PersonalDataVaultService.IsCuratedPayloadFile("bilibili-harvest-checkpoint.json"),
            "PersonalDataVaultService strictly excludes bilibili-session.dpapi and bilibili-harvest-checkpoint.json");

        string pcA = Path.Combine(root, "curated-a");
        string pcB = Path.Combine(root, "curated-b");
        Directory.CreateDirectory(pcA);
        Directory.CreateDirectory(pcB);

        var t1 = new DateTimeOffset(2026, 8, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 8, 2, 10, 0, 0, TimeSpan.Zero);

        // Seed PC A
        InteractiveTourState.MarkTourSeen(pcA, "main-window");
        new BilibiliHarvestHistoryStore(pcA).AppendEntries([
            new BilibiliCleanupHistoryEntry(t1, "BV1AAA111111", 101, "https://www.bilibili.com/video/BV1AAA111111",
                "Video A", "稍后再看", BilibiliSourceKind.WatchLater, null, [1001UL], "Removed")
        ]);
        var deckA = new WallpaperUsageHistoryStore(pcA);
        deckA.RecordApplied(@"D:\WP\1001\project.json", t1);
        File.WriteAllText(Path.Combine(pcA, "language.txt"), "zh-CN");
        // Write forbidden files into PC B to guarantee they are never exported into the vault archive
        File.WriteAllText(Path.Combine(pcB, "bilibili-session.dpapi"), "SECRET-DPAPI-BYTES");
        File.WriteAllText(Path.Combine(pcB, "bilibili-harvest-checkpoint.json"), """{"version":1,"pending":[]}""");

        // Seed PC B
        InteractiveTourState.MarkTourSeen(pcB, "config-studio");
        new BilibiliHarvestHistoryStore(pcB).AppendEntries([
            new BilibiliCleanupHistoryEntry(t1, "BV1AAA111111", 101, "https://www.bilibili.com/video/BV1AAA111111",
                "Video A", "稍后再看", BilibiliSourceKind.WatchLater, null, [1001UL], "Removed"),
            new BilibiliCleanupHistoryEntry(t2, "BV1BBB222222", 202, "https://www.bilibili.com/video/BV1BBB222222",
                "Video B", "壁纸收藏夹", BilibiliSourceKind.FavoriteFolder, 999, [2002UL], "Removed")
        ]);
        var deckB = new WallpaperUsageHistoryStore(pcB);
        deckB.RecordApplied(@"D:\WP\1001\project.json", t2);
        deckB.RecordApplied(@"D:\WP\2002\project.json", t2);
        File.WriteAllText(Path.Combine(pcB, "language.txt"), "en-US");
        File.WriteAllText(Path.Combine(pcB, "favorites.json"), """["workshop:2002"]""");
        var cfgStoreB = new WallpaperConfigStore(pcB);
        cfgStoreB.SavePreferences(new WallpaperConfigWindowPreferences { Opacity = 0.55, AlwaysOnTop = false });

        using var vault = new PersonalDataVaultService(pcA, Path.Combine(root, "curated-auto"));
        string zipB = Path.Combine(root, "curated-b" + PersonalDataVaultService.BackupExtension);
        var manifest = vault.ExportBackupPackage(pcB, zipB);

        check(manifest.Files.Any(f => f.RelativePath.Equals(InteractiveTourState.FileName, StringComparison.OrdinalIgnoreCase))
              && manifest.Files.Any(f => f.RelativePath.Equals(BilibiliHarvestHistoryStore.FileName, StringComparison.OrdinalIgnoreCase))
              && manifest.Files.Any(f => f.RelativePath.Equals(WallpaperUsageHistoryStore.FileName, StringComparison.OrdinalIgnoreCase))
              && manifest.Files.Any(f => f.RelativePath.Equals("language.txt", StringComparison.OrdinalIgnoreCase))
              && !manifest.Files.Any(f => f.RelativePath.Equals("bilibili-session.dpapi", StringComparison.OrdinalIgnoreCase))
              && !manifest.Files.Any(f => f.RelativePath.Equals("bilibili-harvest-checkpoint.json", StringComparison.OrdinalIgnoreCase)),
            "Vault export packages all 4 new curated stores while strictly omitting secrets and scan checkpoints");

        // Live WallpaperConfigStore held in memory before import -> ReloadFromDisk must pick up imported preferences!
        var liveCfgA = new WallpaperConfigStore(pcA);
        liveCfgA.SavePreferences(new WallpaperConfigWindowPreferences { Opacity = 0.90, AlwaysOnTop = true });

        _ = vault.ImportBackupPackage(zipB, pcA, VaultImportMode.Merge);

        check(InteractiveTourState.HasSeenTour(pcA, "main-window")
              && InteractiveTourState.HasSeenTour(pcA, "config-studio"),
            "Smart Merge unions tour.state.json seen flags from both machines");

        var mergedBili = new BilibiliHarvestHistoryStore(pcA).LoadEntries();
        check(mergedBili.Count == 2 && mergedBili[0].Bvid == "BV1BBB222222" && mergedBili[1].Bvid == "BV1AAA111111",
            "Smart Merge unions and deduplicates bilibili-harvest-history.json ordered newest-first");

        var mergedDeck = new WallpaperUsageHistoryStore(pcA);
        check(mergedDeck.TryGetEntry(@"D:\WP\1001\project.json", out var d1)
              && d1.LastAppliedUnixMs == t2.ToUnixTimeMilliseconds()
              && d1.ApplyCount == 1
              && mergedDeck.TryGetEntry(@"D:\WP\2002\project.json", out _),
            "Smart Merge unions random-deck-history.json idempotently with latest timestamp");

        check(File.ReadAllText(Path.Combine(pcA, "language.txt")).Trim() == "zh-CN",
            "Smart Merge preserves existing local language.txt preference");

        // Replace mode + WallpaperConfigStore.ReloadFromDisk()
        _ = vault.ImportBackupPackage(zipB, pcA, VaultImportMode.Replace);
        liveCfgA.ReloadFromDisk();
        var reloadedPrefs = liveCfgA.GetPreferences();
        check(Math.Abs(reloadedPrefs.Opacity - 0.55) < 0.001 && !reloadedPrefs.AlwaysOnTop
              && File.ReadAllText(Path.Combine(pcA, "language.txt")).Trim() == "en-US",
            "WallpaperConfigStore.ReloadFromDisk() refreshes singleton state after Vault Replace import");

        // B7/H5: visual-scenery-bank.json is a read-only bundled model asset and excluded from new exports (39 curated files incl. pinned-items.json & visual-object-index.json),
        // while legacy backup archives that still include it remain inspectable and restorable without writing it to Library.
        check(PersonalDataVaultService.CuratedRelativeFiles.Length == 39
              && PersonalDataVaultService.CuratedRelativeFiles.Contains(PinnedItemsStore.FileName, StringComparer.OrdinalIgnoreCase)
              && PersonalDataVaultService.CuratedRelativeFiles.Contains(VisualObjectIndex.FileName, StringComparer.OrdinalIgnoreCase)
              && !PersonalDataVaultService.CuratedRelativeFiles.Contains(LocalVisionModels.SceneryBankFile, StringComparer.OrdinalIgnoreCase)
              && !PersonalDataVaultService.IsCuratedPayloadFile(LocalVisionModels.SceneryBankFile),
            "Vault CuratedRelativeFiles has 39 entries including pinned-items.json & visual-object-index.json and excluding bundled visual-scenery-bank.json");

        string legacyZip = Path.Combine(root, "legacy-scenery-bank" + PersonalDataVaultService.BackupExtension);
        byte[] favBytes = Encoding.UTF8.GetBytes("""["workshop:9001"]""");
        byte[] bankBytes = Encoding.UTF8.GetBytes("""{"legacy":true}""");
        var legacyManifest = new VaultManifest(
            SchemaVersion: PersonalDataVaultService.CurrentSchemaVersion,
            AppVersion: "1.0.0-legacy",
            CreatedUtc: t2,
            MachineTag: "OLDPC",
            ProfileTag: "Library",
            Files:
            [
                new VaultFileEntry("favorites.json", "payload/favorites.json", favBytes.Length,
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(favBytes))),
                new VaultFileEntry(LocalVisionModels.SceneryBankFile, "payload/" + LocalVisionModels.SceneryBankFile, bankBytes.Length,
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bankBytes)))
            ],
            Summary: new VaultItemCounts(2, favBytes.Length + bankBytes.Length, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0));
        using (var fs = new FileStream(legacyZip, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
        {
            using (var ms = zip.CreateEntry("vault-manifest.json").Open())
                JsonSerializer.Serialize(ms, legacyManifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            using (var fs1 = zip.CreateEntry("payload/favorites.json").Open())
                fs1.Write(favBytes);
            using (var fs2 = zip.CreateEntry("payload/" + LocalVisionModels.SceneryBankFile).Open())
                fs2.Write(bankBytes);
        }
        string legacyTarget = Path.Combine(root, "legacy-restore");
        Directory.CreateDirectory(legacyTarget);
        var legacyInspection = vault.InspectBackupPackage(legacyZip);
        var legacyReplaceResult = vault.ImportBackupPackage(legacyZip, legacyTarget, VaultImportMode.Replace);
        check(legacyInspection.Manifest.Files.Count == 2
              && legacyReplaceResult.FilesWritten == 1
              && File.Exists(Path.Combine(legacyTarget, "favorites.json"))
              && !File.Exists(Path.Combine(legacyTarget, LocalVisionModels.SceneryBankFile)),
            "B7: Legacy Vault backup containing visual-scenery-bank.json inspects and restores cleanly without writing the model asset");

        // Tampered legacy entry SHA-256 must still fail verification.
        string tamperedLegacyZip = Path.Combine(root, "legacy-scenery-bank-tampered" + PersonalDataVaultService.BackupExtension);
        using (var fs = new FileStream(tamperedLegacyZip, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
        {
            using (var ms = zip.CreateEntry("vault-manifest.json").Open())
                JsonSerializer.Serialize(ms, legacyManifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            using (var fs1 = zip.CreateEntry("payload/favorites.json").Open())
                fs1.Write(favBytes);
            using (var fs2 = zip.CreateEntry("payload/" + LocalVisionModels.SceneryBankFile).Open())
                fs2.Write(Encoding.UTF8.GetBytes("""{"tampered":true}"""));
        }
        bool tamperedRejected = false;
        try { _ = vault.InspectBackupPackage(tamperedLegacyZip); }
        catch (InvalidDataException) { tamperedRejected = true; }
        check(tamperedRejected,
            "B7: Tampered legacy visual-scenery-bank.json inside Vault backup is still rejected by SHA-256 check");
    }

    private static void TestAutoBackupProfileIsolation(string root, Action<bool, string> check)
    {
        string customProfile = Path.Combine(root, "isolated-profile");
        string localAppData = Path.Combine(root, "fake-localappdata");
        string expectedDefault = Path.Combine(localAppData, AppIdentity.Name, "AutoBackup");
        string expectedIsolated = Path.Combine(Path.GetFullPath(customProfile), "AutoBackup");

        check(LocalDataPaths.HasExplicitProfileOverride(["--profile", customProfile], null)
              && LocalDataPaths.HasExplicitProfileOverride(["--windowed"], customProfile)
              && !LocalDataPaths.HasExplicitProfileOverride(["--windowed"], null)
              && !LocalDataPaths.HasExplicitProfileOverride(["--profile"], null)
              && !LocalDataPaths.HasExplicitProfileOverride(["--profile", "--windowed"], null),
            "W5: LocalDataPaths.HasExplicitProfileOverride detects --profile and env overrides accurately");

        check(string.Equals(
                  PersonalDataVaultService.ResolveAutoBackupDirectory(customProfile, hasExplicitProfileOverride: true, localAppData),
                  expectedIsolated,
                  StringComparison.OrdinalIgnoreCase)
              && string.Equals(
                  PersonalDataVaultService.ResolveAutoBackupDirectory(customProfile, hasExplicitProfileOverride: false, localAppData),
                  expectedDefault,
                  StringComparison.OrdinalIgnoreCase),
            "W5: PersonalDataVaultService isolates AutoBackup under active profile when overridden and preserves LocalAppData default");
    }

    private static void TestFormattersAndLocalization(string root, Action<bool, string> check)
    {
        // Pure ZH/EN leaderboard formatter checks (singular vs plural)
        check(UsageStatsFormatters.FormatLeaderboardStatsLine(22, 22, 1, english: false) == "亮屏 22秒 · 显示 22秒 · 切换 1 次",
            "Leaderboard stats line formats cleanly in zh-CN");
        check(UsageStatsFormatters.FormatLeaderboardStatsLine(22, 22, 1, english: true) == "Active 22s · Total 22s · 1 switch",
            "Leaderboard stats line uses singular '1 switch' in en-US");
        check(UsageStatsFormatters.FormatLeaderboardStatsLine(22, 22, 2, english: true) == "Active 22s · Total 22s · 2 switches"
            && UsageStatsFormatters.FormatLeaderboardStatsLine(0, 0, 0, english: true) == "Active 0s · Total 0s · 0 switches",
            "Leaderboard stats line uses plural 'switches' for 0 and >=2 in en-US");

        foreach (string separator in new[] { "，", ", ", " · ", "—", " / ", "／", "：", ": ", " ", " › " })
            check(UsageStatsFormatters.FormatLeaderboardTags(["明日方舟：终末地"], ["明日方舟：终末地" + separator + "佩丽卡"])
                == "明日方舟：终末地 · 佩丽卡", $"Leaderboard removes one complete work prefix at '{separator}'");
        check(UsageStatsFormatters.FormatLeaderboardTags(["Fate", "Fate / Zero"], ["Fate / Zero, Saber", "Fateful"])
            == "Fate · Fate / Zero · Saber · Fateful", "Longest work wins without stripping partial words");
        check(UsageStatsFormatters.FormatLeaderboardTags(["A", "B", "A: II"], ["A: II / Kai", "B / Jo·Jo", "C"])
            == "A · B · A: II / Kai · Jo·Jo", "Undisplayed works and punctuation inside names survive the two-tag limit");
        check(UsageStatsFormatters.FormatLeaderboardTags([" Work ", "WORK"], ["work", "Work，A", "A", "Work / B"])
            == "Work · A · B", "Repeated labels and empty suffixes do not consume character slots");
        check(UsageStatsFormatters.FormatLeaderboardTags([], [" A / B "]) == "A / B"
            && UsageStatsFormatters.FormatLeaderboardTags(["Title"], ["Title"]) == "Title",
            "Standalone characters keep their context and identical names appear once");

        // Verify UiText.json disambiguates Application wallpaper type vs Apply action verb
        check(UsageStatsFormatters.FormatWallpaperType("application") == "应用程序",
            "Application wallpaper type uses 应用程序 key instead of action verb 应用");
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("WallArchivist.UiText.json");
        check(stream is not null, "Embedded UiText.json resource is present");
        using var doc = JsonDocument.Parse(stream!);
        var en = doc.RootElement.GetProperty("English");
        check(en.GetProperty("应用程序").GetString() == "Application"
            && en.GetProperty("应用").GetString() == "Apply",
            "UiText.json translates 应用程序 -> Application while preserving 应用 -> Apply");
        check(en.GetProperty("换一批").GetString() == "Draw"
            && en.GetProperty("换掉未锁定 ({0})").GetString() == "Redraw ({0})"
            && en.GetProperty("总览与排行").GetString() == "Overview"
            && en.GetProperty("壁纸显示总时长").GetString() == "Wallpaper duration"
            && en.GetProperty("使用哔哩哔哩 App 扫码登录").GetString() == "Sign in with the Bilibili app"
            && en.GetProperty("等待扫码").GetString() == "Waiting for scan"
            && en.GetProperty("确认执行").GetString() == "Confirm actions",
            "UiText.json carries all refined v1.0.0 secondary tool English labels");
    }
}
