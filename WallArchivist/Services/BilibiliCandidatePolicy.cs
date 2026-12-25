using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WallArchivist.Services;

internal enum CandidateSortMode
{
    Recommended,
    Subscribers,
    WilsonRating,
    SizeAscending,
    SizeDescending,
    CoverSimilarity
}

internal enum CandidateTypePreference
{
    Balanced,
    Scene,
    Video,
    Web
}

internal enum CandidateSelectionIntent
{
    Auto,
    ManualPick,
    ManualNone
}

internal enum CleanupIntent
{
    None,
    AfterSuccessfulSubscription,
    ExplicitRemoval,
    ExplicitKeep
}

internal enum CandidateMatchOrigin
{
    TrustedDirectId,
    ContextualBareId,
    AiProvidedId,
    SearchMatch,
    CompilationItem
}

internal enum CandidatePolicyPreset
{
    Balanced,
    QualityScene,
    Uhd4KVideo,
    CompactStorage,
    Custom
}

internal enum CandidateBindMode
{
    CacheOnly,
    AllowVisibleFetch
}

internal sealed record CandidateSizeRule(
    long? MinBytes,
    long? MaxBytes)
{
    public static CandidateSizeRule None { get; } = new(null, null);

    [JsonIgnore]
    public bool HasLimit => (MinBytes is > 0) || (MaxBytes is > 0);

    public CandidateSizeRule Normalize()
    {
        long? min = MinBytes is > 0 ? MinBytes : null;
        long? max = MaxBytes is > 0 ? MaxBytes : null;
        if (min.HasValue && max.HasValue && min.Value > max.Value)
            (min, max) = (max, min);
        return new CandidateSizeRule(min, max);
    }

    public bool EqualsValue(CandidateSizeRule? other)
    {
        if (other is null) return !HasLimit;
        var a = Normalize();
        var b = other.Normalize();
        return a.MinBytes == b.MinBytes && a.MaxBytes == b.MaxBytes;
    }
}

