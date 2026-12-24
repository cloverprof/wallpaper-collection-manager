using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WallArchivist.Services;

internal sealed record BilibiliCandidateUserPreset(
    string Id,
    string Name,
    BilibiliCandidatePolicy Policy,
    bool AutoCleanupOnSelect,
    int DisplayLimit,
    bool LinkTabs,
    DateTimeOffset UpdatedUtc);

internal sealed record BilibiliRememberedScanOptions(
    bool IncludeWatchLater = true,
    long[]? FavoriteFolderIds = null,
    int MaxVideosToScan = 0,
    bool EnableCoverOcr = true)
{
    public BilibiliRememberedScanOptions Normalize()
    {
        long[] ids = FavoriteFolderIds is { Length: > 0 }
            ? FavoriteFolderIds.Where(static id => id > 0).Distinct().Take(128).ToArray()
            : [];
        return new BilibiliRememberedScanOptions(
            IncludeWatchLater: IncludeWatchLater,
            FavoriteFolderIds: ids,
            MaxVideosToScan: Math.Max(0, MaxVideosToScan),
            EnableCoverOcr: EnableCoverOcr);
    }
}

/// <summary>
/// Built-in locked preset catalog, user preset CRUD, dirty detection, and Vault merge helpers
/// for <see cref="BilibiliCandidatePreferences"/>.
/// </summary>
internal static class BilibiliCandidatePresetCatalog
{
    internal const int MaxCustomPresets = 50;
    internal const string BuiltInBalancedId = "builtin:balanced";
    internal const string BuiltInQualitySceneId = "builtin:quality-scene";
    internal const string BuiltInUhd4KVideoId = "builtin:uhd-4k-video";
    internal const string BuiltInCompactStorageId = "builtin:compact-storage";

    private static readonly JsonSerializerOptions MergeJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static bool IsBuiltInId(string? id) => id is BuiltInBalancedId or BuiltInQualitySceneId or BuiltInUhd4KVideoId or BuiltInCompactStorageId;

    public static CandidatePolicyPreset? TryMapBuiltInPreset(string? id) => id switch
    {
        BuiltInBalancedId => CandidatePolicyPreset.Balanced,
        BuiltInQualitySceneId => CandidatePolicyPreset.QualityScene,
        BuiltInUhd4KVideoId => CandidatePolicyPreset.Uhd4KVideo,
        BuiltInCompactStorageId => CandidatePolicyPreset.CompactStorage,
        _ => null
    };

    public static string GetBuiltInId(CandidatePolicyPreset preset) => preset switch
    {
        CandidatePolicyPreset.Balanced => BuiltInBalancedId,
        CandidatePolicyPreset.QualityScene => BuiltInQualitySceneId,
        CandidatePolicyPreset.Uhd4KVideo => BuiltInUhd4KVideoId,
        CandidatePolicyPreset.CompactStorage => BuiltInCompactStorageId,
        _ => ""
    };

    public static IReadOnlyList<PresetBarItem> ToPresetBarItems(BilibiliCandidatePreferences preferences)
    {
        var list = new List<PresetBarItem>(4 + (preferences.CustomPresets?.Length ?? 0))
        {
            new(BuiltInBalancedId, UiText.Get("均衡默认"), IsLocked: true),
            new(BuiltInQualitySceneId, UiText.Get("优先高质量场景"), IsLocked: true),
            new(BuiltInUhd4KVideoId, UiText.Get("高画质 4K 视频"), IsLocked: true),
            new(BuiltInCompactStorageId, UiText.Get("轻量省盘"), IsLocked: true)
        };

        foreach (var custom in preferences.EffectiveCustomPresets)
            list.Add(new PresetBarItem(custom.Id, custom.Name, IsLocked: false));

        return list;
    }

