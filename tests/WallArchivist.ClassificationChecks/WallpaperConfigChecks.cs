using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WallpaperConfigChecks
{
    public static void Run(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "WallArchivist-WpConfigCheck-" + Guid.NewGuid().ToString("N")[..8]));
        try
        {
            CheckColorMath(check);
            CheckConditionEvaluator(check);
            CheckShareSerialization(check);
            CheckSchemaParsingAndLocalization(tempRoot, check);
            CheckStorePresetsAndEngineSync(tempRoot, check);
            CheckSchemaNonFiniteAndStoreRegressions(tempRoot, check);
            CheckStudioV2AndSecondaryWindowRegressions(check);
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckColorMath(Action<bool, string> check)
    {
        var (r, g, b) = WallpaperColorMath.ParseRgbString("0.40784 0.54510 0.74902");
        check(r == 104 && g == 139 && b == 191, "WallpaperColorMath parses WE normalized RGB strings accurately");
        check(WallpaperColorMath.ToHex(r, g, b) == "#688BBF", "WallpaperColorMath formats uppercase #RRGGBB hex");
        check(WallpaperColorMath.TryParseHex("#F0A", out var shortHex) && shortHex == (255, 0, 170),
            "WallpaperColorMath parses 3-char hex strings");
        string encoded = WallpaperColorMath.ToRgbString(255, 0, 128);
        var roundTrip = WallpaperColorMath.ParseRgbString(encoded);
        check(roundTrip == (255, 0, 128), "WallpaperColorMath round-trips byte RGB through WE unit format");
    }

    private static void CheckConditionEvaluator(Action<bool, string> check)
    {
        var vals = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase)
        {
            ["alignment"] = JsonValue.Create(4),
            ["wec_e"] = JsonValue.Create(true),
            ["wcc_v"] = JsonValue.Create("lutx32_adventure"),
            ["app"] = JsonValue.Create(true),
            ["newproperty19"] = JsonValue.Create(7),
            ["desktopmode"] = JsonValue.Create("workbench"),
            ["audioreactive"] = JsonValue.Create(false),
            ["dibu"] = JsonValue.Create(1)
        };

        check(WallpaperConditionEvaluator.Evaluate("alignment.value == 4", vals), "Condition evaluates equality");
        check(!WallpaperConditionEvaluator.Evaluate("alignment.value < 2", vals), "Condition evaluates less-than");
        check(WallpaperConditionEvaluator.Evaluate("alignment.value == 3 || alignment.value == 4", vals), "Condition evaluates OR");
        check(WallpaperConditionEvaluator.Evaluate("wec_e.value", vals), "Condition evaluates bare boolean truthiness");
        check(WallpaperConditionEvaluator.Evaluate("wcc_v.value", vals), "Condition evaluates non-empty string truthiness");
        check(WallpaperConditionEvaluator.Evaluate("app.value == true && [1, 5, 7, 10].includes(newproperty19.value)", vals),
            "Condition evaluates JS array.includes() membership");
        check(!WallpaperConditionEvaluator.Evaluate("app.value == true && [1, 2, 3].includes(newproperty19.value)", vals),
            "Condition rejects non-member in array.includes()");
        check(WallpaperConditionEvaluator.Evaluate("(desktopmode.value == 'workbench' || audioreactive.value == true) && !audioreactive.value", vals),
            "Condition evaluates parenthesized logical and unary NOT expressions");
        check(WallpaperConditionEvaluator.Evaluate("!dibu.value == 0", vals), "Condition evaluates !prop.value == 0");

        vals["wcc_v"] = JsonValue.Create("");
        check(!WallpaperConditionEvaluator.Evaluate("wcc_v.value", vals), "Empty string evaluates falsy for LUT filter strength");
    }

    private static void CheckShareSerialization(Action<bool, string> check)
    {
        var props = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase)
        {
            ["alignment"] = JsonValue.Create(4),
            ["alignmentz"] = JsonValue.Create(92.5),
            ["schemecolor"] = JsonValue.Create("0.2 0.4 0.6"),
            ["wec_e"] = JsonValue.Create(true),
            ["wcc_v"] = JsonValue.Create("lutx32_bluenavy")
        };

        string cli = WallpaperPropertySerializer.BuildCliPropertiesJson(props);
        string wrapped = WallpaperPropertySerializer.WrapRawCliPayload(cli);
        check(wrapped.StartsWith("RAW~({", StringComparison.Ordinal) && wrapped.EndsWith("})~END", StringComparison.Ordinal),
            "CLI payload uses WE RAW~(...)~END delimiters");

        string json = WallpaperPropertySerializer.ExportShareJson(props);
        var fromJson = WallpaperPropertySerializer.ParseSharePayload(json);
        check(fromJson.Count == 5 && fromJson["wcc_v"]?.GetValue<string>() == "lutx32_bluenavy",
            "Share JSON export and parse round-trip preserves all keys");

        string b64 = WallpaperPropertySerializer.ExportShareBase64(props);
        var fromB64 = WallpaperPropertySerializer.ParseSharePayload(b64);
        check(fromB64.Count == 5 && Math.Abs((fromB64["alignmentz"]?.GetValue<double>() ?? 0) - 92.5) < 1e-6,
            "Share Base64 export and parse round-trip preserves numeric precision");

        var fromWrapped = WallpaperPropertySerializer.ParseSharePayload(wrapped);
        check(fromWrapped.Count == 5, "ParseSharePayload also accepts RAW~(...)~END payloads");

        bool threw = false;
        try { WallpaperPropertySerializer.ParseSharePayload("not-valid-base64-or-json!!!"); }
        catch (FormatException) { threw = true; }
        check(threw, "Invalid share payload throws FormatException");
    }

    private static void CheckSchemaParsingAndLocalization(DirectoryInfo tempRoot, Action<bool, string> check)
    {
        var wpDir = tempRoot.CreateSubdirectory("3000001");
        File.WriteAllText(Path.Combine(wpDir.FullName, "scene.pkg"), "pkg");
        string projectJson = """
        {
          "title": "Test Scene Wallpaper",
          "type": "scene",
          "file": "scene.json",
          "general": {
            "supportsaudioprocessing": true,
            "localization": {
              "zh-chs": { "my_speed": "粒子速度" },
              "en-us": { "my_speed": "Particle Speed" }
            },
            "properties": {
              "schemecolor": { "order": 0, "type": "color", "value": "0.1 0.2 0.3", "text": "ui_browse_properties_scheme_color" },
              "grp1": { "order": 100, "type": "group", "text": "特效组" },
              "speed": { "order": 101, "type": "slider", "min": 0, "max": 2, "step": 0.1, "fraction": true, "precision": 2, "value": 1.2, "text": "my_speed" },
              "mode": { "order": 102, "type": "combo", "value": "b", "text": "模式", "options": [{"label": "甲", "value": "a"}, {"label": "乙", "value": "b"}] },
              "note": { "order": 103, "type": "text", "alerttype": "info", "text": "<center>欢迎关注 <a href=\"https://example.com/demo\">作者主页</a></center>" },
              "bgtex": { "order": 104, "type": "scenetexture", "value": "", "condition": "mode.value == 'b'", "text": "自定义贴图" }
            }
          }
        }
        """;
        string projectPath = Path.Combine(wpDir.FullName, "project.json");
        File.WriteAllText(projectPath, projectJson);

        var zhDoc = WallpaperConfigSchema.Load(projectPath, engineDirectory: null, englishOverride: false);
        check(zhDoc.WallpaperFileKey.EndsWith("/3000001/scene.pkg", StringComparison.OrdinalIgnoreCase),
            "Scene wallpaper resolves scene.pkg as WE file key");
        check(zhDoc.Properties.Any(p => p.Key == "volume")
            && zhDoc.Properties.Any(p => p.Key == "alignment")
            && zhDoc.Properties.Any(p => p.Key == "wec_sa")
            && zhDoc.Properties.Any(p => p.Key == "wcc_v" && p.Options.Count == 26)
            && zhDoc.Properties.Any(p => p.Key == "audiorecording")
            && zhDoc.Properties.Any(p => p.Key == "cameraparallax"),
            "Scene wallpaper includes all built-in WE properties and 26 LUT options");
        check(zhDoc.Properties.Count(p => string.Equals(p.Key, "schemecolor", StringComparison.OrdinalIgnoreCase)) == 1,
            "schemecolor is deduplicated while preserving project default");

        var speedZh = zhDoc.Properties.Single(p => p.Key == "speed");
        check(speedZh.Label == "粒子速度", "Project localization resolves zh-chs labels");

        var note = zhDoc.Properties.Single(p => p.Key == "note");
        check(note.Label.Contains("欢迎关注") && note.Links.Count == 1 && note.Links[0].Url == "https://example.com/demo",
            "HTML author notes strip tags and preserve clickable links");

        var enDoc = WallpaperConfigSchema.Load(projectPath, engineDirectory: null, englishOverride: true);
        check(enDoc.Properties.Single(p => p.Key == "speed").Label == "Particle Speed",
            "Project localization resolves en-us labels");
    }

    private static void CheckStorePresetsAndEngineSync(DirectoryInfo tempRoot, Action<bool, string> check)
    {
        var profileDir = tempRoot.CreateSubdirectory("profile");
        var engineDir = tempRoot.CreateSubdirectory("we");
        var wpDir = tempRoot.CreateSubdirectory("3000002");
        File.WriteAllText(Path.Combine(wpDir.FullName, "demo.mp4"), "mp4");
        string projectPath = Path.Combine(wpDir.FullName, "project.json");
        File.WriteAllText(projectPath, """{"title":"Video WP","type":"video","file":"demo.mp4"}""");

        var doc = WallpaperConfigSchema.Load(projectPath, englishOverride: false);
        string user = Environment.UserName;
        string cfgPath = Path.Combine(engineDir.FullName, "config.json");
        var engineCfg = new JsonObject
        {
            [user] = new JsonObject
            {
                ["general"] = new JsonObject
                {
                    ["wallpaperconfig"] = new JsonObject
                    {
                        ["selectedwallpapers"] = new JsonObject
                        {
                            ["Monitor0"] = new JsonObject { ["file"] = doc.WallpaperFileKey }
                        }
                    },
                    ["wpresets"] = new JsonObject
                    {
                        [doc.WallpaperFileKey] = new JsonObject
                        {
                            ["presets"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["name"] = "WE静音",
                                    ["properties"] = new JsonObject { ["volume"] = 0, ["rate"] = 80 }
                                }
                            }
                        }
                    }
                },
                ["wproperties"] = new JsonObject
                {
                    [doc.WallpaperFileKey] = new JsonObject
                    {
                        ["Monitor0"] = new JsonObject { ["volume"] = 35, ["alignment"] = 4, ["alignmentz"] = 115 }
                    }
                }
            }
        };
        File.WriteAllText(cfgPath, engineCfg.ToJsonString());

        var store = new WallpaperConfigStore(profileDir.FullName);
        var prefs = store.GetPreferences();
        check(Math.Abs(prefs.Opacity - 0.78) < 1e-6 && !prefs.AutoCollapse,
            "WallpaperConfigWindowPreferences defaults to Opacity=0.78 and AutoCollapse=false");
        prefs.Opacity = .40;
        store.SavePreferences(prefs);
        var legacy = new WallpaperConfigStore(profileDir.FullName).GetPreferences();
        check(legacy.SurfaceOpacity == .78 && legacy.AlwaysOnTop == prefs.AlwaysOnTop,
            "Studio legacy window alpha (<55%) migrates to a readable glass surface without changing pin state");
        foreach (double value in new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -1, 5 })
        {
            prefs.Opacity = value;
            store.SavePreferences(prefs);
            check(store.GetPreferences().SurfaceOpacity is >= .55 and <= 1,
                "Studio never forwards non-finite or unsafe surface alpha");
        }
        prefs.Opacity = .72;
        store.SavePreferences(prefs);
        check(new WallpaperConfigStore(profileDir.FullName).GetPreferences().SurfaceOpacity == .72,
            "Studio retains explicitly selected 55%-100% glass surface tint");
        prefs.Opacity = 0.1; // Should clamp to 0.25
        prefs.DisplayMode = WallpaperConfigDisplayMode.Sidebar;
        store.SavePreferences(prefs);
        var reloadedPrefs = new WallpaperConfigStore(profileDir.FullName).GetPreferences();
        check(Math.Abs(reloadedPrefs.Opacity - 0.25) < 1e-6 && reloadedPrefs.DisplayMode == WallpaperConfigDisplayMode.Sidebar,
            "WallpaperConfigStore clamps opacity and persists window preferences");

        string? active = WallpaperConfigStore.ReadActiveWallpaperFile(cfgPath, 0);
        check(string.Equals(active, doc.WallpaperFileKey, StringComparison.OrdinalIgnoreCase),
            "ReadActiveWallpaperFile detects currently active wallpaper on Monitor0");

        var effective = store.LoadEffectiveValues(doc, 0, cfgPath);
        check(effective["volume"]?.GetValue<int>() == 35 && effective["alignmentz"]?.GetValue<int>() == 115,
            "Effective values layer WE config.json wproperties over project defaults");

        effective["volume"] = JsonValue.Create(15);
        store.RememberValues(doc.WallpaperFileKey, 0, effective);
        var overlaid = store.LoadEffectiveValues(doc, 0, cfgPath);
        check(overlaid["volume"]?.GetValue<int>() == 15,
            "Remembered WallArchivist values overlay WE config.json until reset");

        store.SaveLocalPreset(doc.WallpaperFileKey, "夜景低音", effective);
        var presets = store.ListPresets(doc.WallpaperFileKey, cfgPath);
        check(presets.Count == 2 && presets.Any(p => p.Name == "夜景低音" && !p.IsFromEngine)
            && presets.Any(p => p.Name == "WE静音" && p.IsFromEngine),
            "ListPresets merges WallArchivist local presets with WE native wpresets");

        // Verify engine JSON merge helpers without touching real WE process
        var wprops = (JsonObject)engineCfg[user]!["wproperties"]!;
        WallpaperConfigStore.WriteMonitorProperties(wprops, doc.WallpaperFileKey, "Monitor0", effective);
        check(wprops[doc.WallpaperFileKey]!["Monitor0"]!["volume"]!.GetValue<int>() == 15,
            "WriteMonitorProperties updates target monitor entry cleanly");

        var wpresets = (JsonObject)engineCfg[user]!["general"]!["wpresets"]!;
        WallpaperConfigStore.MergePresetsIntoEngine(wpresets, doc.WallpaperFileKey, presets);
        var mergedArr = (JsonArray)wpresets[doc.WallpaperFileKey]!["presets"]!;
        check(mergedArr.Count == 2, "MergePresetsIntoEngine appends new local presets while keeping WE presets");

        check(store.DeleteLocalPreset(doc.WallpaperFileKey, "夜景低音"), "DeleteLocalPreset removes saved local preset");
    }

    private static void CheckSchemaNonFiniteAndStoreRegressions(DirectoryInfo tempRoot, Action<bool, string> check)
    {
        // P0-10: Non-finite string bounds in project.json must never leak NaN/Infinity into schema
        var nanDir = tempRoot.CreateSubdirectory("3000099");
        string nanProj = Path.Combine(nanDir.FullName, "project.json");
        File.WriteAllText(nanProj, """
        {
          "title": "Non-Finite Test",
          "type": "scene",
          "general": {
            "properties": {
              "weird": { "type": "slider", "min": "NaN", "max": "Infinity", "step": "-Infinity", "value": 50, "text": "Weird" }
            }
          }
        }
        """);
        var nanDoc = WallpaperConfigSchema.Load(nanProj, englishOverride: false);
        var weirdProp = nanDoc.Properties.Single(p => p.Key == "weird");
        check(double.IsFinite(weirdProp.Min) && double.IsFinite(weirdProp.Max) && double.IsFinite(weirdProp.Step) && weirdProp.Step > 0,
            "WallpaperConfigSchema rejects NaN/Infinity slider bounds cleanly");

        // P1-20: Deserialized WallpaperConfigStore dictionaries stay case-insensitive across restarts
        var regProfile = tempRoot.CreateSubdirectory("reg-profile");
        var regWe = tempRoot.CreateSubdirectory("reg-we");
        var wpDir = tempRoot.CreateSubdirectory("3000100");
        string projPath = Path.Combine(wpDir.FullName, "project.json");
        File.WriteAllText(projPath, """{"title":"Case Test","type":"scene"}""");
        var doc = WallpaperConfigSchema.Load(projPath, englishOverride: false);
        var defs = doc.CreateDefaultValues();

        string upperKey = doc.WallpaperFileKey.ToUpperInvariant();
        string lowerKey = doc.WallpaperFileKey.ToLowerInvariant();

        var store1 = new WallpaperConfigStore(regProfile.FullName);
        var customVals = doc.CreateDefaultValues();
        customVals["volume"] = JsonValue.Create(22);
        store1.SaveLocalPreset(upperKey, "MyPreset", customVals);
        store1.RememberValues(upperKey, 0, customVals, defs);

        var store2 = new WallpaperConfigStore(regProfile.FullName);
        var reloadedPresets = store2.ListPresets(lowerKey, null);
        check(reloadedPresets.Any(p => p.Name == "MyPreset"),
            "Deserialized WallpaperConfigStore PresetsByWallpaper lookup is case-insensitive");
        var reloadedEff = store2.LoadEffectiveValues(doc, 0, null);
        check(reloadedEff["volume"]?.GetValue<int>() == 22,
            "Deserialized WallpaperConfigStore CachedValues lookup is case-insensitive");

        // P1-21: Resetting a property back to default overrides non-default WE config.json value on next load
        string cfgPath = Path.Combine(regWe.FullName, "config.json");
        var engineCfg = new JsonObject
        {
            [Environment.UserName] = new JsonObject
            {
                ["wproperties"] = new JsonObject
                {
                    [doc.WallpaperFileKey] = new JsonObject
                    {
                        ["Monitor0"] = new JsonObject { ["volume"] = 85 }
                    }
                }
            }
        };
        File.WriteAllText(cfgPath, engineCfg.ToJsonString());

        var store3 = new WallpaperConfigStore(regProfile.FullName);
        var resetDefaults = doc.CreateDefaultValues(); // volume = 50
        store3.RememberValues(doc.WallpaperFileKey, 0, resetDefaults, resetDefaults, cfgPath);
        var store4 = new WallpaperConfigStore(regProfile.FullName);
        var afterReset = store4.LoadEffectiveValues(doc, 0, cfgPath);
        check(afterReset["volume"]?.GetValue<int>() == 50,
            "Resetting property back to default persists override over non-default WE config.json value");
    }

    public static void RunBenchmark(string workshopDir, string engineDir)
    {
        var projects = Directory.GetFiles(workshopDir, "project.json", SearchOption.AllDirectories);
        string cfgPath = Path.Combine(engineDir, "config.json");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memBefore = GC.GetTotalMemory(true);
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        int loaded = 0;
        var allConds = new List<(string Cond, Dictionary<string, JsonNode?> Vals)>();
        WallpaperConfigDocument? sampleDoc = null;
        foreach (string p in projects)
        {
            try
            {
                var doc = WallpaperConfigSchema.Load(p, engineDir, englishOverride: false);
                loaded++;
                sampleDoc ??= doc;
                var vals = doc.CreateDefaultValues();
                foreach (var prop in doc.Properties)
                {
                    if (!string.IsNullOrWhiteSpace(prop.Condition))
                        allConds.Add((prop.Condition, vals));
                }
            }
            catch { }
        }
        sw.Stop();
        long allocSchema = GC.GetTotalAllocatedBytes(true) - allocBefore;
        long memAfterSchema = GC.GetTotalMemory(true) - memBefore;

        long condAllocBefore = GC.GetTotalAllocatedBytes(true);
        var swCond = System.Diagnostics.Stopwatch.StartNew();
        int truthy = 0;
        for (int iter = 0; iter < 20; iter++)
        {
            foreach (var (cond, vals) in allConds)
            {
                if (WallpaperConditionEvaluator.Evaluate(cond, vals)) truthy++;
            }
        }
        swCond.Stop();
        long condAlloc = GC.GetTotalAllocatedBytes(true) - condAllocBefore;

        var tempProfile = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "WA-Bench-" + Guid.NewGuid().ToString("N")[..6]));
        try
        {
            var store = new WallpaperConfigStore(tempProfile.FullName);
            long storeAllocBefore = GC.GetTotalAllocatedBytes(true);
            var swStore = System.Diagnostics.Stopwatch.StartNew();
            if (sampleDoc is not null)
            {
                var sampleDefs = sampleDoc.CreateDefaultValues();
                for (int i = 0; i < 60; i++)
                {
                    var eff = store.LoadEffectiveValues(sampleDoc, 0, cfgPath);
                    eff["rate"] = JsonValue.Create(100 + i);
                    store.RememberValues(sampleDoc.WallpaperFileKey, 0, eff, sampleDefs);
                }
            }
            swStore.Stop();
            long storeAlloc = GC.GetTotalAllocatedBytes(true) - storeAllocBefore;
            long storeFileBytes = File.Exists(Path.Combine(tempProfile.FullName, "wallpaper-config.json"))
                ? new FileInfo(Path.Combine(tempProfile.FullName, "wallpaper-config.json")).Length : 0;

            Console.WriteLine($"BENCH_SCHEMA: loaded={loaded}/{projects.Length} time={sw.ElapsedMilliseconds}ms alloc={allocSchema / 1024.0:F1}KB retained={memAfterSchema / 1024.0:F1}KB");
            Console.WriteLine($"BENCH_CONDS: evals={allConds.Count * 20} truthy={truthy} time={swCond.ElapsedMilliseconds}ms alloc={condAlloc / 1024.0:F1}KB");
            Console.WriteLine($"BENCH_STORE: ops=60 time={swStore.ElapsedMilliseconds}ms alloc={storeAlloc / 1024.0:F1}KB file={storeFileBytes}B");
        }
        finally
        {
            try { tempProfile.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckStudioV2AndSecondaryWindowRegressions(Action<bool, string> check)
    {
        // 1. Default preferences avoid double-attenuated window alpha and surprise mouse-leave auto-collapse
        var defaultPrefs = new WallpaperConfigWindowPreferences();
        check(Math.Abs(defaultPrefs.Opacity - 0.78) < 1e-6 && !defaultPrefs.AutoCollapse,
            "Astra P0-4/P1: Studio V2 defaults to Opacity=0.78 and AutoCollapse=false");

        // 2. Random Pick Deck NaN frame height predicate math regression (P0-2)
        static bool NeedsAspectFrameHeightUpdate(double currentHeight, double targetHeight) =>
            !double.IsFinite(currentHeight) || Math.Abs(currentHeight - targetHeight) > 0.5;

        check(NeedsAspectFrameHeightUpdate(double.NaN, 218.0),
            "Astra P0-2: Uninitialized double.NaN frame height triggers initial 16:9 height assignment");
        check(NeedsAspectFrameHeightUpdate(double.PositiveInfinity, 218.0),
            "Astra P0-2: Non-finite frame height triggers assignment");
        check(!NeedsAspectFrameHeightUpdate(218.0, 218.2),
            "Astra P0-2: Matching finite frame height within 0.5 DIP skips redundant layout churn");
        check(NeedsAspectFrameHeightUpdate(218.0, 240.0),
            "Astra P0-2: Resized finite frame height updates cleanly");

        // Locate repository root for source-contract regression checks
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Views", "MonitorFramingCanvas.cs")))
            dir = dir.Parent;
        check(dir is not null, "Locate repository root for Studio V2 & secondary window regression checks");
        if (dir is null) return;

        string viewsDir = Path.Combine(dir.FullName, "WallArchivist", "Views");

        // 3. Astra P0-1: MonitorFramingCanvas requires Ctrl for wheel zoom and updates tooltip
        string framingSrc = File.ReadAllText(Path.Combine(viewsDir, "MonitorFramingCanvas.cs"));
        check(framingSrc.Contains("bool ctrl = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);", StringComparison.Ordinal)
            && framingSrc.Contains("if (!ctrl) return;", StringComparison.Ordinal)
            && framingSrc.Contains("Ctrl + 滚轮缩放", StringComparison.Ordinal),
            "Astra P0-1: MonitorFramingCanvas requires Ctrl+Wheel for zoom so plain wheel scrolls ScrollViewer");

        // 4. Astra P0-2: RandomPickDeckWindow guards double.NaN in UpdateAspectFrames
        string deckSrc = File.ReadAllText(Path.Combine(viewsDir, "RandomPickDeckWindow.xaml.cs"));
        check(deckSrc.Contains("!double.IsFinite(frame.Height) || Math.Abs(frame.Height - height) > 0.5", StringComparison.Ordinal),
            "Astra P0-2: RandomPickDeckWindow.UpdateAspectFrames handles initial double.NaN Height");

        // 5. Astra P0-1/P0-3: Studio V2 uses compact tour dot, >=120 DIP title column, and non-active draft safety
        string panelSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.cs"));
        check(panelSrc.Contains("compact: true", StringComparison.Ordinal)
            && !panelSrc.Contains("ActualWidth < 340", StringComparison.Ordinal)
            && panelSrc.Contains("MinWidth = 120", StringComparison.Ordinal)
            && panelSrc.Contains(" · 当前桌面", StringComparison.Ordinal)
            && panelSrc.Contains(" · 草稿", StringComparison.Ordinal)
            && !panelSrc.Contains("_liveBadge", StringComparison.Ordinal)
            && !panelSrc.Contains("实时生效", StringComparison.Ordinal)
            && !panelSrc.Contains("实时应用", StringComparison.Ordinal),
            "Astra P0-1/P0-3: Studio V2 keeps compact tour dot, >=120 DIP title width, plain inline status, and non-active draft safety");

        // 6. Astra P0-4/P1: Studio V2 removes directional copy bug, double-alpha helper text, and labels preview dimensions
        string window = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigWindow.cs"));
        string workspaces = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.Workspaces.cs"));
        string controls = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.Controls.cs"));
        string strip = File.ReadAllText(Path.Combine(viewsDir, "StudioScrubberBar.cs"));
        string studioV2Src = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.StudioV2.cs"));
        check(!window.Contains("SetLayeredWindowAttributes") && window.Contains("SetWindowRgn(_hwnd, 0, true)")
            && window.Contains("_attachedPanel.EndPeek()") && panelSrc.Contains("_framingCanvas?.ClearPreview()"),
            "Studio clips only during peek and drops framing preview when hidden");
        check(strip.Contains("PointerCaptureLost += End") && strip.Contains("PointerCanceled += End")
            && strip.Contains("DoubleTapped") && controls.Contains("MakeScrubber(def.Label")
            && studioV2Src.Contains("MakeScrubber(label") && studioV2Src.Contains("_framingZoomSlider = MakeScrubber")
            && !(panelSrc + studioV2Src + controls).Contains("new Slider"),
            "Studio uses one capture-safe scrubber for native values, framing and FX");
        check(panelSrc.Contains("!_isLoadedWallpaperActiveOnTarget || _document is null")
            && panelSrc.Contains("_applyGate.Wait(0)") && workspaces.Contains("FlushPendingDeltaAsync")
            && panelSrc.Contains("OnBeforeEnter: () => SelectWorkspace(Workspace.Fx)"),
            "Studio previews active wallpaper edits without queuing CLI calls and reveals tour targets");
        check(!studioV2Src.Contains("可与上方 WE", StringComparison.Ordinal)
            && !studioV2Src.Contains("动态实时生效", StringComparison.Ordinal)
            && !studioV2Src.Contains("Opacity = 0.74", StringComparison.Ordinal)
            && !studioV2Src.Contains("Opacity = 0.78", StringComparison.Ordinal)
            && studioV2Src.Contains("AspectProbeSource.PreviewImageHeader", StringComparison.Ordinal),
            "Astra P0-4/P1: Studio V2 removes stacked text opacity, fixes directional copy, and flags preview dimensions");

        // 7. Astra P1 Bilibili progressive disclosure
        string biliWinSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));
        check(biliWinSrc.Contains("UpdateProgressiveChromeVisibility", StringComparison.Ordinal),
            "Astra P1: Bilibili harvest window applies progressive disclosure for pre-scan chrome");

        // 8. Astra P1 Usage Stats low-data guard
        string statsDashSrc = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.Dashboard.cs"));
        check(statsDashSrc.Contains("HasMeaningfulRankingData", StringComparison.Ordinal),
            "Astra P1: Usage Stats dashboard suppresses misleading #1 bar on low-data profiles");

        // 9. Astra P1 HD Export clickable empty preview & responsive footer
        string hdExportSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml.cs"));
        check(hdExportSrc.Contains("可直接导出，或先截取预览", StringComparison.Ordinal)
            && hdExportSrc.Contains("PreviewEmptyCaptureButton_Click", StringComparison.Ordinal)
            && hdExportSrc.Contains("ExportActionBar_SizeChanged", StringComparison.Ordinal),
            "Astra P1: HD Export clarifies empty preview, makes canvas clickable, and adapts footer at 780 DIP");
    }
}
