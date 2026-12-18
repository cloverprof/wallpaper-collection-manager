using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal sealed record WallpaperPropertyOption(string Label, JsonNode? Value, string RawValueKey);

internal sealed record WallpaperTextLink(string Label, string Url);

internal sealed class WallpaperPropertyDefinition
{
    public required string Key { get; init; }
    public required string Type { get; init; }
    public required string Label { get; init; }
    public string? Section { get; init; }
    public int Order { get; init; }
    public int Index { get; init; }
    public bool IsBuiltIn { get; init; }
    public string? Condition { get; init; }
    public JsonNode? DefaultValue { get; init; }
    public double Min { get; init; }
    public double Max { get; init; } = 100;
    public double Step { get; init; } = 1;
    public bool Fraction { get; init; }
    public int Precision { get; init; } = 2;
    public bool Editable { get; init; } = true;
    public string? ValueSuffix { get; init; }
    public string? FileType { get; init; }
    public string? Mode { get; init; }
    public string? AlertType { get; init; }
    public IReadOnlyList<WallpaperPropertyOption> Options { get; init; } = [];
    public IReadOnlyList<WallpaperTextLink> Links { get; init; } = [];

    public bool IsValueProperty => Type is not ("group" or "text" or "divider");
}

internal sealed class WallpaperConfigDocument
{
    public required string ProjectJsonPath { get; init; }
    public required string WallpaperDirectory { get; init; }
    public required string WallpaperFileKey { get; init; }
    public required string WallpaperType { get; init; }
    public required string Title { get; init; }
    public string? PreviewPath { get; init; }
    public string? WorkshopId { get; init; }
    public bool SupportsAudioProcessing { get; init; }
    public IReadOnlyList<WallpaperPropertyDefinition> Properties { get; init; } = [];

    public Dictionary<string, JsonNode?> CreateDefaultValues()
    {
        var values = new Dictionary<string, JsonNode?>(Properties.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var prop in Properties)
        {
            if (prop.IsValueProperty)
                values[prop.Key] = prop.DefaultValue?.DeepClone();
        }
        return values;
    }
}

internal static partial class WallpaperConfigSchema
{
    internal sealed record LutFilterInfo(string Id, string ChineseName, string EnglishName);

    internal static readonly IReadOnlyList<LutFilterInfo> LutFilters =
    [
        new("", "无", "None"),
        new("k23_b", "1 鲜明对比", "1 Vibrant Contrast"),
        new("lutx32_adventure", "2 暗夜虹彩", "2 Vibrant Darkness"),
        new("lutx32_coloration", "3 色彩增强", "3 Color Boost"),
        new("simple_film", "4 阴影增强", "4 Shadow Boost"),
        new("lutx32_bluenavy", "5 月光", "5 Moon Light"),
        new("80s_post-apocalyptic_action", "6 深夜", "6 Late Night"),
        new("desert_4", "7 沙漠", "7 Desert"),
        new("desperado", "8 正午阳光", "8 Midday Sun"),
        new("lutx32_dusk", "9 日出", "9 Sunrise"),
        new("lutx32_honeyb", "10 蜂蜜", "10 Honey"),
        new("lutx32_sandyskyd", "11 秋天", "11 Autumn"),
        new("lutx32_slate", "12 现代深褐色", "12 Sepia Modern"),
        new("lutx32_westernf", "13 西部", "13 Western"),
        new("setting_sun", "14 日落", "14 Sunset"),
        new("tower", "15 炫色崩裂", "15 Color Crush"),
        new("lutx32_amber", "16 琥珀", "16 Amber"),
        new("aliens_2", "17 毒绿色", "17 Toxic Green"),
        new("lutx32_daisy", "18 雏菊", "18 Daisy"),
        new("lutx32_emeraldd", "19 翡翠", "19 Emerald"),
        new("lutx32_ferne", "20 阴天", "20 Overcast"),
        new("lutx32_backsea", "21 蓝移", "21 Blueshift"),
        new("lutx32_beach", "22 海滩", "22 Beach"),
        new("lutx32_studio", "23 影棚布光", "23 Studio Lighting"),
        new("sharp_wasteland", "24 荒原", "24 Wasteland"),
        new("gamebob_2", "25 复古掌机", "25 Retro Handheld"),
    ];