    public static (string? ActiveId, bool IsDirty) ResolveActiveState(
        BilibiliCandidatePreferences preferences,
        BilibiliHarvestBucket bucket)
    {
        var policy = preferences.GetPolicyForBucket(bucket);
        if (!string.IsNullOrWhiteSpace(preferences.ActivePresetId))
        {
            if (TryMapBuiltInPreset(preferences.ActivePresetId) is { } builtIn)
            {
                bool matches = policy.DetectPreset(bucket) == builtIn;
                return (preferences.ActivePresetId, !matches);
            }

            var user = preferences.EffectiveCustomPresets
                .FirstOrDefault(p => string.Equals(p.Id, preferences.ActivePresetId, StringComparison.OrdinalIgnoreCase));
            if (user is not null)
            {
                bool dirty = !user.Policy.Normalize().EqualsValue(policy)
                    || user.AutoCleanupOnSelect != preferences.AutoCleanupOnSelect
                    || user.DisplayLimit != BilibiliCandidatePreferences.NormalizeDisplayLimit(preferences.DisplayLimit)
                    || user.LinkTabs != preferences.LinkTabs;
                return (user.Id, dirty);
            }
        }

        var detected = policy.DetectPreset(bucket);
        return detected == CandidatePolicyPreset.Custom
            ? (null, false)
            : (GetBuiltInId(detected), false);
    }

    public static BilibiliCandidatePreferences ApplyPresetById(
        BilibiliCandidatePreferences preferences,
        string presetId,
        BilibiliHarvestBucket bucket)
    {
        if (TryMapBuiltInPreset(presetId) is { } builtIn)
        {
            var currentPolicy = preferences.GetPolicyForBucket(bucket);
            var applied = currentPolicy.ApplyPreset(builtIn, bucket);
            return preferences.WithUpdatedPolicy(bucket, applied) with { ActivePresetId = presetId };
        }

        var user = preferences.EffectiveCustomPresets
            .FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (user is null) return preferences;

        var next = preferences with
        {
            AutoCleanupOnSelect = user.AutoCleanupOnSelect,
            DisplayLimit = BilibiliCandidatePreferences.NormalizeDisplayLimit(user.DisplayLimit),
            LinkTabs = user.LinkTabs,
            ActivePresetId = user.Id
        };
        return next.WithUpdatedPolicy(bucket, user.Policy);
    }

    public static BilibiliCandidatePreferences UpsertUserPreset(
        BilibiliCandidatePreferences preferences,
        string rawName,
        BilibiliHarvestBucket bucket,
        DateTimeOffset nowUtc,
        out BilibiliCandidateUserPreset created)
    {
        string name = PresetBarState.NormalizeName(rawName);
        if (name.Length == 0)
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        var policy = preferences.GetPolicyForBucket(bucket).Normalize();
        var list = preferences.EffectiveCustomPresets.ToList();
        int idx = list.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        string id = idx >= 0 ? list[idx].Id : Guid.NewGuid().ToString("N");
        created = new BilibiliCandidateUserPreset(
            Id: id,
            Name: name,
            Policy: policy,
            AutoCleanupOnSelect: preferences.AutoCleanupOnSelect,
            DisplayLimit: BilibiliCandidatePreferences.NormalizeDisplayLimit(preferences.DisplayLimit),
            LinkTabs: preferences.LinkTabs,
            UpdatedUtc: nowUtc);

        if (idx >= 0) list[idx] = created;
        else list.Insert(0, created);

        if (list.Count > MaxCustomPresets)
            list.RemoveRange(MaxCustomPresets, list.Count - MaxCustomPresets);

        return (preferences with
        {
            CustomPresets = list.ToArray(),
            ActivePresetId = created.Id
        }).Normalize();
    }