internal sealed record BilibiliCandidatePolicy(
    CandidateSortMode Sort,
    CandidateTypePreference TypePreference,
    int MinVisualPercent,
    ulong? MinSubscribers,
    string[] AllowedTypes,
    Dictionary<string, CandidateSizeRule> SizeRules,
    int? MinResolutionHeight,
    bool PreferCraftedScenes,
    bool AutoSelectFirst)
{
    public const int DefaultHighConfidenceMinVisualPercent = 55;
    public const int DefaultNeedsReviewMinVisualPercent = 55;
    public const long CompactSceneMaxBytes = 30L * 1024 * 1024;
    public const long CompactVideoMaxBytes = 50L * 1024 * 1024;
    public const long CompactWebMaxBytes = 30L * 1024 * 1024;
    public const long CompactApplicationMaxBytes = 30L * 1024 * 1024;

    public static readonly string[] AllWallpaperTypes = ["scene", "video", "web", "application"];

    public static int GetDefaultMinVisualPercent(BilibiliHarvestBucket bucket) =>
        bucket == BilibiliHarvestBucket.NeedsReview
            ? DefaultNeedsReviewMinVisualPercent
            : DefaultHighConfidenceMinVisualPercent;

    public static BilibiliCandidatePolicy CreateDefault(BilibiliHarvestBucket bucket) =>
        new(
            Sort: CandidateSortMode.Recommended,
            TypePreference: CandidateTypePreference.Balanced,
            MinVisualPercent: GetDefaultMinVisualPercent(bucket),
            MinSubscribers: null,
            AllowedTypes: [.. AllWallpaperTypes],
            SizeRules: new Dictionary<string, CandidateSizeRule>(StringComparer.OrdinalIgnoreCase),
            MinResolutionHeight: null,
            PreferCraftedScenes: false,
            AutoSelectFirst: true);

    public static BilibiliCandidatePolicy DefaultHighConfidence => CreateDefault(BilibiliHarvestBucket.HighConfidence);
    public static BilibiliCandidatePolicy DefaultNeedsReview => CreateDefault(BilibiliHarvestBucket.NeedsReview);

    [JsonIgnore]
    public bool HasActiveTypeRestriction
    {
        get
        {
            if (AllowedTypes is null) return false;
            var set = new HashSet<string>(AllowedTypes, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < AllWallpaperTypes.Length; i++)
            {
                if (!set.Contains(AllWallpaperTypes[i]))
                    return true;
            }
            return false;
        }
    }

    [JsonIgnore]
    public bool HasAnySizeRule =>
        SizeRules is { Count: > 0 } && SizeRules.Values.Any(r => r is not null && r.HasLimit);

    public bool TryGetSizeRule(string? normalizedType, out CandidateSizeRule rule)
    {
        rule = CandidateSizeRule.None;
        if (string.IsNullOrWhiteSpace(normalizedType) || SizeRules is not { Count: > 0 })
            return false;

        if (SizeRules.TryGetValue(normalizedType, out var direct) && direct is not null && direct.HasLimit)
        {
            rule = direct.Normalize();
            return true;
        }

        foreach (var (key, value) in SizeRules)
        {
            if (string.Equals(key?.Trim(), normalizedType, StringComparison.OrdinalIgnoreCase)
                && value is not null && value.HasLimit)
            {
                rule = value.Normalize();
                return true;
            }
        }

        return false;
    }

    public bool IsTypeAllowed(string normalizedType)
    {
        if (AllowedTypes is null) return true;
        for (int i = 0; i < AllowedTypes.Length; i++)
        {
            if (string.Equals(AllowedTypes[i], normalizedType, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public BilibiliCandidatePolicy Normalize(int defaultMinVisualPercent = DefaultHighConfidenceMinVisualPercent)
    {
        int clampedVisual = Math.Clamp(MinVisualPercent, 0, 100);
        ulong? minSubs = MinSubscribers is > 0 ? MinSubscribers : null;
        int? minRes = MinResolutionHeight is > 0 ? MinResolutionHeight : null;

        string[] normalizedTypes;
        if (AllowedTypes is null)
        {
            normalizedTypes = [.. AllWallpaperTypes];
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>(AllWallpaperTypes.Length);
            foreach (string raw in AllowedTypes)
            {
                string t = (raw ?? "").Trim().ToLowerInvariant();
                if (t is "scene" or "video" or "web" or "application" && seen.Add(t))
                    list.Add(t);
            }
            normalizedTypes = list.ToArray();
        }

        var normalizedRules = new Dictionary<string, CandidateSizeRule>(StringComparer.OrdinalIgnoreCase);
        if (SizeRules is { Count: > 0 })
        {
            foreach (var (rawKey, rawRule) in SizeRules)
            {
                if (rawRule is null) continue;
                string key = (rawKey ?? "").Trim().ToLowerInvariant();
                if (key is not ("scene" or "video" or "web" or "application"))
                    continue;
                var norm = rawRule.Normalize();
                if (norm.HasLimit)
                    normalizedRules[key] = norm;
            }
        }

        var sort = Enum.IsDefined(Sort) ? Sort : CandidateSortMode.Recommended;
        var typePref = Enum.IsDefined(TypePreference) ? TypePreference : CandidateTypePreference.Balanced;

        // Suppress unused parameter warning while keeping explicit default parameter semantics clear
        _ = defaultMinVisualPercent;

        return new BilibiliCandidatePolicy(
            Sort: sort,
            TypePreference: typePref,
            MinVisualPercent: clampedVisual,
            MinSubscribers: minSubs,
            AllowedTypes: normalizedTypes,
            SizeRules: normalizedRules,
            MinResolutionHeight: minRes,
            PreferCraftedScenes: PreferCraftedScenes,
            AutoSelectFirst: AutoSelectFirst);
    }

    /// <summary>
    /// Applies one of the 4 audited named presets.
    /// Balanced restores the bucket's default MinVisualPercent; QualityScene, Uhd4KVideo,
    /// and CompactStorage preserve the user's current MinVisualPercent safety gate.
    /// </summary>
    public BilibiliCandidatePolicy ApplyPreset(CandidatePolicyPreset preset, BilibiliHarvestBucket bucket)
    {
        int currentMinVisual = Math.Clamp(MinVisualPercent, 0, 100);
        return preset switch
        {
            CandidatePolicyPreset.Balanced => CreateDefault(bucket),

            CandidatePolicyPreset.QualityScene => new BilibiliCandidatePolicy(
                Sort: CandidateSortMode.Recommended,
                TypePreference: CandidateTypePreference.Scene,
                MinVisualPercent: currentMinVisual,
                MinSubscribers: null,
                AllowedTypes: [.. AllWallpaperTypes],
                SizeRules: new Dictionary<string, CandidateSizeRule>(StringComparer.OrdinalIgnoreCase),
                MinResolutionHeight: null,
                PreferCraftedScenes: true,
                AutoSelectFirst: true),

            CandidatePolicyPreset.Uhd4KVideo => new BilibiliCandidatePolicy(
                Sort: CandidateSortMode.Recommended,
                TypePreference: CandidateTypePreference.Video,
                MinVisualPercent: currentMinVisual,
                MinSubscribers: null,
                AllowedTypes: ["video"],
                SizeRules: new Dictionary<string, CandidateSizeRule>(StringComparer.OrdinalIgnoreCase),
                MinResolutionHeight: 2160,
                PreferCraftedScenes: false,
                AutoSelectFirst: true),

            CandidatePolicyPreset.CompactStorage => new BilibiliCandidatePolicy(
                Sort: CandidateSortMode.Recommended,
                TypePreference: CandidateTypePreference.Balanced,
                MinVisualPercent: currentMinVisual,
                MinSubscribers: null,
                AllowedTypes: [.. AllWallpaperTypes],
                SizeRules: new Dictionary<string, CandidateSizeRule>(StringComparer.OrdinalIgnoreCase)
                {
                    ["scene"] = new(null, CompactSceneMaxBytes),
                    ["video"] = new(null, CompactVideoMaxBytes),
                    ["web"] = new(null, CompactWebMaxBytes),
                    ["application"] = new(null, CompactApplicationMaxBytes)
                },
                MinResolutionHeight: null,
                PreferCraftedScenes: false,
                AutoSelectFirst: true),

            _ => Normalize(GetDefaultMinVisualPercent(bucket))
        };
    }

    public CandidatePolicyPreset DetectPreset(BilibiliHarvestBucket bucket)
    {
        var norm = Normalize(GetDefaultMinVisualPercent(bucket));
        if (norm.EqualsValue(CreateDefault(bucket)))
            return CandidatePolicyPreset.Balanced;
        if (norm.EqualsValue(norm.ApplyPreset(CandidatePolicyPreset.QualityScene, bucket)))
            return CandidatePolicyPreset.QualityScene;
        if (norm.EqualsValue(norm.ApplyPreset(CandidatePolicyPreset.Uhd4KVideo, bucket)))
            return CandidatePolicyPreset.Uhd4KVideo;
        if (norm.EqualsValue(norm.ApplyPreset(CandidatePolicyPreset.CompactStorage, bucket)))
            return CandidatePolicyPreset.CompactStorage;
        return CandidatePolicyPreset.Custom;
    }

    public bool EqualsValue(BilibiliCandidatePolicy? other)
    {
        if (other is null) return false;
        var a = Normalize();
        var b = other.Normalize();
        if (a.Sort != b.Sort
            || a.TypePreference != b.TypePreference
            || a.MinVisualPercent != b.MinVisualPercent
            || a.MinSubscribers != b.MinSubscribers
            || a.MinResolutionHeight != b.MinResolutionHeight
            || a.PreferCraftedScenes != b.PreferCraftedScenes
            || a.AutoSelectFirst != b.AutoSelectFirst)
        {
            return false;
        }

        if (a.AllowedTypes.Length != b.AllowedTypes.Length)
            return false;
        var typeSet = new HashSet<string>(a.AllowedTypes, StringComparer.OrdinalIgnoreCase);
        if (!typeSet.SetEquals(b.AllowedTypes))
            return false;

        if (a.SizeRules.Count != b.SizeRules.Count)
            return false;
        foreach (var (key, ruleA) in a.SizeRules)
        {
            if (!b.TryGetSizeRule(key, out var ruleB) || !ruleA.EqualsValue(ruleB))
                return false;
        }
        return true;
    }
}

internal sealed record BilibiliCandidatePreferences(
    int Version,
    bool LinkTabs,
    int DisplayLimit,
    bool AutoCleanupOnSelect = true,
    BilibiliCandidatePolicy? HighConfidence = null,
    BilibiliCandidatePolicy? NeedsReview = null,
    BilibiliCandidateUserPreset[]? CustomPresets = null,
    string? ActivePresetId = null,
    BilibiliRememberedScanOptions? LastScanOptions = null)
{
    public const int CurrentVersion = 1;
    public const int DefaultDisplayLimit = 5;
    public static readonly int[] AllowedDisplayLimits = [3, 5, 8, 10];

    [JsonIgnore]
    public BilibiliCandidateUserPreset[] EffectiveCustomPresets =>
        BilibiliCandidatePresetCatalog.NormalizeCustomPresets(CustomPresets);

    public static BilibiliCandidatePreferences Default => new(
        Version: CurrentVersion,
        LinkTabs: false,
        DisplayLimit: DefaultDisplayLimit,
        AutoCleanupOnSelect: true,
        HighConfidence: BilibiliCandidatePolicy.DefaultHighConfidence,
        NeedsReview: BilibiliCandidatePolicy.DefaultNeedsReview);

    public BilibiliCandidatePolicy EffectiveHighConfidence =>
        (HighConfidence ?? BilibiliCandidatePolicy.DefaultHighConfidence)
            .Normalize(BilibiliCandidatePolicy.DefaultHighConfidenceMinVisualPercent);

    public BilibiliCandidatePolicy EffectiveNeedsReview =>
        (NeedsReview ?? BilibiliCandidatePolicy.DefaultNeedsReview)
            .Normalize(BilibiliCandidatePolicy.DefaultNeedsReviewMinVisualPercent);

    public BilibiliCandidatePolicy GetPolicyForBucket(BilibiliHarvestBucket bucket)
    {
        if (bucket == BilibiliHarvestBucket.NeedsReview)
            return LinkTabs ? EffectiveHighConfidence : EffectiveNeedsReview;
        return EffectiveHighConfidence;
    }

    public BilibiliCandidatePreferences WithUpdatedPolicy(BilibiliHarvestBucket bucket, BilibiliCandidatePolicy updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        var norm = updated.Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(bucket));
        if (LinkTabs)
        {
            return Normalize() with
            {
                HighConfidence = norm,
                NeedsReview = norm
            };
        }

        return bucket == BilibiliHarvestBucket.NeedsReview
            ? Normalize() with { NeedsReview = norm }
            : Normalize() with { HighConfidence = norm };
    }

    public static int NormalizeDisplayLimit(int raw)
    {
        if (raw <= 0) return DefaultDisplayLimit;
        for (int i = 0; i < AllowedDisplayLimits.Length; i++)
        {
            if (AllowedDisplayLimits[i] == raw)
                return raw;
        }
        int best = AllowedDisplayLimits[0];
        int bestDist = Math.Abs(raw - best);
        for (int i = 1; i < AllowedDisplayLimits.Length; i++)
        {
            int dist = Math.Abs(raw - AllowedDisplayLimits[i]);
            if (dist < bestDist)
            {
                best = AllowedDisplayLimits[i];
                bestDist = dist;
            }
        }
        return best;
    }

    public BilibiliCandidatePreferences Normalize()
    {
        var custom = BilibiliCandidatePresetCatalog.NormalizeCustomPresets(CustomPresets);
        string? activeId = string.IsNullOrWhiteSpace(ActivePresetId) ? null : ActivePresetId.Trim();
        if (activeId is not null
            && !BilibiliCandidatePresetCatalog.IsBuiltInId(activeId)
            && !custom.Any(p => string.Equals(p.Id, activeId, StringComparison.OrdinalIgnoreCase)))
        {
            activeId = null;
        }

        return new(
            Version: CurrentVersion,
            LinkTabs: LinkTabs,
            DisplayLimit: NormalizeDisplayLimit(DisplayLimit),
            AutoCleanupOnSelect: AutoCleanupOnSelect,
            HighConfidence: EffectiveHighConfidence,
            NeedsReview: EffectiveNeedsReview,
            CustomPresets: custom.Length > 0 ? custom : null,
            ActivePresetId: activeId,
            LastScanOptions: LastScanOptions?.Normalize());
    }
}

internal sealed class BilibiliCandidatePreferencesStore
{
    public const string FileName = "bilibili-candidate-preferences.json";
    private const long MaxFileBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _ioLock = new();

    public string PreferencesFilePath { get; }

    public BilibiliCandidatePreferencesStore(string? profileDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory)
            ? LocalDataPaths.ProfileDirectory
            : profileDirectory;
        PreferencesFilePath = Path.Combine(dir, FileName);
    }

    public bool Exists => File.Exists(PreferencesFilePath);

    public void Save(BilibiliCandidatePreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var normalized = preferences.Normalize();
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);

        lock (_ioLock)
        {
            string? dir = Path.GetDirectoryName(PreferencesFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = PreferencesFilePath + ".tmp";
            File.WriteAllBytes(tempPath, utf8);
            File.Move(tempPath, PreferencesFilePath, overwrite: true);
        }
    }

    public BilibiliCandidatePreferences Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(PreferencesFilePath))
                return BilibiliCandidatePreferences.Default;

            try
            {
                var info = new FileInfo(PreferencesFilePath);
                if (info.Length <= 0 || info.Length > MaxFileBytes)
                    return BilibiliCandidatePreferences.Default;

                using var fs = new FileStream(
                    PreferencesFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete);

                var loaded = JsonSerializer.Deserialize<BilibiliCandidatePreferences>(fs, JsonOptions);
                if (loaded is null || loaded.Version <= 0 || loaded.Version > BilibiliCandidatePreferences.CurrentVersion)
                    return BilibiliCandidatePreferences.Default;

                return loaded.Normalize();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine($"Failed loading Bilibili candidate preferences: {ex.GetType().Name}");
                return BilibiliCandidatePreferences.Default;
            }
        }
    }
}