    private sealed class BuiltInTemplateSet
    {
        public readonly WallpaperPropertyDefinition Volume;
        public readonly WallpaperPropertyDefinition Rate;
        public readonly WallpaperPropertyDefinition AudioRecording;
        public readonly WallpaperPropertyDefinition CameraParallax;
        public readonly WallpaperPropertyDefinition[] AlignmentProps;
        public readonly WallpaperPropertyDefinition[] ColorAdjustmentAndLutProps;
        public readonly string SchemeColorLabel;

        public BuiltInTemplateSet(bool isEnglish)
        {
            int order = -500;
            Volume = new()
            {
                Key = "volume", Type = "slider", Section = "playback",
                Label = isEnglish ? "Volume" : "音量", Order = order++, IsBuiltIn = true,
                DefaultValue = JsonValue.Create(50), Min = 0, Max = 100, Step = 1, Precision = 0, ValueSuffix = "%"
            };
            Rate = new()
            {
                Key = "rate", Type = "slider", Section = "playback",
                Label = isEnglish ? "Playback rate" : "播放速度", Order = order++, IsBuiltIn = true,
                DefaultValue = JsonValue.Create(100), Min = 10, Max = 200, Step = 1, Precision = 0, ValueSuffix = "%"
            };
            AudioRecording = new()
            {
                Key = "audiorecording", Type = "bool", Section = "playback",
                Label = isEnglish ? "Audio recording" : "音频录制", Order = order++, IsBuiltIn = true,
                DefaultValue = JsonValue.Create(true)
            };
            CameraParallax = new()
            {
                Key = "cameraparallax", Type = "bool", Section = "playback",
                Label = isEnglish ? "Mouse parallax" : "鼠标视差", Order = order++, IsBuiltIn = true,
                DefaultValue = JsonValue.Create(true)
            };

            WallpaperPropertyOption[] alignmentOptions =
            [
                new(isEnglish ? "Cover" : "填充", JsonValue.Create(0), "0"),
                new(isEnglish ? "Fill (Fit)" : "适应", JsonValue.Create(1), "1"),
                new(isEnglish ? "Stretch" : "拉伸", JsonValue.Create(2), "2"),
                new(isEnglish ? "Center" : "居中", JsonValue.Create(3), "3"),
                new(isEnglish ? "Free" : "自由", JsonValue.Create(4), "4"),
            ];

            AlignmentProps =
            [
                new()
                {
                    Key = "alignment", Type = "combo", Section = "alignment",
                    Label = isEnglish ? "Alignment" : "对齐方式", Order = order++, IsBuiltIn = true,
                    DefaultValue = JsonValue.Create(0), Options = alignmentOptions
                },
                new()
                {
                    Key = "alignmentposition", Type = "slider", Section = "alignment",
                    Label = isEnglish ? "Position" : "位置", Order = order++, IsBuiltIn = true,
                    Condition = "alignment.value < 2", DefaultValue = JsonValue.Create(50),
                    Min = 0, Max = 100, Step = 1, Precision = 0, ValueSuffix = "%"
                },
                new()
                {
                    Key = "alignmentx", Type = "slider", Section = "alignment",
                    Label = isEnglish ? "Horizontal" : "水平", Order = order++, IsBuiltIn = true,
                    Condition = "alignment.value == 3 || alignment.value == 4", DefaultValue = JsonValue.Create(50),
                    Min = 0, Max = 100, Step = 0.5, Fraction = true, Precision = 1, ValueSuffix = "%"
                },
                new()
                {
                    Key = "alignmenty", Type = "slider", Section = "alignment",
                    Label = isEnglish ? "Vertical" : "垂直", Order = order++, IsBuiltIn = true,
                    Condition = "alignment.value == 3 || alignment.value == 4", DefaultValue = JsonValue.Create(50),
                    Min = 0, Max = 100, Step = 0.5, Fraction = true, Precision = 1, ValueSuffix = "%"
                },
                new()
                {
                    Key = "alignmentz", Type = "slider", Section = "alignment",
                    Label = isEnglish ? "Zoom" : "缩放", Order = order++, IsBuiltIn = true,
                    Condition = "alignment.value == 4", DefaultValue = JsonValue.Create(100),
                    Min = 10, Max = 200, Step = 0.5, Fraction = true, Precision = 1, ValueSuffix = "%"
                },
                new()
                {
                    Key = "alignmentfliph", Type = "bool", Section = "alignment",
                    Label = isEnglish ? "Flip horizontally" : "水平翻转", Order = order++, IsBuiltIn = true,
                    DefaultValue = JsonValue.Create(false)
                }
            ];

            SchemeColorLabel = isEnglish ? "Scheme color" : "主题颜色";
            order++; // Reserve order slot for schemecolor

            var lutOptions = LutFilters.Select(f =>
                new WallpaperPropertyOption(isEnglish ? f.EnglishName : f.ChineseName, JsonValue.Create(f.Id), f.Id)).ToArray();

            ColorAdjustmentAndLutProps =
            [
                new()
                {
                    Key = "wec_e", Type = "bool", Section = "color",
                    Label = isEnglish ? "Show color options" : "显示颜色选项", Order = order++, IsBuiltIn = true,
                    DefaultValue = JsonValue.Create(false)
                },
                new()
                {
                    Key = "wec_brs", Type = "slider", Section = "color",
                    Label = isEnglish ? "Brightness" : "亮度", Order = order++, IsBuiltIn = true,
                    Condition = "wec_e.value", DefaultValue = JsonValue.Create(50), Min = 0, Max = 100, Step = 1, Precision = 0
                },
                new()
                {
                    Key = "wec_con", Type = "slider", Section = "color",
                    Label = isEnglish ? "Contrast" : "对比度", Order = order++, IsBuiltIn = true,
                    Condition = "wec_e.value", DefaultValue = JsonValue.Create(50), Min = 0, Max = 100, Step = 1, Precision = 0
                },
                new()
                {
                    Key = "wec_sa", Type = "slider", Section = "color",
                    Label = isEnglish ? "Saturation" : "饱和度", Order = order++, IsBuiltIn = true,
                    Condition = "wec_e.value", DefaultValue = JsonValue.Create(50), Min = 0, Max = 100, Step = 1, Precision = 0
                },
                new()
                {
                    Key = "wec_hue", Type = "slider", Section = "color",
                    Label = isEnglish ? "Hue shift" : "色相偏移", Order = order++, IsBuiltIn = true,
                    Condition = "wec_e.value", DefaultValue = JsonValue.Create(50), Min = 0, Max = 100, Step = 1, Precision = 0
                },
                new()
                {
                    Key = "wcc_v", Type = "combolutfilters", Section = "color",
                    Label = isEnglish ? "Image filter" : "图像滤镜", Order = order++, IsBuiltIn = true,
                    DefaultValue = JsonValue.Create(""), Options = lutOptions
                },
                new()
                {
                    Key = "wcc_amt", Type = "slider", Section = "color",
                    Label = isEnglish ? "Filter strength" : "滤镜强度", Order = order++, IsBuiltIn = true,
                    Condition = "wcc_v.value", DefaultValue = JsonValue.Create(100),
                    Min = 0, Max = 100, Step = 1, Precision = 0, ValueSuffix = "%"
                }
            ];
        }
    }

