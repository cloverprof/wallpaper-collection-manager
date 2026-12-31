using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class V14PerfRound3Checks
{
    public static void Run(Action<bool, string> check)
    {
        CheckMultiWindowGlassThrottlingAndLowLoadMode(check);
        CheckJsonSourceGeneratorMetadataAndWireParity(check);
        CheckJsonSourceGeneratorAllocationAndLatency(check);
        CheckRound3SourceGuards(check);
        Console.WriteLine("V14 perf round 3 checks passed.");
    }

    private static void CheckMultiWindowGlassThrottlingAndLowLoadMode(Action<bool, string> check)
    {
        // 1. DesktopGlassWatchPolicy.ShouldParkTimer covers active, unfocused, minimized, and occluded states.
        check(!DesktopGlassWatchPolicy.ShouldParkTimer(status: 0, isActive: true, isMinimizedOrHidden: false, isOccluded: false)
            && !DesktopGlassWatchPolicy.ShouldParkTimer(status: 1, isActive: true, isMinimizedOrHidden: false, isOccluded: false),
            "V14R3 GlassPolicy: Active foreground windows keep watch polling active");

        check(DesktopGlassWatchPolicy.ShouldParkTimer(status: 0, isActive: true, isMinimizedOrHidden: true, isOccluded: false)
            && DesktopGlassWatchPolicy.ShouldParkTimer(status: 1, isActive: true, isMinimizedOrHidden: true, isOccluded: false),
            "V14R3 GlassPolicy: Minimized or hidden windows always park polling");

        check(DesktopGlassWatchPolicy.ShouldParkTimer(status: 1, isActive: false, isMinimizedOrHidden: false, isOccluded: false)
            && DesktopGlassWatchPolicy.ShouldParkTimer(status: 2, isActive: false, isMinimizedOrHidden: false, isOccluded: false),
            "V14R3 GlassPolicy: Running unfocused windows park steady-state polling (0 background ticks)");

        check(!DesktopGlassWatchPolicy.ShouldParkTimer(status: 0, isActive: false, isMinimizedOrHidden: false, isOccluded: false)
            && DesktopGlassWatchPolicy.ShouldParkTimer(status: 0, isActive: false, isMinimizedOrHidden: false, isOccluded: true),
            "V14R3 GlassPolicy: Unfocused Starting window polls only when unoccluded and parks immediately when covered");

        // 1b. DesktopGlassWatchPolicy.ShouldApplySecondaryLookInSync prevents unfocused secondary Sync()
        //     from clobbering rf-glass process-global LookParams owned by foreground MainWindow.
        check(DesktopGlassWatchPolicy.ShouldApplySecondaryLookInSync(isActive: true, alreadyAttached: true)
            && DesktopGlassWatchPolicy.ShouldApplySecondaryLookInSync(isActive: true, alreadyAttached: false)
            && DesktopGlassWatchPolicy.ShouldApplySecondaryLookInSync(isActive: false, alreadyAttached: false)
            && !DesktopGlassWatchPolicy.ShouldApplySecondaryLookInSync(isActive: false, alreadyAttached: true),
            "V14R3 GlassPolicy: Already-attached unfocused secondary skips wa_glass_apply during Sync() to protect MainWindow LookParams");

        // 1c. WindowMaterialSignature invalidates when toggling MainWindowOnlyLiveGlass / RealtimeGlass
        //     even while LiveGlassAttached is still true on already-open secondary windows.
        var sigLiveOn = new WindowMaterialSignature(
            IsLight: false, Finish: WindowFinish.Glass, Translucent: true,
            CanvasColor: new ArgbColor(255, 7, 29, 41), Surface: 38, Frost: 31, Tint: 45,
            LiveGlassAttached: true, LiveGlassRequested: true);
        var sigMainOnlyToggled = sigLiveOn with { LiveGlassRequested = false };
        check(sigLiveOn != sigMainOnlyToggled,
            "V14R3 GlassSig: Toggling MainWindowOnlyLiveGlass/RealtimeGlass invalidates WindowMaterialSignature on already-open secondary windows");

        // 2. DesktopGlassOcclusionMath pure geometry checks.
        var target = new WindowBoundsRect(100, 100, 1100, 800);
        var coveringFg = new WindowBoundsRect(0, 0, 1920, 1080);
        var exactFg = new WindowBoundsRect(100, 100, 1100, 800);
        var partialFg = new WindowBoundsRect(500, 100, 1920, 1080);
        var secondMonitorFg = new WindowBoundsRect(1920, 0, 3840, 1080);
        var emptyRect = new WindowBoundsRect(100, 100, 100, 100);
        check(DesktopGlassOcclusionMath.IsFullyOccluded(target, coveringFg)
            && DesktopGlassOcclusionMath.IsFullyOccluded(target, exactFg)
            && !DesktopGlassOcclusionMath.IsFullyOccluded(target, partialFg)
            && !DesktopGlassOcclusionMath.IsFullyOccluded(target, secondMonitorFg)
            && !DesktopGlassOcclusionMath.IsFullyOccluded(emptyRect, coveringFg)
            && !DesktopGlassOcclusionMath.IsFullyOccluded(target, emptyRect),
            "V14R3 GlassOcclusion: Pure rect containment accurately detects full occlusion without false positives");

        // 3. DesktopGlassSessionState ParkWatch / ResumeWatch / InvalidateAppliedCache lifecycle.
        var session = new DesktopGlassSessionState();
        nint hwnd = 0x3003;
        var key = DesktopGlassApplyKey.Create(
            hwnd, day: false, frost: 31, tint: 0, bend: 69, saturation: 68,
            freezeBehind: true, currentStatus: 1, preserveProcessFreeze: true);
        session.RecordApplySuccess(key, out _);
        session.RecordCheck(1, isForeground: true, out _, out _, out _);

        check(session.ParkWatch() && session.WatchParked && session.Attached && !session.Suspended && session.ShouldSkipApply(key),
            "V14R3 GlassState: ParkWatch stops timer while preserving Attached=true and LastApplied dedup key (0 GPU re-blur on external return)");

        bool sameResume = session.ResumeWatch(1, out bool sameChanged, out bool sameFailed, out nint sameDetached);
        check(!sameResume && !sameChanged && !sameFailed && sameDetached == 0 && !session.WatchParked && session.Attached,
            "V14R3 GlassState: ResumeWatch(1) wakes cleanly with zero status churn");

        session.ParkWatch();
        bool modeResume = session.ResumeWatch(2, out bool modeChanged, out bool modeFailed, out nint modeDetached);
        check(modeResume && modeChanged && !modeFailed && modeDetached == 0 && session.Status == 2 && !session.WatchParked,
            "V14R3 GlassState: ResumeWatch(2) propagates capture mode change immediately");

        session.InvalidateAppliedCache();
        check(!session.ShouldSkipApply(key) && session.Attached && session.Status == 2 && !session.Suspended,
            "V14R3 GlassState: InvalidateAppliedCache forces LookParams resync without detaching native glass");

        session.ParkWatch();
        bool failResume = session.ResumeWatch(-1, out _, out bool resumeFailed, out nint resumeDetached);
        check(failResume && resumeFailed && resumeDetached == hwnd && session.Failed && session.Window == 0 && !session.WatchParked,
            "V14R3 GlassState: ResumeWatch(-1) latches Failed and returns hwnd for cleanup");

        // 4. SecondaryLiveGlassCoordinator multi-window focus/visibility yield arbitration.
        var coord = new SecondaryLiveGlassCoordinator();
        nint secA = 0xA001;
        nint secB = 0xB002;
        coord.RegisterVisible(secA, isFocused: true);
        check(coord.HasVisibleSecondary && coord.ShouldYieldMainWindow && coord.FocusedSecondary == secA && coord.Contains(secA),
            "V14R3 Coordinator: Focused secondary window yields MainWindow");

        // User clicks MainWindow while secA stays visible side-by-side.
        coord.SetFocus(secA, isFocused: false);
        check(coord.HasVisibleSecondary && !coord.ShouldYieldMainWindow && coord.FocusedSecondary == 0,
            "V14R3 Coordinator: Unfocusing secondary releases MainWindow yield while keeping HasVisibleSecondary=true for FreezeBehind");

        // Second secondary window opens focused.
        coord.RegisterVisible(secB, isFocused: true);
        check(coord.VisibleCount == 2 && coord.ShouldYieldMainWindow && coord.FocusedSecondary == secB,
            "V14R3 Coordinator: Focusing second secondary window yields MainWindow to secB");

        // Minimize/hide secB while secA stays visible unfocused -> MainWindow un-yields cleanly.
        coord.Unregister(secB);
        check(coord.VisibleCount == 1 && coord.HasVisibleSecondary && !coord.ShouldYieldMainWindow,
            "V14R3 Coordinator: Hiding focused secondary immediately releases yield");

        // Prune dead HWND cleans up stale entries.
        coord.Prune(_ => false);
        check(!coord.HasVisibleSecondary && !coord.ShouldYieldMainWindow && coord.VisibleCount == 0,
            "V14R3 Coordinator: Prune removes destroyed HWNDs cleanly");

        // 5. MainWindowOnlyLiveGlass default, persistence round-trip, and ThemePreset isolation.
        string tempDir = Path.Combine(Path.GetTempPath(), $"wa_v14r3_glass_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fresh = AppearanceSettings.CreateFreshInstallDefault(glassModuleAvailable: true);
            check(!fresh.MainWindowOnlyLiveGlass,
                "V14R3 LowLoadGlass: MainWindowOnlyLiveGlass defaults to false for backward compatibility");

            var enabled = fresh with { RealtimeGlass = true, MainWindowOnlyLiveGlass = true };
            enabled.Save(tempDir);
            var reloaded = AppearanceSettings.Read(tempDir);
            check(reloaded.MainWindowOnlyLiveGlass && reloaded.RealtimeGlass,
                "V14R3 LowLoadGlass: MainWindowOnlyLiveGlass=true persists cleanly through appearance.json");

            // Visual theme preset application must preserve hardware low-load preference.
            var preset = ThemePresetSettings.FromAppearance(fresh with { Scene = "prism" });
            var applied = preset.ApplyTo(reloaded);
            check(applied.Scene == "prism" && applied.MainWindowOnlyLiveGlass,
                "V14R3 LowLoadGlass: Applying a visual ThemePreset preserves user's MainWindowOnlyLiveGlass setting");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckJsonSourceGeneratorMetadataAndWireParity(Action<bool, string> check)
    {
        // 1. Verify reflection-free source-generated metadata AND zero synthetic init-only args[] boxing on hot DTOs.
        JsonTypeInfo[] hotTypeInfos =
        [
            AppStoresJsonContext.WebIndented.AppearanceSettings,
            AppStoresJsonContext.WebIndented.ThemeCacheIndex,
            AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride,
            AppStoresJsonContext.WebIndented.PersistedUsageState,
            AppStoresJsonContext.WebIndented.ThemePresetDocument,
            AppStoresJsonContext.WebIndented.SessionState,
            AppStoresJsonContext.WebIndented.FollowedWallpaperSnapshot,
            AppStoresJsonContext.WebIndented.LibraryBackup,
            AppStoresJsonContext.Vault.VaultManifest,
            AppStoresJsonContext.Vault.RandomDeckHistoryPayload,
            AppStoresJsonContext.FxStore.PersistedFxDocument,
            ClassificationJsonContext.WebIndented.ClassificationRules,
            ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides,
            ClassificationJsonContext.WebIndented.Document,
            ClassificationJsonContext.WebIndented.ClassificationDirectorySettings,
            ClassificationJsonContext.WebIndented.WorkshopCache,
            VisualStyleJsonContext.Default.VisualStyleIndexDocument,
            VisualStyleJsonContext.Default.VisualStyleEntry,
            DefaultCompactJsonContext.Default.DictionaryStringWallpaperMetadata,
            DefaultCompactJsonContext.Default.DictionaryStringRow,
            DefaultCompactJsonContext.Default.ListString
        ];

        bool allSourceGen = hotTypeInfos.All(ti =>
            ti.Options.TypeInfoResolver is JsonSerializerContext
            && ti.Options.TypeInfoResolverChain.Count == 1
            && ti.Options.TypeInfoResolverChain[0] is JsonSerializerContext);
        check(allSourceGen,
            $"V14R3 JsonSourceGen: All {hotTypeInfos.Length} hot-path JsonTypeInfo instances originate strictly from compile-time SourceGen");

        JsonTypeInfo[] zeroBoxObjectInfos =
        [
            AppStoresJsonContext.WebIndented.AppearanceSettings,
            AppStoresJsonContext.WebIndented.ThemeCacheIndex,
            AppStoresJsonContext.WebIndented.PersistedUsageState,
            AppStoresJsonContext.WebIndented.SessionState,
            AppStoresJsonContext.WebIndented.FollowedWallpaperSnapshot,
            VisualStyleJsonContext.Default.VisualStyleIndexDocument,
            VisualStyleJsonContext.Default.VisualStyleEntry,
            ClassificationJsonContext.WebIndented.WorkshopCache,
            ClassificationJsonContext.WebIndented.CommunityLocalState
        ];
        bool allHaveDirectCreator = zeroBoxObjectInfos.All(ti => ti.CreateObject is not null);
        check(allHaveDirectCreator,
            "V14R3 JsonSourceGen: Mutable-setter DTO records expose direct ObjectCreator (preserving property initializers & avoiding args[] boxing)");

        // 2. Wire-format byte-for-byte parity against reflection JsonSerializerOptions on all major DTOs.
        var reflectionWebIndented = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var reflectionCompactCamel = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };
        var reflectionVault = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var reflectionDefault = new JsonSerializerOptions();

        // 2a. AppearanceSettings (including CJK strings, string enums, nulls, and sparse legacy omission)
        var appearance = new AppearanceSettings
        {
            Scene = "gilt",
            Mode = ThemePreference.Dark,
            Finish = WindowFinish.Glass,
            RealtimeGlass = true,
            MainWindowOnlyLiveGlass = true,
            CloseBehavior = CloseBehavior.MinimizeToTray,
            CoverRotationPattern = CoverRotationPattern.DiagonalWave,
            CardAspectRatio = CardAspectRatio.FourThree,
            CardInfoLayout = CardInfoLayout.CleanOverlay,
            CardDensity = CardDensity.Compact,
            ExtraBackupFolder = @"D:\备份\壁纸库"
        };
        string appSg = JsonSerializer.Serialize(appearance, AppStoresJsonContext.WebIndented.AppearanceSettings);
        string appRef = JsonSerializer.Serialize(appearance, reflectionWebIndented);
        var sparseAppearance = JsonSerializer.Deserialize("""{"scene":"camp"}""", AppStoresJsonContext.WebIndented.AppearanceSettings);
        check(string.Equals(appSg, appRef, StringComparison.Ordinal)
            && appSg.Contains("壁纸库", StringComparison.Ordinal)
            && appSg.Contains("\"MinimizeToTray\"", StringComparison.Ordinal)
            && sparseAppearance is { Scene: "camp", FollowWallpaper: true, Surface: 38, FreezeBehind: true, MainWindowOnlyLiveGlass: false },
            "V14R3 JsonParity: AppearanceSettings matches reflection byte-for-byte (CJK unescaped, enums as strings, sparse defaults preserved)");

        // 2b. VisualStyleIndexDocument (fast-path compact camelCase)
        var visualDoc = BuildSampleVisualStyleDoc(20);
        byte[] visSg = JsonSerializer.SerializeToUtf8Bytes(visualDoc, VisualStyleJsonContext.Default.VisualStyleIndexDocument);
        byte[] visRef = JsonSerializer.SerializeToUtf8Bytes(visualDoc, reflectionCompactCamel);
        var sparseVisual = JsonSerializer.Deserialize("""{"entries":{"workshop:1":{"previewLength":42}}}""", VisualStyleJsonContext.Default.VisualStyleIndexDocument);
        check(visSg.AsSpan().SequenceEqual(visRef)
            && sparseVisual is { Version: VisualStyleIndex.CurrentVersion }
            && sparseVisual.Entries["workshop:1"] is { Brightness: "balanced", Complexity: "moderate", AnalyzerVersion: VisualStyleIndex.CurrentAnalyzerVersion, PreviewLength: 42 },
            "V14R3 JsonParity: VisualStyleIndexDocument matches reflection UTF-8 byte-for-byte and preserves sparse defaults");

        // 2c. ThemeCacheIndex
        var cacheIndex = BuildSampleThemeCacheIndex(10);
        string cacheSg = JsonSerializer.Serialize(cacheIndex, AppStoresJsonContext.WebIndented.ThemeCacheIndex);
        string cacheRef = JsonSerializer.Serialize(cacheIndex, reflectionWebIndented);
        check(string.Equals(cacheSg, cacheRef, StringComparison.Ordinal),
            "V14R3 JsonParity: ThemeCacheIndex matches reflection byte-for-byte");

        // 2d. WallpaperThemeOverride map
        var overrides = new Dictionary<string, WallpaperThemeOverride>(StringComparer.OrdinalIgnoreCase)
        {
            ["workshop:1001"] = new() { Mode = ThemePreference.Dark, Accent = "56DEDB", FocusX = 35, UpdatedUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero) }
        };
        string ovrSg = JsonSerializer.Serialize(overrides, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride);
        string ovrRef = JsonSerializer.Serialize(overrides, reflectionWebIndented);
        check(string.Equals(ovrSg, ovrRef, StringComparison.Ordinal),
            "V14R3 JsonParity: WallpaperThemeOverride dictionary matches reflection byte-for-byte");

        // 2e. PersistedUsageState (including UsageSwitchSource string enum)
        var usageState = BuildSampleUsageState(15);
        string usageSg = JsonSerializer.Serialize(usageState, AppStoresJsonContext.WebIndented.PersistedUsageState);
        string usageRef = JsonSerializer.Serialize(usageState, reflectionWebIndented);
        check(string.Equals(usageSg, usageRef, StringComparison.Ordinal)
            && usageSg.Contains("\"App\"", StringComparison.Ordinal),
            "V14R3 JsonParity: PersistedUsageState matches reflection byte-for-byte with string enums");

        // 2f. ClassificationRules & WallpaperSetStore.Document
        var rules = BuildSampleRules(20);
        string rulesSg = JsonSerializer.Serialize(rules, ClassificationJsonContext.WebIndented.ClassificationRules);
        string rulesRef = JsonSerializer.Serialize(rules, reflectionWebIndented);
        check(string.Equals(rulesSg, rulesRef, StringComparison.Ordinal),
            "V14R3 JsonParity: ClassificationRules matches reflection byte-for-byte");

        var setDoc = new WallpaperSetStore.Document(
            WallpaperSetStore.CurrentVersion,
            [new WallpaperSetFolder(Guid.Parse("11111111-2222-3333-4444-555555555555"), null, "收藏集", [new WallpaperSetItem("workshop:100", "壁纸A")], WallpaperSetKind.Manual, Pinned: true)],
            SavedViewsMigrated: true);
        string setSg = JsonSerializer.Serialize(setDoc, ClassificationJsonContext.WebIndented.Document);
        string setRef = JsonSerializer.Serialize(setDoc, reflectionWebIndented);
        check(string.Equals(setSg, setRef, StringComparison.Ordinal),
            "V14R3 JsonParity: WallpaperSetStore.Document matches reflection byte-for-byte");

        // 2g. VaultManifest (nulls explicitly preserved by VaultJsonOptions)
        var manifest = new VaultManifest(
            SchemaVersion: 1,
            AppVersion: "1.3.0",
            CreatedUtc: new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero),
            MachineTag: "TEST-PC",
            ProfileTag: null,
            Files: [new VaultFileEntry("appearance.json", "payload/appearance.json", 512, "ABCD")],
            Summary: new VaultItemCounts(1, 512, 10, 20, 3600, 5, 2, 1, 1, 0, 3, 2, 0, 1));
        byte[] manSg = JsonSerializer.SerializeToUtf8Bytes(manifest, AppStoresJsonContext.Vault.VaultManifest);
        byte[] manRef = JsonSerializer.SerializeToUtf8Bytes(manifest, reflectionVault);
        check(manSg.AsSpan().SequenceEqual(manRef)
            && Encoding.UTF8.GetString(manSg).Contains("\"profileTag\": null", StringComparison.Ordinal),
            "V14R3 JsonParity: VaultManifest matches reflection VaultJsonOptions byte-for-byte including null preservation");

        // 2h. FavoritesService WallpaperMetadata (default PascalCase compact + generic enum converters)
        var metaMap = new Dictionary<string, WallpaperMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["workshop:555"] = new WallpaperMetadata("别称", false, ["精选"])
            {
                DisplayNameOverride = "展示名",
                RefinedRating = ArchiveRating.Mild,
                RatingSource = RatingSource.Manual
            }
        };
        string metaSg = JsonSerializer.Serialize(metaMap, DefaultCompactJsonContext.Default.DictionaryStringWallpaperMetadata);
        string metaRef = JsonSerializer.Serialize(metaMap, reflectionDefault);
        check(string.Equals(metaSg, metaRef, StringComparison.Ordinal),
            "V14R3 JsonParity: FavoritesService WallpaperMetadata matches reflection default options byte-for-byte");

        // 2i. PlaybackSettings default PascalCase compact
        var playback = new LibraryBackupStore.PlaybackSettings("MyList", 600, "Random", false);
        string pbSg = JsonSerializer.Serialize(playback, AppStoresDefaultJsonContext.Default.PlaybackSettings);
        string pbRef = JsonSerializer.Serialize(playback, reflectionDefault);
        check(string.Equals(pbSg, pbRef, StringComparison.Ordinal),
            "V14R3 JsonParity: LibraryBackupStore.PlaybackSettings preserves default PascalCase wire format");

        // 2j. HdExport, NamingPresets (typed generic enum converters, zero reflection JsonStringEnumConverter),
        //     PinnedItemsPayload, and WallpaperFxStore.PersistedFxDocument byte-for-byte parity.
        bool noNonGenericEnumConv = AppStoresJsonContext.HdExport.Options.Converters.All(c => c.GetType() != typeof(JsonStringEnumConverter))
            && AppStoresJsonContext.NamingPresets.Options.Converters.All(c => c.GetType() != typeof(JsonStringEnumConverter));
        check(noNonGenericEnumConv,
            "V14R3 JsonSourceGen: HdExport and NamingPresets use typed JsonStringEnumConverter<TEnum> with zero non-generic reflection converter");

        var reflectionWebStringEnums = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() },
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        var hdPrefs = new WallpaperHdExportPreferences
        {
            Version = 1,
            LastExportDirectory = @"D:\导出\壁纸",
            ImageFormat = ExportImageFormat.Webp,
            ResolutionPreset = ExportResolutionPreset.Qhd1440p,
            CustomWidth = 2560,
            CustomHeight = 1440,
            ConvertTexToPng = false,
            UnpackFilter = "Visual"
        };
        string hdSg = JsonSerializer.Serialize(hdPrefs, AppStoresJsonContext.HdExport.WallpaperHdExportPreferences);
        string hdRef = JsonSerializer.Serialize(hdPrefs, reflectionWebStringEnums);
        var hdBack = JsonSerializer.Deserialize(hdSg, AppStoresJsonContext.HdExport.WallpaperHdExportPreferences);
        check(string.Equals(hdSg, hdRef, StringComparison.Ordinal) && hdBack == hdPrefs,
            "V14R3 JsonParity: WallpaperHdExportPreferences matches reflection byte-for-byte with typed enum converters");

        var namingDoc = new WallpaperNamingPresetsDocument
        {
            SchemaVersion = 1,
            ActivePresetId = "p1",
            LastRule = new WallpaperNamingPersistedRule(WallpaperNamingMode.Replace, [FacetKind.Work, FacetKind.Character], " · ", true, false, true, false),
            Presets = [new WallpaperNamingPreset("p1", "角色替换", new WallpaperNamingPersistedRule(WallpaperNamingMode.Prefix, [FacetKind.Scenery]), new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero))]
        };
        string namingSg = JsonSerializer.Serialize(namingDoc, AppStoresJsonContext.NamingPresets.WallpaperNamingPresetsDocument);
        string namingRef = JsonSerializer.Serialize(namingDoc, reflectionWebStringEnums);
        var namingBack = JsonSerializer.Deserialize(namingSg, AppStoresJsonContext.NamingPresets.WallpaperNamingPresetsDocument);
        check(string.Equals(namingSg, namingRef, StringComparison.Ordinal) && namingBack?.Presets.Length == 1 && namingBack.LastRule?.Mode == WallpaperNamingMode.Replace,
            "V14R3 JsonParity: WallpaperNamingPresetsDocument matches reflection byte-for-byte with typed enum converters");

        var pinnedPayload = new PinnedItemsPayload(1, new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["all"] = ["folder:Work:waves", "workshop:1001"]
        });
        var reflectionPinnedWrite = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string pinSg = JsonSerializer.Serialize(pinnedPayload, ClassificationJsonContext.PinnedWrite.PinnedItemsPayload);
        string pinRef = JsonSerializer.Serialize(pinnedPayload, reflectionPinnedWrite);
        var pinBack = JsonSerializer.Deserialize(Encoding.UTF8.GetBytes(pinSg), ClassificationJsonContext.PinnedRead.PinnedItemsPayload);
        check(string.Equals(pinSg, pinRef, StringComparison.Ordinal) && pinBack?.Scopes["all"].Count == 2,
            "V14R3 JsonParity: PinnedItemsPayload matches reflection byte-for-byte on write & case-insensitive read");

        var fxDoc = new WallpaperFxStore.PersistedFxDocument
        {
            Version = 1,
            ProfilesByWallpaper = new Dictionary<string, WallpaperFxProfile>(StringComparer.OrdinalIgnoreCase)
            {
                ["workshop:777"] = new WallpaperFxProfile { Enabled = true, Temperature = 12.5, VignetteStrength = 25.0 }
            },
            CustomFxRecipes = [new CustomFxRecipe { Id = "r1", Name = "夜景微调", FxProfile = new WallpaperFxProfile { Enabled = true, NightDim = 18.0 }, CreatedUtc = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), UpdatedUtc = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero) }]
        };
        string fxSg = JsonSerializer.Serialize(fxDoc, AppStoresJsonContext.FxStore.PersistedFxDocument);
        string fxRef = JsonSerializer.Serialize(fxDoc, reflectionVault);
        var fxBack = JsonSerializer.Deserialize(fxSg, AppStoresJsonContext.FxStore.PersistedFxDocument);
        check(string.Equals(fxSg, fxRef, StringComparison.Ordinal) && fxBack?.ProfilesByWallpaper.ContainsKey("workshop:777") == true && fxBack.CustomFxRecipes.Count == 1,
            "V14R3 JsonParity: WallpaperFxStore.PersistedFxDocument matches reflection byte-for-byte");
    }

    private static void CheckJsonSourceGeneratorAllocationAndLatency(Action<bool, string> check)
    {
        // Realistic library-scale payloads: 1,500 visual style entries, 300 theme cache entries, 500 usage records.
        var visualDoc = BuildSampleVisualStyleDoc(1500);
        var cacheIndex = BuildSampleThemeCacheIndex(300);
        var usageState = BuildSampleUsageState(500);

        var reflectionCompact = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };
        var reflectionWeb = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        byte[] visualBytes = JsonSerializer.SerializeToUtf8Bytes(visualDoc, VisualStyleJsonContext.Default.VisualStyleIndexDocument);
        byte[] cacheBytes = JsonSerializer.SerializeToUtf8Bytes(cacheIndex, AppStoresJsonContext.WebIndented.ThemeCacheIndex);
        byte[] usageBytes = JsonSerializer.SerializeToUtf8Bytes(usageState, AppStoresJsonContext.WebIndented.PersistedUsageState);

        // Warm up JIT (Tier-1 PGO) & internal buffer pools on both paths before measuring.
        for (int i = 0; i < 6; i++)
        {
            _ = JsonSerializer.SerializeToUtf8Bytes(visualDoc, reflectionCompact);
            _ = JsonSerializer.SerializeToUtf8Bytes(visualDoc, VisualStyleJsonContext.Default.VisualStyleIndexDocument);
            _ = JsonSerializer.Deserialize<VisualStyleIndexDocument>(visualBytes, reflectionCompact);
            _ = JsonSerializer.Deserialize(visualBytes, VisualStyleJsonContext.Default.VisualStyleIndexDocument);
            _ = JsonSerializer.SerializeToUtf8Bytes(cacheIndex, reflectionWeb);
            _ = JsonSerializer.SerializeToUtf8Bytes(cacheIndex, AppStoresJsonContext.WebIndented.ThemeCacheIndex);
            _ = JsonSerializer.Deserialize<ThemeCacheIndex>(cacheBytes, reflectionWeb);
            _ = JsonSerializer.Deserialize(cacheBytes, AppStoresJsonContext.WebIndented.ThemeCacheIndex);
            _ = JsonSerializer.SerializeToUtf8Bytes(usageState, reflectionWeb);
            _ = JsonSerializer.SerializeToUtf8Bytes(usageState, AppStoresJsonContext.WebIndented.PersistedUsageState);
            _ = JsonSerializer.Deserialize<PersistedUsageState>(usageBytes, reflectionWeb);
            _ = JsonSerializer.Deserialize(usageBytes, AppStoresJsonContext.WebIndented.PersistedUsageState);
        }

        static (double Ms, long AllocBytes) Measure(int iterations, Action action)
        {
            if (iterations <= 1)
            {
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                action();
                sw.Stop();
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();
                return (sw.Elapsed.TotalMilliseconds, allocAfter - allocBefore);
            }

            // Sample per-iteration allocations and take the median so a single Gen2 ArrayPool trim
            // or Tier-1 JIT promotion spike does not flake steady-state allocation assertions.
            long[] allocSamples = new long[iterations];
            var swAll = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                action();
                allocSamples[i] = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            swAll.Stop();
            Array.Sort(allocSamples);
            return (swAll.Elapsed.TotalMilliseconds / iterations, allocSamples[iterations / 2]);
        }

        const int iters = 12;
        var visSerRef = Measure(iters, () => _ = JsonSerializer.SerializeToUtf8Bytes(visualDoc, reflectionCompact));
        var visSerSg = Measure(iters, () => _ = JsonSerializer.SerializeToUtf8Bytes(visualDoc, VisualStyleJsonContext.Default.VisualStyleIndexDocument));
        var visDesRef = Measure(iters, () => _ = JsonSerializer.Deserialize<VisualStyleIndexDocument>(visualBytes, reflectionCompact));
        var visDesSg = Measure(iters, () => _ = JsonSerializer.Deserialize(visualBytes, VisualStyleJsonContext.Default.VisualStyleIndexDocument));

        var cacheSerRef = Measure(iters, () => _ = JsonSerializer.SerializeToUtf8Bytes(cacheIndex, reflectionWeb));
        var cacheSerSg = Measure(iters, () => _ = JsonSerializer.SerializeToUtf8Bytes(cacheIndex, AppStoresJsonContext.WebIndented.ThemeCacheIndex));
        var cacheDesRef = Measure(iters, () => _ = JsonSerializer.Deserialize<ThemeCacheIndex>(cacheBytes, reflectionWeb));
        var cacheDesSg = Measure(iters, () => _ = JsonSerializer.Deserialize(cacheBytes, AppStoresJsonContext.WebIndented.ThemeCacheIndex));

        var usageSerRef = Measure(iters, () => _ = JsonSerializer.SerializeToUtf8Bytes(usageState, reflectionWeb));
        var usageSerSg = Measure(iters, () => _ = JsonSerializer.SerializeToUtf8Bytes(usageState, AppStoresJsonContext.WebIndented.PersistedUsageState));
        var usageDesRef = Measure(iters, () => _ = JsonSerializer.Deserialize<PersistedUsageState>(usageBytes, reflectionWeb));
        var usageDesSg = Measure(iters, () => _ = JsonSerializer.Deserialize(usageBytes, AppStoresJsonContext.WebIndented.PersistedUsageState));

        // Cold first-type-resolution allocation comparison (fresh reflection JsonSerializerOptions vs pre-generated JsonTypeInfo).
        var coldRef = Measure(1, () =>
        {
            var freshOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };
            _ = JsonSerializer.Deserialize<AppearanceSettings>("""{"scene":"city","surface":38}""", freshOpts);
        });
        var coldSg = Measure(1, () =>
        {
            _ = JsonSerializer.Deserialize("""{"scene":"city","surface":38}""", AppStoresJsonContext.WebIndented.AppearanceSettings);
        });

        Console.WriteLine($"  [JSON Perf] VisualStyle(1500) Ser: ref={visSerRef.Ms:F2}ms/{visSerRef.AllocBytes:N0}B -> sg={visSerSg.Ms:F2}ms/{visSerSg.AllocBytes:N0}B | Des: ref={visDesRef.Ms:F2}ms/{visDesRef.AllocBytes:N0}B -> sg={visDesSg.Ms:F2}ms/{visDesSg.AllocBytes:N0}B");
        Console.WriteLine($"  [JSON Perf] ThemeCache(300)   Ser: ref={cacheSerRef.Ms:F2}ms/{cacheSerRef.AllocBytes:N0}B -> sg={cacheSerSg.Ms:F2}ms/{cacheSerSg.AllocBytes:N0}B | Des: ref={cacheDesRef.Ms:F2}ms/{cacheDesRef.AllocBytes:N0}B -> sg={cacheDesSg.Ms:F2}ms/{cacheDesSg.AllocBytes:N0}B");
        Console.WriteLine($"  [JSON Perf] UsageStats(500)   Ser: ref={usageSerRef.Ms:F2}ms/{usageSerRef.AllocBytes:N0}B -> sg={usageSerSg.Ms:F2}ms/{usageSerSg.AllocBytes:N0}B | Des: ref={usageDesRef.Ms:F2}ms/{usageDesRef.AllocBytes:N0}B -> sg={usageDesSg.Ms:F2}ms/{usageDesSg.AllocBytes:N0}B");
        Console.WriteLine($"  [JSON Perf] Cold Appearance   Des: ref={coldRef.Ms:F2}ms/{coldRef.AllocBytes:N0}B -> sg={coldSg.Ms:F2}ms/{coldSg.AllocBytes:N0}B");

        check(coldSg.AllocBytes < coldRef.AllocBytes / 2,
            $"V14R3 JsonAlloc: Cold AppearanceSettings deserialization cuts allocations >50% ({coldRef.AllocBytes:N0}B -> {coldSg.AllocBytes:N0}B)");
        check(visSerSg.AllocBytes <= visSerRef.AllocBytes + 1024 && visDesSg.AllocBytes <= visDesRef.AllocBytes + 4096,
            $"V14R3 JsonAlloc: VisualStyleIndex source-gen serialize & deserialize maintain lower/bounded GC allocations (ser={visSerSg.AllocBytes:N0}B vs {visSerRef.AllocBytes:N0}B)");
    }

    private static void CheckRound3SourceGuards(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string desktopGlassCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "DesktopGlass.cs"));
        string materialHelperCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WindowMaterialHelper.cs"));
        string themeServiceCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "ThemeService.cs"));
        string appCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "App.xaml.cs"));
        string materialsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Materials.cs"));

        check(desktopGlassCs.Contains("DesktopGlassWatchPolicy.ShouldParkTimer(", StringComparison.Ordinal)
            && desktopGlassCs.Contains("DesktopGlassOcclusionMath.IsFullyOccluded(", StringComparison.Ordinal)
            && desktopGlassCs.Contains("_state.ParkWatch();", StringComparison.Ordinal)
            && desktopGlassCs.Contains("_state.ResumeWatch(", StringComparison.Ordinal),
            "V14R3 Guard: DesktopGlass integrates occlusion detection and focus-parked polling");

        int swapIdx = materialHelperCs.IndexOf("window.SystemBackdrop = next;", StringComparison.Ordinal);
        int deferredStopIdx = materialHelperCs.IndexOf("glassToStopAfterBackdropSwap?.Stop();", StringComparison.Ordinal);
        check(materialHelperCs.Contains("!theme.Current.MainWindowOnlyLiveGlass", StringComparison.Ordinal)
            && materialHelperCs.Contains("LiveGlassRequested: theme.Current.RealtimeGlass && !theme.Current.MainWindowOnlyLiveGlass", StringComparison.Ordinal)
            && materialHelperCs.Contains("DesktopGlassWatchPolicy.ShouldApplySecondaryLookInSync(", StringComparison.Ordinal)
            && materialHelperCs.Contains("theme.NotifySecondaryGlassLookApplied();", StringComparison.Ordinal)
            && materialHelperCs.Contains("EnsureLifecycleHooks(", StringComparison.Ordinal)
            && materialHelperCs.Contains("window.Activated -= actHandler;", StringComparison.Ordinal)
            && materialHelperCs.Contains("appWindow.Changed -= changedHandler;", StringComparison.Ordinal)
            && materialHelperCs.Contains("MainGlassLookApplied -= mainLookHandler;", StringComparison.Ordinal)
            && swapIdx > 0 && deferredStopIdx > swapIdx,
            "V14R3 Guard: WindowMaterialHelper tracks LiveGlassRequested, protects MainWindow LookParams during unfocused Sync, swaps backdrop before Stop(), and unsubscribes all lifecycle hooks on Detach()");

        check(themeServiceCs.Contains("internal void SetMainWindowActive(bool active)", StringComparison.Ordinal)
            && themeServiceCs.Contains("internal void NotifySecondaryGlassLookApplied()", StringComparison.Ordinal)
            && themeServiceCs.Contains("MainGlassLookApplied?.Invoke();", StringComparison.Ordinal)
            && appCs.Contains("window.Activated += MainWindow_Activated;", StringComparison.Ordinal)
            && materialsCs.Contains("MainWindowOnlyLiveGlass", StringComparison.Ordinal),
            "V14R3 Guard: MainWindow Activated focus throttling, secondary look dirty tracking, and MainWindowOnlyLiveGlass UI toggle are wired end-to-end");
    }

    private static VisualStyleIndexDocument BuildSampleVisualStyleDoc(int count)
    {
        var entries = new Dictionary<string, VisualStyleEntry>(count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            entries[$"workshop:{100000 + i}"] = new VisualStyleEntry
            {
                ColorTones = i % 2 == 0 ? ["blue", "cyan"] : ["red", "gold"],
                Brightness = i % 3 == 0 ? "dark" : "balanced",
                Complexity = i % 2 == 0 ? "clean" : "detailed",
                StyleScales = ["anime"],
                PreviewWriteTicks = 639000000000000000L + i,
                PreviewLength = 120_000 + i * 17,
                AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion,
                HasSemantic = true
            };
        }
        return new VisualStyleIndexDocument { Version = VisualStyleIndex.CurrentVersion, Entries = entries };
    }

    private static ThemeCacheIndex BuildSampleThemeCacheIndex(int count)
    {
        var entries = new Dictionary<string, ThemeCacheEntry>(count, StringComparer.OrdinalIgnoreCase);
        var ts = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < count; i++)
        {
            string key = $"workshop:{200000 + i}";
            entries[key] = new ThemeCacheEntry
            {
                Key = key,
                WallpaperType = i % 2 == 0 ? "video" : "scene",
                ImageFileName = $"{i:x32}.jpg",
                ImageBytes = 250_000 + i * 31,
                Width = 2560,
                Height = 1440,
                Aspect = 16d / 9,
                Palette = new ThemePalette("102030", "56DEDB", IsNeutral: false),
                Framing = ThemeFraming.Default,
                SourceWriteTicks = 639000000000000000L + i,
                SourceLength = 800_000 + i,
                DisplayTitle = $"测试壁纸 {i}",
                CreatedUtc = ts,
                LastAccessedUtc = ts
            };
        }
        return new ThemeCacheIndex { Version = 1, Entries = entries };
    }

    private static PersistedUsageState BuildSampleUsageState(int count)
    {
        var ts = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var records = new Dictionary<string, WallpaperUsageRecord>(count, StringComparer.OrdinalIgnoreCase);
        var sessions = new List<WallpaperUsageSession>(Math.Min(count, 100));
        for (int i = 0; i < count; i++)
        {
            string key = $"workshop:{300000 + i}";
            records[key] = new WallpaperUsageRecord
            {
                WallpaperKey = key,
                TitleSnapshot = $"精选动态壁纸 {i}",
                SwitchCount = i % 15 + 1,
                ActiveScreenSeconds = 1800L * (i % 10 + 1),
                CalendarSpanSeconds = 3600L * (i % 10 + 1),
                LongestStreakSeconds = 1200L,
                FirstUsedUtc = ts,
                LastUsedUtc = ts.AddHours(i % 24),
                LastSource = UsageSwitchSource.App
            };
            if (i < 100)
            {
                sessions.Add(new WallpaperUsageSession
                {
                    WallpaperKey = key,
                    TitleSnapshot = $"精选动态壁纸 {i}",
                    Monitor = "Monitor0",
                    StartUtc = ts,
                    EndUtc = ts.AddMinutes(30),
                    CalendarSpanSeconds = 1800,
                    ActiveScreenSeconds = 1500,
                    Source = UsageSwitchSource.App
                });
            }
        }
        return new PersistedUsageState
        {
            Version = 1,
            Records = records,
            RecentSessions = sessions,
            UpdatedUtc = ts
        };
    }

    private static ClassificationRules BuildSampleRules(int workCount)
    {
        var works = new WorkRule[workCount];
        var items = new Dictionary<string, ItemLabels>(workCount);
        for (int i = 0; i < workCount; i++)
        {
            string wid = $"work-{i}";
            works[i] = new WorkRule(wid, $"作品{i}", [$"Work {i}"], [new CharacterRule($"char-{i}", $"角色{i}", [$"Char {i}"])]);
            items[$"{500000 + i}"] = new ItemLabels([wid], [new CharacterReference(wid, $"char-{i}", "工坊标题")], ["night"], ["4K"]);
        }
        return new ClassificationRules(1, works, [new NameRule("night", "夜景", ["Night"])], items);
    }
}
