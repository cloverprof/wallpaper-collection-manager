using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WaveM10IntegrityChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckUpdaterUacCancelAndLaunchHandling(check);
        CheckUpdaterSha256AndDownloadHardening(check);
        CheckVaultImportVsAutoBackupConcurrency(check);
        CheckMalformedSharePackNullCollections(check);
        CheckWallpaperSetsReloadBeforeWriteAndLifecycleGuards(check);
        CheckVaultMergeRingBufferNonInflationAndFilterRecipes(check);
        Console.WriteLine("Wave M10 security, crash & data-integrity checks passed (6 suites).");
    }

    private static void CheckUpdaterUacCancelAndLaunchHandling(Action<bool, string> check)
    {
        var uacCancel = new Win32Exception(1223, "The operation was canceled by the user.");
        var avBlock = new Win32Exception(225, "Operation did not complete successfully because the file contains a virus.");
        var timeout = new TimeoutException("Timed out");
        var opCancel = new OperationCanceledException();

        check(AppUpdateService.IsUacCancelledException(uacCancel)
            && !AppUpdateService.IsUacCancelledException(avBlock)
            && !AppUpdateService.IsUacCancelledException(timeout),
            "M10 #1: IsUacCancelledException identifies ERROR_CANCELLED (1223) specifically");

        string uacMsg = AppUpdateService.FormatUpdateFailureMessage(uacCancel, out bool uacCancelled);
        string opMsg = AppUpdateService.FormatUpdateFailureMessage(opCancel, out bool opCancelled);
        string avMsg = AppUpdateService.FormatUpdateFailureMessage(avBlock, out bool avCancelled);
        string timeoutMsg = AppUpdateService.FormatUpdateFailureMessage(timeout, out bool timeoutCancelled);

        check(uacCancelled && !string.IsNullOrWhiteSpace(uacMsg) && !uacMsg.Contains("失败", StringComparison.Ordinal)
            && opCancelled && !string.IsNullOrWhiteSpace(opMsg)
            && !avCancelled && avMsg.Contains(avBlock.Message, StringComparison.Ordinal)
            && !timeoutCancelled && timeoutMsg.Contains(timeout.Message, StringComparison.Ordinal),
            "M10 #1: UAC cancel formats as calm retryable message while AV block & timeout format as handled error");

        var repo = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "MainPage.Updater.cs");
        check(repo is not null, "M10 #1: Locate MainPage.Updater.cs");
        if (repo is not null)
        {
            string updaterUi = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Views", "MainPage.Updater.cs"));
            check(updaterUi.Contains("catch (System.ComponentModel.Win32Exception ex) when (AppUpdateService.IsUacCancelledException(ex))", StringComparison.Ordinal)
                && updaterUi.Contains("catch (Exception ex) when (ex is not OutOfMemoryException)", StringComparison.Ordinal)
                && updaterUi.Contains("if (dialogClosed || App.Current.IsExiting || token.IsCancellationRequested) return;", StringComparison.Ordinal),
                "M10 #1: MainPage.Updater.cs catches Win32Exception UAC cancel & non-OOM exceptions safely inside async void handler");

            string updaterSvc = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Services", "AppUpdateService.cs"));
            check(updaterSvc.Contains("if (setupProc is null)", StringComparison.Ordinal)
                && updaterSvc.Contains("if (psProc is null)", StringComparison.Ordinal),
                "M10 #1: LaunchStagedUpdate validates non-null Process before caller exits");
        }
    }

    private static void CheckUpdaterSha256AndDownloadHardening(Action<bool, string> check)
    {
        // 1. Installed release without .exe.sha256 must NOT claim HasInstallerPayload
        const string noShaInstallerJson = """
        {
          "tag_name": "v0.9.0",
          "draft": false,
          "html_url": "https://github.com/cloverprof/wallpaper-collection-manager/releases/tag/v0.9.0",
          "assets": [
            {
              "name": "WallArchivist-Setup-0.9.0-win-x64.exe",
              "browser_download_url": "https://github.com/cloverprof/wallpaper-collection-manager/releases/download/v0.9.0/WallArchivist-Setup-0.9.0-win-x64.exe",
              "size": 1024
            }
          ]
        }
        """;
        var parsedNoSha = AppUpdateService.ParseLatestReleaseJson(noShaInstallerJson);
        check(parsedNoSha is not null
            && parsedNoSha.InstallerAsset is not null
            && parsedNoSha.InstallerSha256Asset is null
            && !parsedNoSha.HasInstallerPayload,
            "M10 #2: HasInstallerPayload requires InstallerSha256Asset");

        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-m10-upd-");
        try
        {
            byte[] exeBytes = Encoding.UTF8.GetBytes("MZ-FAKE-INSTALLER-PAYLOAD-FOR-SHA-TEST-0123456789");
            string realSha = Convert.ToHexString(SHA256.HashData(exeBytes)).ToLowerInvariant();
            string wrongSha = new string('a', 64);

            const string exeUrl = "https://github.com/cloverprof/wallpaper-collection-manager/releases/download/v0.9.0/WallArchivist-Setup-0.9.0-win-x64.exe";
            const string shaUrl = "https://github.com/cloverprof/wallpaper-collection-manager/releases/download/v0.9.0/WallArchivist-Setup-0.9.0-win-x64.exe.sha256";
            const string cdnUrl = "https://objects.githubusercontent.com/github-production-release-asset-123/WallArchivist-Setup-0.9.0-win-x64.exe";

            var releaseWithSha = new AppReleaseInfo(
                "v0.9.0", new AppSemVer(0, 9, 0), "v0.9.0", "", AppUpdateService.ReleasesPageUrl, null,
                null, null,
                new AppReleaseAsset("WallArchivist-Setup-0.9.0-win-x64.exe", exeUrl, exeBytes.Length),
                new AppReleaseAsset("WallArchivist-Setup-0.9.0-win-x64.exe.sha256", shaUrl, 96));

            // 2. Installed mode without SHA-256 asset rejects cleanly
            bool missingShaRejected = false;
            try
            {
                _ = AppUpdateService.DownloadAndStageUpdateAsync(
                    parsedNoSha!, null, CancellationToken.None,
                    installModeOverride: AppInstallMode.Installed,
                    workDirOverride: Path.Combine(tempDir.FullName, "no-sha")).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException) { missingShaRejected = true; }
            check(missingShaRejected, "M10 #2: Installed updater rejects release missing installer SHA-256");

            // 3. Installed mode with valid SHA-256 & trusted CDN redirect succeeds
            using (var validClient = new HttpClient(new StubHttpHandler((req, _) =>
            {
                string u = req.RequestUri!.AbsoluteUri;
                if (u == shaUrl)
                {
                    var r = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = new HttpRequestMessage(HttpMethod.Get, shaUrl),
                        Content = new StringContent($"{realSha}  WallArchivist-Setup-0.9.0-win-x64.exe\n", Encoding.UTF8, "text/plain")
                    };
                    return Task.FromResult(r);
                }
                var body = new ByteArrayContent(exeBytes);
                body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                body.Headers.ContentLength = exeBytes.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, cdnUrl),
                    Content = body
                });
            })))
            {
                string staged = AppUpdateService.DownloadAndStageUpdateAsync(
                    releaseWithSha, null, CancellationToken.None,
                    httpClient: validClient,
                    installModeOverride: AppInstallMode.Installed,
                    workDirOverride: Path.Combine(tempDir.FullName, "good-exe")).GetAwaiter().GetResult();
                check(File.Exists(staged) && File.ReadAllBytes(staged).SequenceEqual(exeBytes),
                    "M10 #2: Installed updater stages verified .exe from trusted CDN redirect");
            }

            // 4. Installed mode with mismatched SHA-256 deletes staged .exe and throws InvalidDataException
            string badShaDir = Path.Combine(tempDir.FullName, "bad-sha");
            bool mismatchRejected = false;
            using (var badShaClient = new HttpClient(new StubHttpHandler((req, _) =>
            {
                string u = req.RequestUri!.AbsoluteUri;
                if (u == shaUrl)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = new HttpRequestMessage(HttpMethod.Get, shaUrl),
                        Content = new StringContent($"{wrongSha}  WallArchivist-Setup-0.9.0-win-x64.exe\n", Encoding.UTF8, "text/plain")
                    });
                }
                var body = new ByteArrayContent(exeBytes);
                body.Headers.ContentLength = exeBytes.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, cdnUrl),
                    Content = body
                });
            })))
            {
                try
                {
                    _ = AppUpdateService.DownloadAndStageUpdateAsync(
                        releaseWithSha, null, CancellationToken.None,
                        httpClient: badShaClient,
                        installModeOverride: AppInstallMode.Installed,
                        workDirOverride: badShaDir).GetAwaiter().GetResult();
                }
                catch (InvalidDataException) { mismatchRejected = true; }
            }
            check(mismatchRejected && !File.Exists(Path.Combine(badShaDir, "WallArchivist-Setup-0.9.0-win-x64.exe")),
                "M10 #2: Mismatched installer SHA-256 throws InvalidDataException and deletes staged .exe");

            // 5. Post-redirect untrusted host is rejected
            string redirectOut = Path.Combine(tempDir.FullName, "redirect.exe");
            bool untrustedRedirectRejected = false;
            using (var redirectClient = new HttpClient(new StubHttpHandler((_, _) =>
            {
                var body = new ByteArrayContent(exeBytes);
                body.Headers.ContentLength = exeBytes.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://captive-portal.evil.example/setup.exe"),
                    Content = body
                });
            })))
            {
                try
                {
                    AppUpdateService.DownloadFileAsync(exeUrl, redirectOut, exeBytes.Length, null, "dl", CancellationToken.None, redirectClient)
                        .GetAwaiter().GetResult();
                }
                catch (InvalidDataException) { untrustedRedirectRejected = true; }
            }
            check(untrustedRedirectRejected && !File.Exists(redirectOut),
                "M10 #2: DownloadFileAsync rejects post-redirect untrusted host");

            // 6. HTTP 200 text/html error page is rejected
            string htmlOut = Path.Combine(tempDir.FullName, "html.exe");
            bool htmlRejected = false;
            using (var htmlClient = new HttpClient(new StubHttpHandler((_, _) =>
            {
                var body = new StringContent("<html><body>Portal Login</body></html>", Encoding.UTF8, "text/html");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, cdnUrl),
                    Content = body
                });
            })))
            {
                try
                {
                    AppUpdateService.DownloadFileAsync(exeUrl, htmlOut, 0, null, "dl", CancellationToken.None, htmlClient)
                        .GetAwaiter().GetResult();
                }
                catch (InvalidDataException) { htmlRejected = true; }
            }
            check(htmlRejected && !File.Exists(htmlOut),
                "M10 #2: DownloadFileAsync rejects HTTP 200 text/html error pages cleanly");

            // 7. Truncated stream (Content-Length mismatch) throws and deletes partial file
            string truncOut = Path.Combine(tempDir.FullName, "truncated.exe");
            bool truncRejected = false;
            using (var truncClient = new HttpClient(new StubHttpHandler((_, _) =>
            {
                var content = new TruncatedContent(exeBytes[..10], declaredLength: exeBytes.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, cdnUrl),
                    Content = content
                });
            })))
            {
                try
                {
                    AppUpdateService.DownloadFileAsync(exeUrl, truncOut, exeBytes.Length, null, "dl", CancellationToken.None, truncClient)
                        .GetAwaiter().GetResult();
                }
                catch (InvalidDataException) { truncRejected = true; }
            }
            check(truncRejected && !File.Exists(truncOut),
                "M10 #2: DownloadFileAsync rejects truncated response (Content-Length mismatch) and deletes partial file");

            // 8. Internal download timeout throws TimeoutException (not OperationCanceledException)
            string timeoutOut = Path.Combine(tempDir.FullName, "timeout.exe");
            bool timeoutThrewTimeoutEx = false;
            using (var slowClient = new HttpClient(new StubHttpHandler(async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK);
            })))
            {
                try
                {
                    AppUpdateService.DownloadFileAsync(
                        exeUrl, timeoutOut, 100, null, "dl",
                        CancellationToken.None, slowClient,
                        timeoutOverride: TimeSpan.FromMilliseconds(40)).GetAwaiter().GetResult();
                }
                catch (TimeoutException) { timeoutThrewTimeoutEx = true; }
            }
            check(timeoutThrewTimeoutEx && !File.Exists(timeoutOut),
                "M10 #2: DownloadFileAsync converts internal download timeout into TimeoutException");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void CheckVaultImportVsAutoBackupConcurrency(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-m10-vault-race-");
        try
        {
            string liveProfile = Path.Combine(tempDir.FullName, "live-profile");
            string autoDir = Path.Combine(tempDir.FullName, "auto-backup");
            string sourceProfile = Path.Combine(tempDir.FullName, "restore-source");
            Directory.CreateDirectory(liveProfile);
            Directory.CreateDirectory(sourceProfile);

            var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

            // Build source backup with restored wallpaper workshop:7777 (42 switches)
            var restoredState = new PersistedUsageState
            {
                Version = 1,
                Records = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["workshop:7777"] = new WallpaperUsageRecord
                    {
                        WallpaperKey = "workshop:7777",
                        TitleSnapshot = "Restored Hero",
                        SwitchCount = 42,
                        ActiveScreenSeconds = 9000,
                        CalendarSpanSeconds = 18000,
                        LongestStreakSeconds = 3600,
                        FirstUsedUtc = t0,
                        LastUsedUtc = t0.AddHours(5)
                    }
                },
                RecentSessions = [],
                UpdatedUtc = t0.AddHours(5)
            };
            File.WriteAllText(Path.Combine(sourceProfile, WallpaperUsageTracker.FileName),
                JsonSerializer.Serialize(restoredState, ClassificationRules.JsonOptions));

            string backupZip = Path.Combine(tempDir.FullName, "restore" + PersonalDataVaultService.BackupExtension);
            using (var exporter = new PersonalDataVaultService(sourceProfile, Path.Combine(tempDir.FullName, "exp-auto"), () => t0.AddHours(6)))
            {
                _ = exporter.ExportBackupPackage(sourceProfile, backupZip, "RESTORE-SRC");
            }

            // Live profile starts with stale in-memory state (workshop:9001)
            using var tracker = new WallpaperUsageTracker(
                liveProfile,
                utcNow: () => t0.AddHours(8),
                enableSystemHooks: false,
                enableBackgroundTimer: false,
                flushIntervalSeconds: 3600);
            tracker.RecordWallpaperSwitch("workshop:9001", "Stale Pre-Import", UsageSwitchSource.App);
            tracker.Flush();

            var clock = t0.AddHours(9);
            using var vault = new PersonalDataVaultService(
                liveProfile,
                autoDir,
                utcNow: () => clock,
                minAutoBackupIntervalSeconds: 0,
                usageTracker: tracker);

            // Run an initial auto-backup so _lastAutoFingerprint is populated
            var initialAuto = vault.RunAutoBackup(enabled: true, force: true);
            check(initialAuto.Performed, "M10 #3: Initial auto-backup populates fingerprint");

            // Arm debounce timer AND hammer RunAutoBackup concurrently while ImportBackupPackage replaces the profile
            vault.RequestDebouncedAutoBackup(enabled: true, extraBackupFolder: null, debounceMs: 250);

            using var stopStress = new CancellationTokenSource();
            var bgAutoTask = Task.Run(() =>
            {
                while (!stopStress.IsCancellationRequested)
                {
                    _ = vault.RunAutoBackup(enabled: true, force: false, ignoreInterval: true);
                    Thread.Yield();
                }
            });

            Thread.Sleep(30);
            _ = vault.ImportBackupPackage(backupZip, liveProfile, VaultImportMode.Replace);
            Thread.Sleep(320); // Wait past the 250ms debounce window to confirm suppressed timer never clobbers restored state
            stopStress.Cancel();
            bgAutoTask.GetAwaiter().GetResult();

            var diskAfter = WallpaperUsageTracker.TryReadPersistedState(Path.Combine(liveProfile, WallpaperUsageTracker.FileName));
            var liveAfter = tracker.GetLiveStateSnapshot();

            check(diskAfter is not null
                && diskAfter.Records.TryGetValue("workshop:7777", out var diskRec)
                && diskRec.SwitchCount == 42
                && !diskAfter.Records.ContainsKey("workshop:9001"),
                "M10 #3: Concurrent auto-backup / debounce timer never clobbers restored usage-stats.json with stale memory");

            check(liveAfter.Records.TryGetValue("workshop:7777", out var liveRec)
                && liveRec.SwitchCount == 42
                && !liveAfter.Records.ContainsKey("workshop:9001"),
                "M10 #3: ImportBackupPackage reloads live _usageTracker under _autoGate immediately after restore");

            // Verify fingerprint was reset and next auto-backup snapshots the restored state cleanly
            clock = clock.AddMinutes(5);
            var postAuto = vault.RunAutoBackup(enabled: true, force: false, ignoreInterval: true);
            string latestAutoZip = Path.Combine(autoDir, PersonalDataVaultService.LatestAutoBackupFileName);
            check(File.Exists(latestAutoZip), "M10 #3: Latest auto-backup zip exists after restore");
            var inspectedLatest = vault.InspectBackupPackage(latestAutoZip);
            check(inspectedLatest.Manifest.Summary.TrackedWallpaperCount == 1
                && inspectedLatest.Manifest.Summary.TotalActiveScreenSeconds == 9000,
                $"M10 #3: Post-restore auto-backup reflects restored profile cleanly (performed={postAuto.Performed})");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void CheckMalformedSharePackNullCollections(Action<bool, string> check)
    {
        const string malformedJson = """
        {
          "format": "wallarchivist-share-pack-v1",
          "version": 1,
          "title": "Malformed Collections Pack",
          "items": [
            {
              "workshopId": "5100000001",
              "title": "Null Element Arrays",
              "rating": "Everyone",
              "sizeBytes": 1024,
              "workIds": [null, "   ", "\u0000"],
              "characters": [null, {}, {"workId": null, "characterId": "c1"}, {"workId": "w1", "characterId": "  "}],
              "sceneryIds": [null, "  "],
              "customTags": [null, "  "]
            },
            {
              "workshopId": "5100000002",
              "title": "Omitted Arrays",
              "rating": "Everyone",
              "sizeBytes": 2048
            },
            {
              "workshopId": "5100000003",
              "title": "Mixed Valid And Null",
              "rating": "Everyone",
              "sizeBytes": 4096,
              "workIds": [null, "waves", "waves", "  "],
              "characters": [null, {"workId": "waves", "characterId": "jinhsi"}, {"workId": "waves", "characterId": "jinhsi"}],
              "sceneryIds": [null, "night", "night"],
              "customTags": [null, "4K", "4k"]
            }
          ]
        }
        """;

        var parsed = WallpaperSharePack.Parse(malformedJson);
        check(parsed.Items.Length == 3
            && parsed.Items[0].WorkIds is { Length: 0 }
            && parsed.Items[0].Characters is { Length: 0 }
            && parsed.Items[0].SceneryIds is { Length: 0 }
            && parsed.Items[0].CustomTags is { Length: 0 }
            && parsed.Items[1].WorkIds is { Length: 0 }
            && parsed.Items[1].Characters is { Length: 0 }
            && parsed.Items[2].WorkIds is ["waves"]
            && parsed.Items[2].Characters is [var ch] && ch == new CharacterReference("waves", "jinhsi")
            && parsed.Items[2].SceneryIds is ["night"]
            && parsed.Items[2].CustomTags is ["4K"],
            "M10 #4: WallpaperSharePack.Parse normalizes null/malformed WorkIds, Characters, SceneryIds, and CustomTags");

        var allIds = new HashSet<ulong> { 5100000001UL, 5100000002UL, 5100000003UL };
        var groups = parsed.SummarizeWorkGroups(new HashSet<ulong>(), WallpaperRatingFilter.All);
        string? patchJson = parsed.BuildRulesPatchJsonForSelection(allIds);
        var setTree = parsed.BuildWallpaperSetForSelection(allIds, "Malformed Set");
        string readable = parsed.BuildReadableLinkListText();

        check(groups.Length == 2
            && !string.IsNullOrEmpty(patchJson)
            && setTree is not null
            && readable.Contains("5100000001", StringComparison.Ordinal)
            && readable.Contains("5100000003", StringComparison.Ordinal),
            "M10 #4: Parsed malformed share pack runs SummarizeWorkGroups, BuildRulesPatchJsonForSelection, BuildWallpaperSetForSelection, and BuildReadableLinkListText cleanly");

        // Also test a directly constructed pack (bypassing Parse) containing null elements inside arrays
        var unparsedPack = new WallpaperSharePack(
            WallpaperSharePack.CurrentFormat,
            WallpaperSharePack.CurrentVersion,
            "Direct Pack",
            null,
            DateTimeOffset.UtcNow,
            [
                new SharedWallpaperEntry(
                    "5100000009", "Direct Nulls", null, "scene", "Everyone", 512,
                    [null!],
                    [null!, new CharacterReference(null!, null!)],
                    [null!],
                    [null!],
                    null)
            ],
            null,
            null);
        var directGroups = unparsedPack.SummarizeWorkGroups(new HashSet<ulong>(), WallpaperRatingFilter.All);
        string? directPatch = unparsedPack.BuildRulesPatchJsonForSelection(new HashSet<ulong> { 5100000009UL });
        var directSet = unparsedPack.BuildWallpaperSetForSelection(new HashSet<ulong> { 5100000009UL }, "Direct");
        string directText = unparsedPack.BuildReadableLinkListText();
        check(directGroups.Length == 1 && directPatch is null && directSet is not null && directText.Contains("5100000009", StringComparison.Ordinal),
            "M10 #4: Import/summary paths defend against null elements even when Parse() is bypassed");
    }

    private static void CheckWallpaperSetsReloadBeforeWriteAndLifecycleGuards(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-m10-sets-");
        try
        {
            // Case A: Disk updated concurrently while keeping destination folder -> reload-before-write preserves restored sibling set!
            var liveStore = new WallpaperSetStore(tempDir.FullName);
            liveStore.Load();
            Guid destId = liveStore.CreateFolder(null, "Main Set");
            _ = liveStore.CreateFolder(destId, "Original Child");

            // Simulate concurrent Vault restore / Undo writing a new root set directly to disk
            var diskWriter = new WallpaperSetStore(tempDir.FullName);
            diskWriter.Load();
            Guid restoredSiblingId = diskWriter.CreateFolder(null, "Restored From Vault");
            diskWriter.AddWallpapers(restoredSiblingId, [new WallpaperSetItem("workshop:8888", "Restored Wallpaper")]);

            var importTree = new WallpaperSetImport(
                "Imported Category",
                [new WallpaperSetItem("workshop:9999", "Imported Wallpaper")],
                []);

            var imported = liveStore.ImportFolderAfterOptionalReload(destId, importTree, reloadFromDiskFirst: true);
            check(imported is not null, "M10 #5: ImportFolderAfterOptionalReload succeeds when destination still exists after reload");

            var verifyA = new WallpaperSetStore(tempDir.FullName);
            verifyA.Load();
            check(verifyA.Find(restoredSiblingId) is not null
                && verifyA.Find(imported!.Id) is not null
                && verifyA.WallpapersIn([restoredSiblingId]).Any(w => w.Key == "workshop:8888")
                && verifyA.WallpapersIn([imported.Id]).Any(w => w.Key == "workshop:9999"),
                "M10 #5: Reload-before-write preserves concurrently restored wallpaper sets on disk while applying import");

            // Case B: Disk replaced concurrently removing destination folder -> abort cleanly without overwriting disk!
            var diskReplacer = new WallpaperSetStore(tempDir.FullName);
            diskReplacer.Load();
            diskReplacer.RemoveFolder(destId);
            Guid freshRootId = diskReplacer.CreateFolder(null, "Only After Vault Replace");

            var aborted = liveStore.ImportFolderAfterOptionalReload(destId, importTree, reloadFromDiskFirst: true);
            var verifyB = new WallpaperSetStore(tempDir.FullName);
            verifyB.Load();
            check(aborted is null
                && verifyB.Find(destId) is null
                && verifyB.Find(freshRootId) is not null
                && verifyB.Find(restoredSiblingId) is not null,
                "M10 #5: Reload-before-write aborts cleanly when destination disappeared on disk and never clobbers restored sets");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }

        // Source-level verification of RO_E_CLOSED / unloaded / hidden guards in WallpaperSetsView async void handlers
        var repo = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "WallpaperSetsView.Import.cs");
        check(repo is not null, "M10 #5: Locate WallpaperSetsView source files");
        if (repo is not null)
        {
            string importCs = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Views", "WallpaperSetsView.Import.cs"));
            string smartCs = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Views", "WallpaperSetsView.SmartSets.cs"));
            string xamlCs = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Views", "WallpaperSetsView.xaml.cs"));

            check(importCs.Contains("if (_isDisposed || _isUnloaded || App.Current.IsExiting || Visibility != Visibility.Visible)", StringComparison.Ordinal)
                && importCs.Contains("ImportFolderAfterOptionalReload(destination, tree, pendingReload)", StringComparison.Ordinal)
                && importCs.Contains("catch (System.Runtime.InteropServices.COMException", StringComparison.Ordinal),
                "M10 #5: ImportIntoSet_Click guards disposed/unloaded/hidden state, catches COMException, and reloads before writing");

            check(smartCs.Contains("if (_busy || !_loaded || _isDisposed || _isUnloaded || App.Current.IsExiting || Visibility != Visibility.Visible", StringComparison.Ordinal)
                && smartCs.Contains("catch (System.Runtime.InteropServices.COMException", StringComparison.Ordinal)
                && smartCs.Contains("catch (Exception ex) when (ex is not OutOfMemoryException)", StringComparison.Ordinal),
                "M10 #5: RemoveSelectedFromSet_Click guards disposed/unloaded/hidden state and wraps async void in try/catch");

            check(xamlCs.Contains("if (!_isDisposed && !_isUnloaded && !App.Current.IsExiting)\r\n                    ReloadFromDisk();", StringComparison.Ordinal)
                || xamlCs.Contains("if (!_isDisposed && !_isUnloaded && !App.Current.IsExiting)\n                    ReloadFromDisk();", StringComparison.Ordinal),
                "M10 #5: TryShowSetDialogAsync guards ReloadFromDisk() against disposed/unloaded/exiting state");
        }
    }

    private static void CheckVaultMergeRingBufferNonInflationAndFilterRecipes(Action<bool, string> check)
    {
        var t0 = new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

        // 6A-1: Ancestor backup (50 switches, 2 recent sessions at T1) merged into same PC after >250 global switches
        // rolled out all <=T1 sessions and added 1 new switch at T2 (51 switches total) -> MUST stay 51 (NOT 101!).
        var ancestorBackup = new PersistedUsageState
        {
            Version = 1,
            Records = new(StringComparer.OrdinalIgnoreCase)
            {
                ["workshop:5001"] = new WallpaperUsageRecord
                {
                    WallpaperKey = "workshop:5001",
                    TitleSnapshot = "Ancient Favorite",
                    SwitchCount = 50,
                    ActiveScreenSeconds = 10_000,
                    CalendarSpanSeconds = 20_000,
                    LongestStreakSeconds = 3_600,
                    FirstUsedUtc = t0,
                    LastUsedUtc = t1
                }
            },
            RecentSessions =
            [
                new WallpaperUsageSession
                {
                    WallpaperKey = "workshop:5001", TitleSnapshot = "Ancient Favorite",
                    StartUtc = t1.AddMinutes(-30), EndUtc = t1.AddMinutes(-20),
                    CalendarSpanSeconds = 600, ActiveScreenSeconds = 400, Source = UsageSwitchSource.App
                },
                new WallpaperUsageSession
                {
                    WallpaperKey = "workshop:5001", TitleSnapshot = "Ancient Favorite",
                    StartUtc = t1.AddMinutes(-10), EndUtc = t1,
                    CalendarSpanSeconds = 600, ActiveScreenSeconds = 400, Source = UsageSwitchSource.App
                }
            ],
            UpdatedUtc = t1
        };

        var currentAfterRollout = new PersistedUsageState
        {
            Version = 1,
            Records = new(StringComparer.OrdinalIgnoreCase)
            {
                ["workshop:5001"] = new WallpaperUsageRecord
                {
                    WallpaperKey = "workshop:5001",
                    TitleSnapshot = "Ancient Favorite",
                    SwitchCount = 51,
                    ActiveScreenSeconds = 10_120,
                    CalendarSpanSeconds = 20_200,
                    LongestStreakSeconds = 3_600,
                    FirstUsedUtc = t0,
                    LastUsedUtc = t2
                }
            },
            RecentSessions =
            [
                new WallpaperUsageSession
                {
                    WallpaperKey = "workshop:5001", TitleSnapshot = "Ancient Favorite",
                    StartUtc = t2.AddSeconds(-200), EndUtc = t2,
                    CalendarSpanSeconds = 200, ActiveScreenSeconds = 120, Source = UsageSwitchSource.App
                }
            ],
            UpdatedUtc = t2
        };

        var mergedForward = WallpaperUsageTracker.MergePersistedStates(currentAfterRollout, ancestorBackup);
        var recFwd = mergedForward.Records["workshop:5001"];
        check(recFwd.SwitchCount == 51
            && recFwd.ActiveScreenSeconds == 10_120
            && recFwd.CalendarSpanSeconds == 20_200,
            $"M10 #6A: Merging ancestor backup after >250-session rollout does not double-count (got switches={recFwd.SwitchCount}, active={recFwd.ActiveScreenSeconds})");

        var mergedReverse = WallpaperUsageTracker.MergePersistedStates(ancestorBackup, currentAfterRollout);
        var recRev = mergedReverse.Records["workshop:5001"];
        check(recRev.SwitchCount == 51
            && recRev.ActiveScreenSeconds == 10_120
            && recRev.CalendarSpanSeconds == 20_200,
            $"M10 #6A: Merging newer backup onto older ancestor is symmetric with zero inflation (got switches={recRev.SwitchCount})");

        // 6A-2: Diverged cross-PC branches sharing same rolled-out 50-switch ancestor (PC A +2 recent, PC B +3 recent) -> 55 (NOT 105!)
        var pcA = new PersistedUsageState
        {
            Version = 1,
            Records = new(StringComparer.OrdinalIgnoreCase)
            {
                ["workshop:5001"] = new WallpaperUsageRecord
                {
                    WallpaperKey = "workshop:5001",
                    SwitchCount = 52, ActiveScreenSeconds = 10_200, CalendarSpanSeconds = 20_400,
                    LongestStreakSeconds = 3_600, FirstUsedUtc = t0, LastUsedUtc = t2
                }
            },
            RecentSessions =
            [
                new WallpaperUsageSession { WallpaperKey = "workshop:5001", StartUtc = t2.AddHours(-2), EndUtc = t2.AddHours(-2).AddSeconds(200), CalendarSpanSeconds = 200, ActiveScreenSeconds = 100 },
                new WallpaperUsageSession { WallpaperKey = "workshop:5001", StartUtc = t2.AddHours(-1), EndUtc = t2.AddHours(-1).AddSeconds(200), CalendarSpanSeconds = 200, ActiveScreenSeconds = 100 }
            ],
            UpdatedUtc = t2
        };
        var pcB = new PersistedUsageState
        {
            Version = 1,
            Records = new(StringComparer.OrdinalIgnoreCase)
            {
                ["workshop:5001"] = new WallpaperUsageRecord
                {
                    WallpaperKey = "workshop:5001",
                    SwitchCount = 53, ActiveScreenSeconds = 10_300, CalendarSpanSeconds = 20_600,
                    LongestStreakSeconds = 3_600, FirstUsedUtc = t0, LastUsedUtc = t2.AddHours(1)
                }
            },
            RecentSessions =
            [
                new WallpaperUsageSession { WallpaperKey = "workshop:5001", StartUtc = t2.AddMinutes(10), EndUtc = t2.AddMinutes(10).AddSeconds(200), CalendarSpanSeconds = 200, ActiveScreenSeconds = 100 },
                new WallpaperUsageSession { WallpaperKey = "workshop:5001", StartUtc = t2.AddMinutes(20), EndUtc = t2.AddMinutes(20).AddSeconds(200), CalendarSpanSeconds = 200, ActiveScreenSeconds = 100 },
                new WallpaperUsageSession { WallpaperKey = "workshop:5001", StartUtc = t2.AddMinutes(30), EndUtc = t2.AddMinutes(30).AddSeconds(200), CalendarSpanSeconds = 200, ActiveScreenSeconds = 100 }
            ],
            UpdatedUtc = t2.AddHours(1)
        };
        var mergedDiverged = WallpaperUsageTracker.MergePersistedStates(pcA, pcB);
        var recDiv = mergedDiverged.Records["workshop:5001"];
        check(recDiv.SwitchCount == 55
            && recDiv.ActiveScreenSeconds == 10_500
            && recDiv.CalendarSpanSeconds == 21_000,
            $"M10 #6A: Diverged branches sharing rolled-out history deduplicate ancestor and sum distinct recent sessions (switches={recDiv.SwitchCount})");

        // 6A-3: Truly independent PCs (different FirstUsedUtc) still sum their separate histories
        var independentOtherPc = new PersistedUsageState
        {
            Version = 1,
            Records = new(StringComparer.OrdinalIgnoreCase)
            {
                ["workshop:5001"] = new WallpaperUsageRecord
                {
                    WallpaperKey = "workshop:5001",
                    SwitchCount = 30, ActiveScreenSeconds = 4_000, CalendarSpanSeconds = 8_000,
                    LongestStreakSeconds = 1_200, FirstUsedUtc = t0.AddDays(40), LastUsedUtc = t1
                }
            },
            RecentSessions = [],
            UpdatedUtc = t1
        };
        var mergedIndep = WallpaperUsageTracker.MergePersistedStates(currentAfterRollout, independentOtherPc);
        check(mergedIndep.Records["workshop:5001"].SwitchCount == 81
            && mergedIndep.Records["workshop:5001"].ActiveScreenSeconds == 14_120,
            "M10 #6A: Truly independent PCs with distinct FirstUsedUtc still sum their separate usage histories");

        // 6B: Vault Merge preserves FilterRecipes (unions by Id/Name, newer UpdatedUtc wins)
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-m10-recipes-");
        try
        {
            string dirA = Path.Combine(tempDir.FullName, "pc-a");
            string dirB = Path.Combine(tempDir.FullName, "pc-b");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);

            var cfgA = new WallpaperConfigStore(dirA);
            cfgA.SaveFilterRecipe(new WallpaperFilterRecipe
            {
                Id = "recipe-a", Name = "Cyber Neon", Brightness = 60, Contrast = 58, BaseLutId = "cyber",
                CreatedUtc = t1, UpdatedUtc = t1
            });
            cfgA.SaveFilterRecipe(new WallpaperFilterRecipe
            {
                Id = "recipe-shared", Name = "Warm Film", Brightness = 55, Contrast = 52, BaseLutId = "kodak",
                CreatedUtc = t1, UpdatedUtc = t1
            });

            var cfgB = new WallpaperConfigStore(dirB);
            cfgB.SaveFilterRecipe(new WallpaperFilterRecipe
            {
                Id = "recipe-b", Name = "Ice Mist", Brightness = 72, Contrast = 48, BaseLutId = "nordic",
                CreatedUtc = t2, UpdatedUtc = t2
            });
            cfgB.SaveFilterRecipe(new WallpaperFilterRecipe
            {
                Id = "recipe-shared", Name = "Warm Film", Brightness = 68, Contrast = 62, BaseLutId = "kodak",
                CreatedUtc = t1, UpdatedUtc = t2
            });

            // Stamp deterministic UpdatedUtc (SaveFilterRecipe uses UtcNow) so conflict resolution is clock-independent
            static void StampRecipeUpdatedUtc(string profileDir, DateTimeOffset ts)
            {
                string path = Path.Combine(profileDir, "wallpaper-config.json");
                var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                foreach (var item in root["FilterRecipes"]!.AsArray())
                    item!.AsObject()["UpdatedUtc"] = ts.ToString("O");
                File.WriteAllText(path, root.ToJsonString(ClassificationRules.JsonOptions));
            }
            StampRecipeUpdatedUtc(dirA, t1);
            StampRecipeUpdatedUtc(dirB, t2);

            using var vault = new PersonalDataVaultService(dirA, Path.Combine(tempDir.FullName, "auto"), () => t2.AddHours(1));
            string zipB = Path.Combine(tempDir.FullName, "pcb" + PersonalDataVaultService.BackupExtension);
            _ = vault.ExportBackupPackage(dirB, zipB, "PC-B");
            _ = vault.ImportBackupPackage(zipB, dirA, VaultImportMode.Merge);

            cfgA.ReloadFromDisk();
            var recipes = cfgA.ListFilterRecipes();
            var rA = recipes.FirstOrDefault(r => r.Id == "recipe-a");
            var rB = recipes.FirstOrDefault(r => r.Id == "recipe-b");
            var rShared = recipes.FirstOrDefault(r => r.Id == "recipe-shared");

            check(recipes.Count == 3
                && rA is { Brightness: 60, Name: "Cyber Neon" }
                && rB is { Brightness: 72, Name: "Ice Mist" }
                && rShared is { Brightness: 68, Contrast: 62 },
                $"M10 #6B: Vault Merge preserves and unions FilterRecipes with newer UpdatedUtc winning (count={recipes.Count})");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class TruncatedContent(byte[] actualBytes, long declaredLength) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(actualBytes, 0, actualBytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength;
            return true;
        }
    }
}