    private static readonly Lazy<BuiltInTemplateSet> ZhBuiltIns = new(() => new BuiltInTemplateSet(false));
    private static readonly Lazy<BuiltInTemplateSet> EnBuiltIns = new(() => new BuiltInTemplateSet(true));

    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> EngineLocaleCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, string> EmptyDictionary =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    internal static WallpaperConfigDocument Load(string projectJsonPath, string? engineDirectory = null, bool? englishOverride = null)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath) || !File.Exists(projectJsonPath))
            throw new FileNotFoundException(UiText.Get("找不到这张壁纸的本地文件，请刷新壁纸库后重试。"), projectJsonPath);

        bool isEnglish = englishOverride ?? UiText.IsEnglish;
        string fullProjectPath = Path.GetFullPath(projectJsonPath);
        string dir = Path.GetDirectoryName(fullProjectPath)!;

        using var stream = File.OpenRead(fullProjectPath);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("project.json root must be a JSON object.");

        string title = GetString(root, "title") ?? Path.GetFileName(dir);
        string rawType = (GetString(root, "type") ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(rawType))
            rawType = root.TryGetProperty("preset", out _) ? "preset" : "scene";

        string fileKey = ResolveWallpaperFileKey(fullProjectPath, dir, root, rawType);
        string? previewPath = ResolvePreviewPath(dir, GetString(root, "preview"));
        string? workshopId = ulong.TryParse(Path.GetFileName(dir), out var parsedId) ? parsedId.ToString(CultureInfo.InvariantCulture) : null;

        bool supportsAudio = false;
        string? subthemeSchemeColor = null;
        Dictionary<string, string>? projectLocalizations = null;
        JsonElement? customPropsElement = null;

        if (root.TryGetProperty("general", out var general) && general.ValueKind == JsonValueKind.Object)
        {
            if (general.TryGetProperty("supportsaudioprocessing", out var audioProp) && audioProp.ValueKind == JsonValueKind.True)
                supportsAudio = true;

            if (general.TryGetProperty("subtheme", out var subtheme) && subtheme.ValueKind == JsonValueKind.Object)
                subthemeSchemeColor = GetString(subtheme, "schemecolor");

            if (general.TryGetProperty("localization", out var locObj) && locObj.ValueKind == JsonValueKind.Object)
            {
                projectLocalizations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                LoadProjectLocalization(locObj, isEnglish, projectLocalizations);
            }

            if (general.TryGetProperty("properties", out var propsObj) && propsObj.ValueKind == JsonValueKind.Object)
                customPropsElement = propsObj;
        }

        string defaultSchemeColor = subthemeSchemeColor ?? "0 0 0";
        if (customPropsElement is { } propsForScheme
            && TryGetPropertyIgnoreCase(propsForScheme, "schemecolor", out var schemeElem)
            && schemeElem.ValueKind == JsonValueKind.Object
            && GetString(schemeElem, "value") is { Length: > 0 } schemeVal)
        {
            defaultSchemeColor = schemeVal;
        }

        var properties = new List<WallpaperPropertyDefinition>(20);
        AddBuiltInProperties(properties, rawType, supportsAudio, defaultSchemeColor, isEnglish);

        if (customPropsElement is { } customProps)
        {
            var engineLocale = LoadEngineLocale(engineDirectory, isEnglish);
            var projLoc = projectLocalizations ?? EmptyDictionary;
            var customList = new List<WallpaperPropertyDefinition>();
            int seq = 0;

            foreach (var prop in customProps.EnumerateObject())
            {
                if (string.Equals(prop.Name, "schemecolor", StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;

                var parsed = ParseCustomProperty(prop.Name, prop.Value, seq++, projLoc, engineLocale);
                if (parsed is not null) customList.Add(parsed);
            }

            if (customList.Count > 1)
            {
                customList.Sort(static (a, b) =>
                {
                    int cmp = a.Order.CompareTo(b.Order);
                    return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
                });
            }
            properties.AddRange(customList);
        }

        return new WallpaperConfigDocument
        {
            ProjectJsonPath = fullProjectPath,
            WallpaperDirectory = dir,
            WallpaperFileKey = fileKey,
            WallpaperType = rawType,
            Title = title,
            PreviewPath = previewPath,
            WorkshopId = workshopId,
            SupportsAudioProcessing = supportsAudio,
            Properties = properties
        };
    }

    internal static string ResolveWallpaperFileKey(string projectJsonPath, string directory, JsonElement root, string normalizedType)
    {
        string scenePkg = Path.Combine(directory, "scene.pkg");
        if (normalizedType is "scene" or "preset" && File.Exists(scenePkg))
            return NormalizeFileKey(scenePkg);

        string? relFile = GetString(root, "file");
        if (!string.IsNullOrWhiteSpace(relFile) && !Path.IsPathRooted(relFile))
        {
            try
            {
                string fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string candidate = Path.GetFullPath(relFile, fullDir);
                if (candidate.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                    return NormalizeFileKey(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }

        return NormalizeFileKey(projectJsonPath);
    }

    internal static string NormalizeFileKey(string path) => path.Replace('\\', '/');

    private static void AddBuiltInProperties(
        List<WallpaperPropertyDefinition> list,
        string wallpaperType,
        bool supportsAudio,
        string defaultSchemeColor,
        bool isEnglish)
    {
        var t = (isEnglish ? EnBuiltIns : ZhBuiltIns).Value;
        bool isSceneOrVideo = wallpaperType is "scene" or "video" or "preset" or "image" or "";
        bool isScene = wallpaperType is "scene" or "preset" or "";
        bool hasAudio = wallpaperType is "scene" or "video" or "web" or "preset" or "";

        if (hasAudio) list.Add(t.Volume);
        if (isSceneOrVideo) list.Add(t.Rate);
        if (supportsAudio) list.Add(t.AudioRecording);
        if (isScene) list.Add(t.CameraParallax);
        if (isSceneOrVideo) list.AddRange(t.AlignmentProps);

        list.Add(new WallpaperPropertyDefinition
        {
            Key = "schemecolor",
            Type = "color",
            Section = "color",
            Label = t.SchemeColorLabel,
            Order = -490,
            IsBuiltIn = true,
            DefaultValue = JsonValue.Create(WallpaperColorMath.NormalizeRgbString(defaultSchemeColor))
        });

        if (isSceneOrVideo) list.AddRange(t.ColorAdjustmentAndLutProps);
    }

    private static WallpaperPropertyDefinition? ParseCustomProperty(
        string key,
        JsonElement obj,
        int sequence,
        IReadOnlyDictionary<string, string> projectLocale,
        IReadOnlyDictionary<string, string> engineLocale)
    {
        string rawType = (GetString(obj, "type") ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(rawType))
            rawType = obj.TryGetProperty("options", out _) ? "combo" : "text";

        string rawText = ResolveLocalizedText(GetString(obj, "text") ?? key, projectLocale, engineLocale);
        var (cleanLabel, links) = CleanHtmlLabel(rawText);
        if (string.IsNullOrWhiteSpace(cleanLabel) && links.Count == 0 && rawType == "text")
            return null;

        int order = GetInt(obj, "order") ?? (1000 + sequence);
        int index = GetInt(obj, "index") ?? sequence;
        string? condition = GetString(obj, "condition");
        if (string.IsNullOrWhiteSpace(condition)) condition = null;

        JsonNode? defaultVal = obj.TryGetProperty("value", out var valElem) ? ToJsonNode(valElem) : null;

        double min = GetDouble(obj, "min") ?? 0;
        double max = GetDouble(obj, "max") ?? 100;
        if (max < min) (min, max) = (max, min);

        bool fraction = obj.TryGetProperty("fraction", out var fracElem) && fracElem.ValueKind == JsonValueKind.True;
        int precision = Math.Clamp(GetInt(obj, "precision") ?? (fraction ? 2 : 0), 0, 6);
        double step = GetDouble(obj, "step") ?? (fraction ? Math.Pow(10, -Math.Min(precision, 3)) : 1);
        if (step <= 0) step = fraction ? 0.01 : 1;
        bool editable = !obj.TryGetProperty("editable", out var editElem) || editElem.ValueKind != JsonValueKind.False;

        IReadOnlyList<WallpaperPropertyOption> options = [];
        if (obj.TryGetProperty("options", out var optsElem) && optsElem.ValueKind == JsonValueKind.Array)
        {
            var optList = new List<WallpaperPropertyOption>();
            foreach (var opt in optsElem.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object) continue;
                string optLabel = CleanHtmlLabel(ResolveLocalizedText(GetString(opt, "label") ?? "", projectLocale, engineLocale)).Text;
                JsonNode? optVal = opt.TryGetProperty("value", out var ov) ? ToJsonNode(ov) : JsonValue.Create("");
                string rawKey = WallpaperConditionEvaluator.NodeToKeyString(optVal);
                if (string.IsNullOrWhiteSpace(optLabel)) optLabel = rawKey;
                optList.Add(new WallpaperPropertyOption(optLabel, optVal, rawKey));
            }
            options = optList;
        }

        if (rawType == "bool" && defaultVal is null) defaultVal = JsonValue.Create(false);
        else if (rawType is "slider" or "int" && defaultVal is null) defaultVal = JsonValue.Create(min);
        else if (rawType == "color")
            defaultVal = JsonValue.Create(WallpaperColorMath.NormalizeRgbString(defaultVal?.ToString() ?? "0 0 0"));
        else if (rawType is "textinput" or "file" or "directory" or "scenetexture" or "usershortcut" && defaultVal is null)
            defaultVal = JsonValue.Create("");

        return new WallpaperPropertyDefinition
        {
            Key = key, Type = rawType, Section = "custom",
            Label = string.IsNullOrWhiteSpace(cleanLabel) ? key : cleanLabel,
            Order = order, Index = index, IsBuiltIn = false, Condition = condition,
            DefaultValue = defaultVal, Min = min, Max = max, Step = step,
            Fraction = fraction, Precision = precision, Editable = editable,
            FileType = GetString(obj, "fileType"), Mode = GetString(obj, "mode"),
            AlertType = GetString(obj, "alerttype"), Options = options, Links = links
        };
    }

    internal static (string Text, IReadOnlyList<WallpaperTextLink> Links) CleanHtmlLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("", []);
        if (!raw.Contains('<') && !raw.Contains('&')) return (raw.Trim(), []);

        List<WallpaperTextLink>? links = null;
        foreach (Match match in AnchorRegex().Matches(raw))
        {
            string url = WebUtility.HtmlDecode(match.Groups["href"].Value.Trim());
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                continue;
            string inner = WebUtility.HtmlDecode(StripTagsRegex().Replace(match.Groups["inner"].Value, " ")).Trim();
            if (string.IsNullOrWhiteSpace(inner)) inner = uri.Host;
            links ??= [];
            if (!links.Any(l => string.Equals(l.Url, url, StringComparison.OrdinalIgnoreCase)))
                links.Add(new WallpaperTextLink(inner, url));
        }

        string text = WebUtility.HtmlDecode(StripTagsRegex().Replace(BrTagRegex().Replace(raw, "\n"), ""));
        var sb = new StringBuilder(text.Length);
        foreach (string rawLine in text.Split('\n'))
        {
            string line = CollapseSpacesRegex().Replace(rawLine, " ").Trim();
            if (line.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
        }
        return (sb.ToString(), (IReadOnlyList<WallpaperTextLink>?)links ?? []);
    }

    private static void LoadProjectLocalization(JsonElement locObj, bool isEnglish, Dictionary<string, string> target)
    {
        string[] preferred = isEnglish
            ? ["en-us", "en", "zh-chs", "zh-cn"]
            : ["zh-chs", "zh-cn", "zh-cht", "en-us", "en"];

        for (int i = preferred.Length - 1; i >= 0; i--)
        {
            if (!TryGetPropertyIgnoreCase(locObj, preferred[i], out var langObj) || langObj.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var entry in langObj.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString() is { } s)
                    target[entry.Name] = s;
            }
        }
    }

    private static IReadOnlyDictionary<string, string> LoadEngineLocale(string? engineDirectory, bool isEnglish)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory)) return EmptyDictionary;
        string file = Path.Combine(engineDirectory, "locale", isEnglish ? "ui_en-us.json" : "ui_zh-chs.json");
        if (!File.Exists(file)) return EmptyDictionary;

        return EngineLocaleCache.GetOrAdd(file, static path =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return EmptyDictionary;
                // Keep only property & editor-property locale keys (~5% of file) instead of retaining 300KB+ of unrelated UI strings.
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) continue;
                    string k = prop.Name;
                    if (k.StartsWith("ui_browse_properties_", StringComparison.OrdinalIgnoreCase)
                        || k.StartsWith("ui_browse_lut_filter_", StringComparison.OrdinalIgnoreCase)
                        || k.StartsWith("ui_editor_properties_", StringComparison.OrdinalIgnoreCase)
                        || k.StartsWith("ui_editor_importer_type_", StringComparison.OrdinalIgnoreCase)
                        || k.StartsWith("ui_editor_user_properties_", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.GetString() is { } val) map[k] = val;
                    }
                }
                return map;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return EmptyDictionary;
            }
        });
    }

    private static string ResolveLocalizedText(
        string? raw,
        IReadOnlyDictionary<string, string> projectLocale,
        IReadOnlyDictionary<string, string> engineLocale)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (projectLocale.Count > 0 && projectLocale.TryGetValue(trimmed, out var projText)) return projText;
        if (engineLocale.Count > 0 && trimmed.StartsWith("ui_", StringComparison.OrdinalIgnoreCase)
            && engineLocale.TryGetValue(trimmed, out var engText)) return engText;
        return raw;
    }

    private static string? ResolvePreviewPath(string dir, string? relativePreview)
    {
        string fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!string.IsNullOrWhiteSpace(relativePreview) && !Path.IsPathRooted(relativePreview))
        {
            if (TryResolveChildFile(fullDir, relativePreview) is { } direct) return direct;
        }
        foreach (string fallback in new[] { "preview.jpg", "preview.png", "preview.gif" })
        {
            if (TryResolveChildFile(fullDir, fallback) is { } found) return found;
        }
        return null;
    }

    private static string? TryResolveChildFile(string fullDirWithSep, string relative)
    {
        try
        {
            string full = Path.GetFullPath(Path.Combine(fullDirWithSep, relative));
            return full.StartsWith(fullDirWithSep, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.String ? elem.GetString() : null;

    private static int? GetInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var elem)) return null;
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out int i)) return i;
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out double d)) return (int)Math.Round(d);
        if (elem.ValueKind == JsonValueKind.String && int.TryParse(elem.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s)) return s;
        return null;
    }

    private static double? GetDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var elem)) return null;
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out double d)) return d;
        if (elem.ValueKind == JsonValueKind.String && double.TryParse(elem.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double s)) return s;
        return null;
    }

    internal static JsonNode? ToJsonNode(JsonElement elem) => elem.ValueKind switch
    {
        JsonValueKind.True => JsonValue.Create(true),
        JsonValueKind.False => JsonValue.Create(false),
        JsonValueKind.String => JsonValue.Create(elem.GetString() ?? ""),
        JsonValueKind.Number => elem.TryGetInt32(out int i) ? JsonValue.Create(i)
            : elem.TryGetInt64(out long l) ? JsonValue.Create(l)
            : JsonValue.Create(elem.GetDouble()),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => JsonNode.Parse(elem.GetRawText())
    };

    [GeneratedRegex(@"<a\b[^>]*href\s*=\s*[""'](?<href>[^""']+)[""'][^>]*>(?<inner>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnchorRegex();

    [GeneratedRegex(@"<\s*(br|/p|/div|/h[1-6])\s*/?\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BrTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex StripTagsRegex();

    [GeneratedRegex(@"[ \t\r]{2,}")]
    private static partial Regex CollapseSpacesRegex();
}

internal static class WallpaperColorMath
{
    public static (byte R, byte G, byte B) ParseRgbString(string? rgb)
    {
        if (string.IsNullOrWhiteSpace(rgb)) return (0, 0, 0);
        ReadOnlySpan<char> trimmed = rgb.AsSpan().Trim();
        if (trimmed[0] == '#')
            return TryParseHex(rgb, out var hexRgb) ? hexRgb : ((byte)0, (byte)0, (byte)0);

        Span<double> comps = stackalloc double[3];
        int count = 0;
        int pos = 0;
        while (pos < trimmed.Length && count < 3)
        {
            while (pos < trimmed.Length && (trimmed[pos] is ' ' or '\t' or ',')) pos++;
            int start = pos;
            while (pos < trimmed.Length && trimmed[pos] is not (' ' or '\t' or ',')) pos++;
            if (pos > start && double.TryParse(trimmed[start..pos], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                comps[count++] = v;
            else
                return (0, 0, 0);
        }
        if (count < 3) return (0, 0, 0);

        double r = comps[0], g = comps[1], b = comps[2];
        if (r > 1.0 || g > 1.0 || b > 1.0) { r /= 255.0; g /= 255.0; b /= 255.0; }
        return (ToByte(r), ToByte(g), ToByte(b));
    }

    public static string ToRgbString(byte r, byte g, byte b) =>
        string.Format(CultureInfo.InvariantCulture, "{0:0.#####} {1:0.#####} {2:0.#####}", r / 255.0, g / 255.0, b / 255.0);

    public static string NormalizeRgbString(string? rgb)
    {
        var (r, g, b) = ParseRgbString(rgb);
        return ToRgbString(r, g, b);
    }

    public static string ToHex(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";

    public static bool TryParseHex(string? text, out (byte R, byte G, byte B) color)
    {
        color = (0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        ReadOnlySpan<char> s = text.AsSpan().Trim();
        if (s.Length > 0 && s[0] == '#') s = s[1..];
        if (s.Length == 3)
        {
            Span<char> expanded = [s[0], s[0], s[1], s[1], s[2], s[2]];
            return TryParseHex6(expanded, out color);
        }
        if (s.Length == 8) s = s[2..];
        return s.Length == 6 && TryParseHex6(s, out color);
    }

    private static bool TryParseHex6(ReadOnlySpan<char> s, out (byte R, byte G, byte B) color)
    {
        color = (0, 0, 0);
        if (!byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            || !byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            || !byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            return false;
        color = (r, g, b);
        return true;
    }

    private static byte ToByte(double unit) => (byte)Math.Clamp((int)Math.Round(unit * 255.0), 0, 255);
}

internal static class WallpaperPropertySerializer
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string BuildCliPropertiesJson(IReadOnlyDictionary<string, JsonNode?> properties)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in properties)
            if (value is not null) obj[key] = value.DeepClone();
        return obj.ToJsonString(CompactJson);
    }

    public static string WrapRawCliPayload(string json) => $"RAW~({json})~END";

    public static string ExportShareJson(IReadOnlyDictionary<string, JsonNode?> properties)
    {
        var obj = new JsonObject();
        foreach (var key in properties.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            if (properties[key] is { } val) obj[key] = val.DeepClone();
        return obj.ToJsonString(IndentedJson);
    }

    public static string ExportShareBase64(IReadOnlyDictionary<string, JsonNode?> properties) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(BuildCliPropertiesJson(properties)));

    public static Dictionary<string, JsonNode?> ParseSharePayload(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            throw new FormatException(UiText.Get("预设内容为空。"));

        string trimmed = rawInput.Trim();
        if (trimmed.StartsWith("RAW~(", StringComparison.Ordinal) && trimmed.EndsWith(")~END", StringComparison.Ordinal))
            trimmed = trimmed[5..^5].Trim();

        string jsonText = trimmed;
        if (!trimmed.StartsWith('{'))
        {
            try { jsonText = Encoding.UTF8.GetString(Convert.FromBase64String(trimmed)).Trim(); }
            catch (FormatException)
            {
                throw new FormatException(UiText.Get("无法解析预设内容，请提供有效的 JSON 或 Base64 字符串。"));
            }
        }

        JsonNode? parsed;
        try { parsed = JsonNode.Parse(jsonText); }
        catch (JsonException) { throw new FormatException(UiText.Get("JSON 格式有误，请检查后重试。")); }

        if (parsed is not JsonObject obj)
            throw new FormatException(UiText.Get("预设 JSON 根节点必须是对象。"));

        if (obj.Count <= 2 && obj["properties"] is JsonObject innerProps)
            obj = innerProps;

        var result = new Dictionary<string, JsonNode?>(obj.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, val) in obj)
            if (val is not null) result[key] = val.DeepClone();
        return result;
    }
}
