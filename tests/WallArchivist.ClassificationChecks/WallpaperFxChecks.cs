using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WallpaperFxChecks
{
    public static void Run(Action<bool, string> check)
    {
        VerifyRealHlslShaderCompilationAndPipeline(check);
        VerifyProfileClampingAndPowerStates(check);
        VerifyAllSixBuiltInPresets(check);
        VerifyPowerGateAndOcclusionMath(check);
        VerifyStoreRoundTripRecoveryBatchAndRecipes(check);
        VerifyVaultBackupAndSmartMerge(check);
        VerifyCoordinatorLivePreviewAndMultiMonitorSync(check);
    }

    private static void VerifyRealHlslShaderCompilationAndPipeline(Action<bool, string> check)
    {
        bool compiled = DesktopFxRenderer.TryCompileShaders(out byte[] vsBytes, out byte[] psBytes, out string? error);
        check(compiled && string.IsNullOrEmpty(error),
            $"Real HLSL vertex & pixel shaders compile cleanly via d3dcompiler_47.dll (err={error ?? "none"})");

        check(vsBytes.Length > 100 && psBytes.Length > 200,
            $"Compiled HLSL bytecode blobs are non-trivial (VS={vsBytes.Length}B, PS={psBytes.Length}B)");

        // Both compiled DXBC blobs must start with ASCII "DXBC" magic bytes
        bool vsDxbc = vsBytes.Length >= 4 && Encoding.ASCII.GetString(vsBytes, 0, 4) == "DXBC";
        bool psDxbc = psBytes.Length >= 4 && Encoding.ASCII.GetString(psBytes, 0, 4) == "DXBC";
        check(vsDxbc && psDxbc, "Compiled VS and PS shader blobs carry valid DXBC container headers");

        // Exercise real D3D11 device + VS/PS/CB + DirectComposition device/visual lifecycle & deterministic release
        bool pipelineOk = DesktopFxRenderer.RunOffscreenPipelineSelfTest(out string? diag);
        check(pipelineOk, $"D3D11 + DirectComposition offscreen pipeline self-test succeeds ({diag ?? "ok"})");
    }

    private static void VerifyProfileClampingAndPowerStates(Action<bool, string> check)
    {
        var def = WallpaperFxProfile.CreateDefault();
        check(!def.Enabled && def.IsDefault && !def.IsActive && !def.HasAnimation,
            "Default WallpaperFxProfile is disabled, neutral, inactive, and non-animated");

        var enabledNeutral = WallpaperFxProfile.CreateDefault();
        enabledNeutral.Enabled = true;
        check(enabledNeutral.IsDefault && !enabledNeutral.IsActive && !enabledNeutral.HasAnimation,
            "Enabled profile with all neutral sliders stays IsActive=false (0% GPU)");

        // Extreme out-of-range + NaN + Infinity + invalid hex + invalid enum
        var dirty = new WallpaperFxProfile
        {
            Enabled = true,
            Temperature = 999,
            Tint = -999,
            BlackPoint = -200,
            NightDim = 150,
            VignetteStrength = 250,
            VignetteRadius = 5,
            GrainStrength = double.NaN,
            GrainScale = 999,
            GrainAnimated = false,
            ScanlineStrength = double.PositiveInfinity,
            ScanlineDensity = 12,
            StaticFogDensity = -50,
            StaticFogHeight = 2,
            StaticFogPlacement = (FogPlacement)99,
            StaticFogColorHex = "not-a-hex",
            DynamicFogDensity = 200,
            DynamicFogSpeed = 1,
            DynamicFogScale = 500,
            DynamicFogHeight = 5,
            DynamicFogAngleDeg = 999,
            DynamicFogColorHex = "#abc",
            DustDensity = 120,
            DustSpeed = 500,
            DustSize = 5,
            DustColorHex = "#123456"
        };

        var clean = dirty.CloneNormalized();
        check(clean.Temperature == 100
            && clean.Tint == -100
            && clean.BlackPoint == -50
            && clean.NightDim == 80
            && clean.VignetteStrength == 100
            && clean.VignetteRadius == 20
            && clean.GrainStrength == 0
            && clean.GrainScale == 250
            && clean.ScanlineStrength == 0
            && clean.ScanlineDensity == 4
            && clean.StaticFogDensity == 0
            && clean.StaticFogHeight == 15
            && clean.StaticFogPlacement == FogPlacement.Bottom
            && clean.StaticFogColorHex == WallpaperFxProfile.DefaultStaticFogColorHex
            && clean.DynamicFogDensity == 100
            && clean.DynamicFogSpeed == 10
            && clean.DynamicFogScale == 200
            && clean.DynamicFogHeight == 20
            && clean.DynamicFogAngleDeg == 180
            && clean.DynamicFogColorHex == "#AABBCC"
            && clean.DustDensity == 100
            && clean.DustSpeed == 200
            && clean.DustSize == 50
            && clean.DustColorHex == "#123456",
            "CloneNormalized strictly clamps all slider bounds, non-finite doubles, invalid enums, and hex strings");

        // Auto-enable helper
        var auto = new WallpaperFxProfile { Enabled = false, Temperature = 18 }.WithAutoEnabled();
        check(auto.Enabled && auto.IsActive && !auto.HasAnimation,
            "WithAutoEnabled turns Enabled=true when sliders move off neutral");

        // Static-only vs animated power-state gating
        var staticGrain = new WallpaperFxProfile
        {
            Enabled = true,
            Temperature = 12,
            VignetteStrength = 25,
            StaticFogDensity = 30,
            GrainStrength = 18,
            GrainAnimated = false
        };
        check(staticGrain.IsActive && !staticGrain.HasAnimation,
            "Static-only profile (incl. non-animated grain) reports IsActive=true and HasAnimation=false");

        var animatedGrain = staticGrain.CloneNormalized();
        animatedGrain.GrainAnimated = true;
        check(animatedGrain.IsActive && animatedGrain.HasAnimation,
            "Animated 24fps film grain sets HasAnimation=true");

        var disabledWithFog = new WallpaperFxProfile { Enabled = false, DynamicFogDensity = 60, DustDensity = 40 };
        check(!disabledWithFog.IsDefault && !disabledWithFog.IsActive && !disabledWithFog.HasAnimation,
            "Master toggle OFF preserves non-default sliders while reporting IsActive=false and HasAnimation=false");
    }

    private static void VerifyAllSixBuiltInPresets(Action<bool, string> check)
    {
        check(WallpaperFxPresets.All.Count == 6, "Exactly 6 curated built-in FX presets are registered");
        var ids = WallpaperFxPresets.All.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        check(ids.SetEquals(["film_35mm", "morning_mist", "rainy_night", "night_care", "retro_crt", "airy_pastel"]),
            "All 6 expected built-in preset IDs exist");

        foreach (var preset in WallpaperFxPresets.All)
        {
            var p = preset.CreateProfile();
            check(p.IsActive && !string.IsNullOrWhiteSpace(preset.GetDisplayName(false))
                && !string.IsNullOrWhiteSpace(preset.GetDisplayName(true)),
                $"Built-in preset '{preset.Id}' is active and has clean CN/EN display names");
        }

        // Verify exact spec tuning for each preset
        var film = WallpaperFxPresets.FindById("film_35mm")!.CreateProfile();
        check(film.Temperature == 14 && film.BlackPoint == 16 && film.GrainStrength == 22 && film.GrainAnimated && film.VignetteStrength == 32 && film.HasAnimation,
            "Preset film_35mm matches exact warm/matte/grain/vignette specification");

        var mist = WallpaperFxPresets.FindById("morning_mist")!.CreateProfile();
        check(mist.Temperature == 6 && mist.DynamicFogDensity == 38 && mist.DynamicFogSpeed == 45 && mist.DynamicFogHeight == 52 && mist.DustDensity == 26 && mist.HasAnimation,
            "Preset morning_mist matches exact dynamic fog & dust specification");

        var rainy = WallpaperFxPresets.FindById("rainy_night")!.CreateProfile();
        check(rainy.Temperature == -24 && rainy.Tint == -6 && rainy.StaticFogDensity == 28 && rainy.StaticFogPlacement == FogPlacement.Bottom && rainy.VignetteStrength == 38 && rainy.NightDim == 14 && !rainy.HasAnimation,
            "Preset rainy_night matches exact cool static mist & night dim specification (0% steady GPU)");

        var night = WallpaperFxPresets.FindById("night_care")!.CreateProfile();
        check(night.Temperature == 22 && night.NightDim == 30 && night.VignetteStrength == 24 && !night.HasAnimation,
            "Preset night_care matches exact warm eye-care specification (0% steady GPU)");

        var crt = WallpaperFxPresets.FindById("retro_crt")!.CreateProfile();
        check(crt.ScanlineStrength == 26 && crt.BlackPoint == 12 && crt.GrainStrength == 16 && crt.VignetteStrength == 36,
            "Preset retro_crt matches exact scanline/matte/grain/vignette specification");

        var pastel = WallpaperFxPresets.FindById("airy_pastel")!.CreateProfile();
        check(pastel.BlackPoint == 20 && pastel.StaticFogDensity == 22 && pastel.StaticFogPlacement == FogPlacement.Top && pastel.StaticFogHeight == 40 && pastel.Tint == 8 && !pastel.HasAnimation,
            "Preset airy_pastel matches exact matte/top-mist/tint specification (0% steady GPU)");

        // Immutability check
        film.Temperature = -99;
        check(WallpaperFxPresets.FindById("film_35mm")!.CreateProfile().Temperature == 14,
            "Mutating a preset clone does not mutate built-in preset template");
    }

    private static void VerifyPowerGateAndOcclusionMath(Action<bool, string> check)
    {
        var anim = WallpaperFxPresets.FindById("morning_mist")!.CreateProfile();
        var stat = WallpaperFxPresets.FindById("night_care")!.CreateProfile();
        var clearPower = new DesktopFxPowerSnapshot(false, false, false, false, false);

        check(DesktopFxPowerGate.EvaluateRunMode(anim, clearPower) == DesktopFxRunMode.Animated,
            "Active animated profile enters Animated mode when desktop is unpaused");
        check(DesktopFxPowerGate.EvaluateRunMode(stat, clearPower) == DesktopFxRunMode.StaticSingleFrame,
            "Active static profile enters StaticSingleFrame mode when desktop is unpaused");
        check(DesktopFxPowerGate.EvaluateRunMode(WallpaperFxProfile.CreateDefault(), clearPower) == DesktopFxRunMode.Idle,
            "Default inactive profile stays Idle");

        // Every single pause vector forces Idle (0.0% GPU)
        check(DesktopFxPowerGate.EvaluateRunMode(anim, clearPower with { IsLowMemory = true }) == DesktopFxRunMode.Idle
            && DesktopFxPowerGate.EvaluateRunMode(anim, clearPower with { IsWorkstationLocked = true }) == DesktopFxRunMode.Idle
            && DesktopFxPowerGate.EvaluateRunMode(anim, clearPower with { IsDisplayOff = true }) == DesktopFxRunMode.Idle
            && DesktopFxPowerGate.EvaluateRunMode(anim, clearPower with { IsUserBusyOrFullscreen = true }) == DesktopFxRunMode.Idle
            && DesktopFxPowerGate.EvaluateRunMode(anim, clearPower with { IsOccludedByForeground = true }) == DesktopFxRunMode.Idle,
            "LowMemory, Lock, DisplayOff, Fullscreen D3D, and Foreground Occlusion all immediately pause to Idle");

        // Fullscreen / monitor coverage math (including negative secondary monitor coordinates)
        var leftMonitor = new DesktopFxMonitorRect(1, -1920, 0, 1920, 1080, IsPrimary: false);
        check(DesktopFxPowerGate.IsRectCoveringMonitor(-1920, 0, 0, 1080, leftMonitor),
            "Fullscreen window on negative-coordinate secondary monitor triggers occlusion pause");
        check(!DesktopFxPowerGate.IsRectCoveringMonitor(-1600, 100, -200, 900, leftMonitor),
            "Normal partial desktop window does not falsely pause desktop FX");
        check(DesktopFxPowerGate.IsShellWindowClass("Progman")
            && DesktopFxPowerGate.IsShellWindowClass("WorkerW")
            && DesktopFxPowerGate.IsShellWindowClass("Shell_TrayWnd")
            && !DesktopFxPowerGate.IsShellWindowClass("UnrealWindow"),
            "Shell windows are excluded from foreground occlusion while games/apps are detected");
        check(DesktopFxPowerGate.IsNotificationStatePaused(3) // QUNS_RUNNING_D3D_FULL_SCREEN
            && DesktopFxPowerGate.IsNotificationStatePaused(2) // QUNS_BUSY
            && !DesktopFxPowerGate.IsNotificationStatePaused(5), // QUNS_ACCEPTS_NOTIFICATIONS
            "SHQueryUserNotificationState gaming/busy states map cleanly");
    }

    private static void VerifyStoreRoundTripRecoveryBatchAndRecipes(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-fx-store-");
        try
        {
            var store = new WallpaperFxStore(tempDir.FullName);
            string wpKeyA = @"D:\Steam\workshop\content\431960\1001\scene.pkg";
            string wpProjA = @"D:\Steam\workshop\content\431960\1001\project.json";
            string wpKeyB = @"D:\Steam\workshop\content\431960\1002\video.mp4";
            string wpKeyC = @"D:\Steam\workshop\content\431960\1003\scene.pkg";

            var rich = new WallpaperFxProfile
            {
                Enabled = true,
                Temperature = 17.5,
                Tint = -11.25,
                BlackPoint = 24,
                NightDim = 18,
                VignetteStrength = 33,
                VignetteRadius = 58,
                GrainStrength = 19,
                GrainScale = 125,
                GrainAnimated = false,
                ScanlineStrength = 14,
                ScanlineDensity = 3,
                StaticFogDensity = 28,
                StaticFogHeight = 42,
                StaticFogPlacement = FogPlacement.Edges,
                StaticFogColorHex = "#a1b2c3",
                DynamicFogDensity = 41,
                DynamicFogSpeed = 72,
                DynamicFogScale = 115,
                DynamicFogHeight = 64,
                DynamicFogAngleDeg = -35,
                DynamicFogColorHex = "#c4d5e6",
                DustDensity = 31,
                DustSpeed = 80,
                DustSize = 110,
                DustColorHex = "#ffe8b0"
            };

            store.SetProfile(wpKeyA, rich);
            var reloadedStore = new WallpaperFxStore(tempDir.FullName);
            var roundTripped = reloadedStore.GetProfile(wpKeyA);
            check(roundTripped.Equals(rich.CloneNormalized()),
                "WallpaperFxProfile round-trips through wallpaper-fx.json with exact field equality");

            // Sibling file resolution (saved as scene.pkg, queried via project.json)
            check(reloadedStore.TryGetProfile(wpProjA, out var viaProject) && viaProject.Equals(rich.CloneNormalized()),
                "WallpaperFxStore resolves sibling project.json / scene.pkg keys within the same wallpaper folder");

            // Batch apply across multiple keys (with duplicates and mixed slashes)
            var mist = WallpaperFxPresets.FindById("morning_mist")!.CreateProfile();
            int batchCount = reloadedStore.ApplyToKeys(
                [wpKeyB, wpKeyB.Replace('\\', '/'), wpKeyC],
                mist);
            check(batchCount == 2
                && reloadedStore.GetProfile(wpKeyB).Equals(mist)
                && reloadedStore.GetProfile(wpKeyC).Equals(mist),
                "ApplyToKeys deduplicates normalized keys and batch-applies atomically");

            // Custom FX Recipe CRUD (with optional WE native overrides)
            var savedRecipe = reloadedStore.SaveCustomRecipe(new CustomFxRecipe
            {
                Name = "Neon Rain Cinema",
                FxProfile = WallpaperFxPresets.FindById("rainy_night")!.CreateProfile(),
                WeProperties = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["wec_e"] = JsonValue.Create(true),
                    ["wec_con"] = JsonValue.Create(58),
                    ["wcc_v"] = JsonValue.Create("lutx32_bluenavy")
                }
            });

            var afterRecipeStore = new WallpaperFxStore(tempDir.FullName);
            var recipes = afterRecipeStore.ListCustomRecipes();
            check(recipes.Count == 1
                && recipes[0].Name == "Neon Rain Cinema"
                && recipes[0].FxProfile.Temperature == -24
                && recipes[0].WeProperties is { Count: 3 },
                "CustomFxRecipe persists both GPU FX profile and optional WE native overrides");

            // Corrupt primary file -> must recover cleanly from .previous backup
            string storeFile = Path.Combine(tempDir.FullName, WallpaperFxStore.FileName);
            check(File.Exists(storeFile + ".previous"), "Atomic save creates .previous rollback copy");
            File.WriteAllText(storeFile, "{corrupt json");
            var recoveredStore = new WallpaperFxStore(tempDir.FullName);
            check(recoveredStore.HasCustomProfile(wpKeyA) && recoveredStore.HasCustomProfile(wpKeyB),
                "Corrupt wallpaper-fx.json automatically recovers from .previous backup");

            // Delete custom recipe & clear profile back to default
            check(afterRecipeStore.DeleteCustomRecipe(savedRecipe.Id) && afterRecipeStore.ListCustomRecipes().Count == 0,
                "DeleteCustomRecipe removes user recipe by ID");
            afterRecipeStore.SetProfile(wpKeyA, WallpaperFxProfile.CreateDefault());
            check(!afterRecipeStore.HasCustomProfile(wpKeyA),
                "Saving a neutral default profile prunes the entry from wallpaper-fx.json");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void VerifyVaultBackupAndSmartMerge(Action<bool, string> check)
    {
        check(PersonalDataVaultService.IsCuratedPayloadFile(WallpaperFxStore.FileName),
            "wallpaper-fx.json is registered in PersonalDataVaultService curated allowlist");

        var dirA = Directory.CreateTempSubdirectory("wallarchivist-fx-vaultA-");
        var dirB = Directory.CreateTempSubdirectory("wallarchivist-fx-vaultB-");
        var zipDir = Directory.CreateTempSubdirectory("wallarchivist-fx-vaultZip-");
        try
        {
            var storeA = new WallpaperFxStore(dirA.FullName);
            storeA.SetProfile("D:/Wallpapers/100/scene.pkg", WallpaperFxPresets.FindById("film_35mm")!.CreateProfile());
            storeA.SaveCustomRecipe(new CustomFxRecipe
            {
                Name = "Shared Recipe",
                FxProfile = WallpaperFxPresets.FindById("night_care")!.CreateProfile(),
                UpdatedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            });

            var storeB = new WallpaperFxStore(dirB.FullName);
            storeB.SetProfile("D:/Wallpapers/200/scene.pkg", WallpaperFxPresets.FindById("airy_pastel")!.CreateProfile());
            storeB.SaveCustomRecipe(new CustomFxRecipe
            {
                Name = "Shared Recipe",
                FxProfile = WallpaperFxPresets.FindById("retro_crt")!.CreateProfile(),
                UpdatedUtc = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)
            });

            using var vault = new PersonalDataVaultService(dirA.FullName, Path.Combine(zipDir.FullName, "auto"));
            string zipPath = Path.Combine(zipDir.FullName, "pcB" + PersonalDataVaultService.BackupExtension);
            var manifest = vault.ExportBackupPackage(dirB.FullName, zipPath);
            check(manifest.Files.Any(f => f.RelativePath.Equals(WallpaperFxStore.FileName, StringComparison.OrdinalIgnoreCase))
                && manifest.Summary.PresetWallpaperCount >= 2,
                "PersonalDataVaultService exports wallpaper-fx.json and counts FX data as meaningful");

            _ = vault.ImportBackupPackage(zipPath, dirA.FullName, VaultImportMode.Merge);
            var mergedStore = new WallpaperFxStore(dirA.FullName);
            check(mergedStore.GetProfile("D:/Wallpapers/100/scene.pkg").Temperature == 14
                && mergedStore.GetProfile("D:/Wallpapers/200/scene.pkg").BlackPoint == 20
                && mergedStore.ListCustomRecipes().Single(r => r.Name == "Shared Recipe").FxProfile.ScanlineStrength == 26,
                "Vault smart merge preserves local FX profiles, imports missing profiles, and updates newer custom recipes");
        }
        finally
        {
            dirA.Delete(recursive: true);
            dirB.Delete(recursive: true);
            zipDir.Delete(recursive: true);
        }
    }

    private static void VerifyCoordinatorLivePreviewAndMultiMonitorSync(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-fx-coord-");
        try
        {
            var store = new WallpaperFxStore(tempDir.FullName);
            string wp0 = "D:/Workshop/100/scene.pkg";
            string wp1 = "D:/Workshop/200/video.mp4";
            var film = WallpaperFxPresets.FindById("film_35mm")!.CreateProfile();
            var mist = WallpaperFxPresets.FindById("morning_mist")!.CreateProfile();
            var night = WallpaperFxPresets.FindById("night_care")!.CreateProfile();

            store.SetProfile(wp0, film);

            IReadOnlyDictionary<int, WallpaperFxProfile>? lastPublished = null;
            int publishCount = 0;
            using var coord = new WallpaperFxCoordinator(store, wallpaperService: null, createNativeHost: false, testSink: map =>
            {
                lastPublished = new Dictionary<int, WallpaperFxProfile>(map);
                publishCount++;
            });

            // Multi-monitor config.json parsing
            string fakeConfig = Path.Combine(tempDir.FullName, "config.json");
            File.WriteAllText(fakeConfig, $$"""
            {
              "{{Environment.UserName}}": {
                "general": {
                  "wallpaperconfig": {
                    "selectedwallpapers": {
                      "Monitor0": { "file": "{{wp0}}" },
                      "Monitor1": { "file": "{{wp1}}" }
                    }
                  }
                }
              }
            }
            """);
            var parsedMonitors = WallpaperFxCoordinator.ReadSelectedWallpapersByMonitor(fakeConfig);
            check(parsedMonitors.Count == 2 && parsedMonitors[0] == wp0 && parsedMonitors[1] == wp1,
                "WallpaperFxCoordinator reads multi-monitor active wallpapers from WE config.json cleanly");

            coord.ApplyActiveMonitorWallpapers(parsedMonitors);
            check(lastPublished is not null && lastPublished.Count == 1 && lastPublished[0].Equals(film),
                "Active monitor with saved FX publishes its profile while default monitor stays omitted (0% GPU)");

            // Live preview overrides monitor 0 without modifying persisted store
            coord.SetLivePreview(0, mist);
            check(coord.GetEffectiveProfile(0).Equals(mist)
                && lastPublished![0].Equals(mist)
                && store.GetProfile(wp0).Equals(film),
                "SetLivePreview updates live desktop immediately without mutating saved store");

            // ClearLivePreview reverts back to saved profile
            coord.ClearLivePreview(0);
            check(coord.GetEffectiveProfile(0).Equals(film) && lastPublished![0].Equals(film),
                "ClearLivePreview cleanly reverts monitor to its saved profile");

            // SaveAndApply persists & clears preview on monitor 1
            coord.SetLivePreview(1, night);
            coord.SaveAndApply(wp1, 1, night);
            check(store.GetProfile(wp1).Equals(night)
                && lastPublished!.Count == 2
                && lastPublished[1].Equals(night),
                "SaveAndApply persists profile and publishes multi-monitor active map");

            // BatchApplyAndRefresh updates both active monitors immediately
            int updated = coord.BatchApplyAndRefresh([wp0, wp1], WallpaperFxPresets.FindById("airy_pastel")!.CreateProfile());
            check(updated == 2
                && lastPublished![0].BlackPoint == 20
                && lastPublished[1].BlackPoint == 20
                && publishCount >= 4,
                "BatchApplyAndRefresh atomically updates store and refreshes active desktop monitors");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