    public static BilibiliCandidatePreferences OverwriteUserPreset(
        BilibiliCandidatePreferences preferences,
        string presetId,
        BilibiliHarvestBucket bucket,
        DateTimeOffset nowUtc)
    {
        if (IsBuiltInId(presetId))
            throw new InvalidOperationException(UiText.Get("内置预设无法修改，请使用另存为。"));

        var list = preferences.EffectiveCustomPresets.ToList();
        int idx = list.FindIndex(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return preferences;

        var existing = list[idx];
        list[idx] = existing with
        {
            Policy = preferences.GetPolicyForBucket(bucket).Normalize(),
            AutoCleanupOnSelect = preferences.AutoCleanupOnSelect,
            DisplayLimit = BilibiliCandidatePreferences.NormalizeDisplayLimit(preferences.DisplayLimit),
            LinkTabs = preferences.LinkTabs,
            UpdatedUtc = nowUtc
        };

        return (preferences with
        {
            CustomPresets = list.ToArray(),
            ActivePresetId = existing.Id
        }).Normalize();
    }

    public static BilibiliCandidatePreferences RenameUserPreset(
        BilibiliCandidatePreferences preferences,
        string presetId,
        string rawNewName,
        DateTimeOffset nowUtc)
    {
        if (IsBuiltInId(presetId))
            throw new InvalidOperationException(UiText.Get("内置预设无法重命名。"));

        string name = PresetBarState.NormalizeName(rawNewName);
        if (name.Length == 0)
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        var list = preferences.EffectiveCustomPresets.ToList();
        int idx = list.FindIndex(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return preferences;

        if (list.Where((_, i) => i != idx).Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(UiText.Get("已存在同名预设。"));

        list[idx] = list[idx] with { Name = name, UpdatedUtc = nowUtc };
        return (preferences with { CustomPresets = list.ToArray() }).Normalize();
    }

    public static BilibiliCandidatePreferences DeleteUserPreset(
        BilibiliCandidatePreferences preferences,
        string presetId)
    {
        if (IsBuiltInId(presetId)) return preferences;

        var list = preferences.EffectiveCustomPresets
            .Where(p => !string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string? nextActive = string.Equals(preferences.ActivePresetId, presetId, StringComparison.OrdinalIgnoreCase)
            ? null
            : preferences.ActivePresetId;

        return (preferences with
        {
            CustomPresets = list.Length > 0 ? list : null,
            ActivePresetId = nextActive
        }).Normalize();
    }

    public static BilibiliCandidateUserPreset[] NormalizeCustomPresets(BilibiliCandidateUserPreset[]? raw)
    {
        if (raw is not { Length: > 0 }) return [];
        var result = new List<BilibiliCandidateUserPreset>(Math.Min(raw.Length, MaxCustomPresets));
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            if (item is null || item.Policy is null) continue;
            string name = PresetBarState.NormalizeName(item.Name);
            if (name.Length == 0 || !seenNames.Add(name)) continue;
            string id = string.IsNullOrWhiteSpace(item.Id) || IsBuiltInId(item.Id)
                ? Guid.NewGuid().ToString("N")
                : item.Id.Trim();
            if (!seenIds.Add(id)) continue;
            result.Add(item with
            {
                Id = id,
                Name = name,
                Policy = item.Policy.Normalize(),
                DisplayLimit = BilibiliCandidatePreferences.NormalizeDisplayLimit(item.DisplayLimit)
            });
            if (result.Count >= MaxCustomPresets) break;
        }
        return result.ToArray();
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    public static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize<BilibiliCandidatePreferences>(StripUtf8Bom(localBytes), MergeJsonOptions)?.Normalize();
        var imported = JsonSerializer.Deserialize<BilibiliCandidatePreferences>(StripUtf8Bom(importedBytes), MergeJsonOptions)?.Normalize();
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var byId = new Dictionary<string, BilibiliCandidateUserPreset>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in local.EffectiveCustomPresets)
        {
            byId[preset.Id] = preset;
            byName[preset.Name] = preset.Id;
        }

        foreach (var imp in imported.EffectiveCustomPresets)
        {
            if (byId.TryGetValue(imp.Id, out var existingById))
            {
                if (imp.UpdatedUtc > existingById.UpdatedUtc)
                    byId[imp.Id] = imp;
            }
            else if (byName.TryGetValue(imp.Name, out string? existingId)
                && byId.TryGetValue(existingId, out var existingByName))
            {
                if (imp.UpdatedUtc > existingByName.UpdatedUtc)
                    byId[existingId] = imp with { Id = existingId };
            }
            else
            {
                byId[imp.Id] = imp;
                byName[imp.Name] = imp.Id;
            }
        }

        var mergedCustom = byId.Values
            .OrderByDescending(static p => p.UpdatedUtc)
            .Take(MaxCustomPresets)
            .ToArray();

        var merged = (local with
        {
            CustomPresets = mergedCustom.Length > 0 ? mergedCustom : null,
            LastScanOptions = local.LastScanOptions ?? imported.LastScanOptions
        }).Normalize();

        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(merged, MergeJsonOptions));
    }
}
