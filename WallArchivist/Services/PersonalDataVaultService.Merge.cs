using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallArchivist.Classification;

namespace WallArchivist.Services;

public sealed partial class PersonalDataVaultService
{
    private static byte[] MergeSinglePayloadFile(string relativePath, byte[] localBytes, byte[] importedBytes)
    {
        string key = NormalizeRelativePath(relativePath).ToLowerInvariant();
        try
        {
            return key switch
            {
                "usage-stats.json" => MergeUsageStats(localBytes, importedBytes),
                "wallpaper-theme-overrides.json" => MergeThemeOverrides(localBytes, importedBytes),
                "theme-presets.json" => ThemePresetStore.MergeJsonBytes(localBytes, importedBytes),
                "wallpaper-sets.json" => MergeWallpaperSets(localBytes, importedBytes),
                PinnedItemsStore.FileName => PinnedItemsStore.MergeJsonBytes(localBytes, importedBytes),
                "saved-views.json" => MergeSavedViewsFile(localBytes, importedBytes),
                "classification.directory.json" => MergeDirectorySettings(localBytes, importedBytes),
                "classification.rules.json" => MergeClassificationRules(localBytes, importedBytes),
                "classification.manual.json" or "classification.overrides.json" => MergeTagOverrides(localBytes, importedBytes),
                "wallpaper-config.json" => MergeWallpaperConfig(localBytes, importedBytes),
                "wallpaper-fx.json" => WallpaperFxStore.MergeJsonBytes(localBytes, importedBytes),
                "favorites.json" or "groups.json" or "playlists.json" => MergeStringArrayJson(localBytes, importedBytes),
                "playlist_contents.json" => MergePlaylistContentsJson(localBytes, importedBytes),
                "classification.workshop.json" => MergeWorkshopCacheJson(localBytes, importedBytes),
                "visual-style-index.json" => VisualStyleIndex.MergeJsonBytes(localBytes, importedBytes),
                VisualObjectIndex.FileName => VisualObjectIndex.MergeJsonBytes(localBytes, importedBytes),
                "metadata.json" => MergeMetadataJson(localBytes, importedBytes),
                "categories.json" or "classification.history.json" =>
                    MergeJsonObjectUnion(localBytes, importedBytes),
                "appearance.json" => MergeAppearanceJson(localBytes, importedBytes),
                "session-state.json" => MergeSessionStateJson(localBytes, importedBytes),
                "tour.state.json" => MergeTourStateJson(localBytes, importedBytes),
                "bilibili-harvest-history.json" => MergeBilibiliHarvestHistoryJson(localBytes, importedBytes),
                BilibiliCandidatePreferencesStore.FileName => BilibiliCandidatePresetCatalog.MergeJsonBytes(localBytes, importedBytes),
                WorkshopFilterPresetsStore.FileName => WorkshopFilterPresetsStore.MergeJsonBytes(localBytes, importedBytes),
                WallpaperNamingPresetsStore.FileName => WallpaperNamingPresetsStore.MergeJsonBytes(localBytes, importedBytes),
                WallpaperHdExportPreferencesStore.FileName => WallpaperHdExportPreferencesStore.MergeJsonBytes(localBytes, importedBytes),
                "random-deck-history.json" => MergeRandomDeckHistoryJson(localBytes, importedBytes),
                "language.txt" => MergeLanguagePreferenceText(localBytes, importedBytes),
                _ => localBytes.Length > 0 ? localBytes : importedBytes
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            Debug.WriteLine($"Smart merge fallback for {relativePath}: {ex.Message}");
            return localBytes.Length > 0 ? localBytes : importedBytes;
        }
    }

    private static byte[] MergeUsageStats(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, AppStoresJsonContext.WebIndented.PersistedUsageState) ?? new();
        var imported = JsonSerializer.Deserialize(importedBytes, AppStoresJsonContext.WebIndented.PersistedUsageState) ?? new();
        var merged = WallpaperUsageTracker.MergePersistedStates(local, imported);
        return JsonSerializer.SerializeToUtf8Bytes(merged, AppStoresJsonContext.WebIndented.PersistedUsageState);
    }

    private static byte[] MergeThemeOverrides(byte[] localBytes, byte[] importedBytes)
    {
        var localRaw = JsonSerializer.Deserialize(localBytes, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride) ?? [];
        var importedRaw = JsonSerializer.Deserialize(importedBytes, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride) ?? [];
        var merged = WallpaperThemeOverrideStore.NormalizeMap(localRaw);
        var imported = WallpaperThemeOverrideStore.NormalizeMap(importedRaw);

        foreach (var (key, impVal) in imported)
        {
            if (!merged.TryGetValue(key, out var locVal))
            {
                merged[key] = impVal;
            }
            else if (impVal.UpdatedUtc > locVal.UpdatedUtc)
            {
                merged[key] = impVal;
            }
        }
        return JsonSerializer.SerializeToUtf8Bytes(merged, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride);
    }

    private static byte[] MergeWallpaperSets(byte[] localBytes, byte[] importedBytes) =>
        WallpaperSetStore.MergeDocumentsJson(localBytes, importedBytes);

    private static byte[] MergeSavedViewsFile(byte[] localBytes, byte[] importedBytes)
    {
        var localViews = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.SavedGalleryViewArray);
        var impViews = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.SavedGalleryViewArray);
        if (localViews is not null && impViews is not null)
        {
            var merged = SavedGalleryView.Normalize(localViews.Concat(impViews));
            return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.SavedGalleryViewArray);
        }
        return localBytes;
    }

    private static byte[] MergeDirectorySettings(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.ClassificationDirectorySettings);
        var imported = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.ClassificationDirectorySettings);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var normLocal = ClassificationStore.NormalizeDirectorySettings(local);
        var normImp = ClassificationStore.NormalizeDirectorySettings(imported);

        var groupings = new Dictionary<int, FacetKind>(normLocal.Groupings ?? []);
        foreach (var (depth, kind) in normImp.Groupings ?? [])
            groupings.TryAdd(depth, kind);

        var hidden = (normLocal.HiddenFolders ?? [])
            .Concat(normImp.HiddenFolders ?? [])
            .DistinctBy(h => h.Key)
            .ToArray();

        var covers = (normLocal.Covers ?? [])
            .Concat(normImp.Covers ?? [])
            .GroupBy(c => string.Join('|', c.Path.Select(k => $"{(int)k.Kind}:{k.Id}")), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToArray();

        var savedViews = SavedGalleryView.Normalize((normLocal.SavedViews ?? []).Concat(normImp.SavedViews ?? []));
        var shortcut = normLocal.SceneryShortcut ?? normImp.SceneryShortcut;

        var merged = normLocal with
        {
            Groupings = groupings,
            HiddenFolders = hidden,
            Covers = covers,
            SceneryShortcut = shortcut,
            SavedViews = savedViews
        };
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.ClassificationDirectorySettings);
    }

    private static byte[] MergeClassificationRules(byte[] localBytes, byte[] importedBytes)
    {
        string localText = Encoding.UTF8.GetString(localBytes);
        string importedText = Encoding.UTF8.GetString(importedBytes);
        var localRules = ClassificationRules.Parse(localText);
        var (merged, _) = localRules.MergeWithPatch(importedText);
        return Encoding.UTF8.GetBytes(merged.ToJson());
    }

    private static byte[] MergeTagOverrides(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides);
        var imported = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var merged = new Dictionary<string, WallpaperTagOverrides>(local, StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, impVal) in imported)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || impVal is null) continue;
            if (!merged.TryGetValue(rawKey, out var locVal) || locVal is null)
            {
                merged[rawKey] = impVal;
                continue;
            }
            var added = (locVal.Added ?? []).Concat(impVal.Added ?? []).DistinctBy(t => t.Key).ToArray();
            var addedKeys = added.Select(t => t.Key).ToHashSet();
            var removed = (locVal.Removed ?? []).Concat(impVal.Removed ?? [])
                .Where(k => !addedKeys.Contains(k))
                .Distinct()
                .ToArray();
            merged[rawKey] = new WallpaperTagOverrides(added, removed);
        }
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides);
    }

    private static byte[] MergeWallpaperConfig(byte[] localBytes, byte[] importedBytes)
    {
        var localNode = JsonNode.Parse(localBytes) as JsonObject;
        var impNode = JsonNode.Parse(importedBytes) as JsonObject;
        if (localNode is null) return importedBytes;
        if (impNode is null) return localBytes;

        if (TryGetObjectProperty(impNode, "PresetsByWallpaper", out var impPresets, out string presetsKeyName) && impPresets is not null)
        {
            if (!TryGetObjectProperty(localNode, "PresetsByWallpaper", out var locPresets, out _) || locPresets is null)
            {
                localNode[presetsKeyName] = impPresets.DeepClone();
            }
            else
            {
                foreach (var (wpKey, impListNode) in impPresets)
                {
                    if (impListNode is not JsonArray impList) continue;
                    string? matchedLocWpKey = locPresets.Select(kv => kv.Key)
                        .FirstOrDefault(k => StringComparer.OrdinalIgnoreCase.Equals(k, wpKey));
                    if (matchedLocWpKey is null || locPresets[matchedLocWpKey] is not JsonArray locList)
                    {
                        locPresets[wpKey] = impList.DeepClone();
                        continue;
                    }
                    var existingByName = new Dictionary<string, (int Index, DateTimeOffset UpdatedAt)>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < locList.Count; i++)
                    {
                        if (locList[i] is JsonObject obj && TryGetStringProperty(obj, "Name") is { Length: > 0 } name)
                        {
                            DateTimeOffset updated = TryReadTimestamp(TryGetPropertyNode(obj, "UpdatedAt"));
                            existingByName[name] = (i, updated);
                        }
                    }
                    foreach (var item in impList)
                    {
                        if (item is not JsonObject obj || TryGetStringProperty(obj, "Name") is not { Length: > 0 } name) continue;
                        DateTimeOffset impUpdated = TryReadTimestamp(TryGetPropertyNode(obj, "UpdatedAt"));
                        if (existingByName.TryGetValue(name, out var existing))
                        {
                            if (impUpdated > existing.UpdatedAt)
                                locList[existing.Index] = obj.DeepClone();
                        }
                        else
                        {
                            existingByName[name] = (locList.Count, impUpdated);
                            locList.Add(obj.DeepClone());
                        }
                    }
                }
            }
        }

        if (TryGetObjectProperty(impNode, "CachedValues", out var impCached, out string cachedKeyName) && impCached is not null)
        {
            if (!TryGetObjectProperty(localNode, "CachedValues", out var locCached, out _) || locCached is null)
            {
                localNode[cachedKeyName] = impCached.DeepClone();
            }
            else
            {
                foreach (var (k, v) in impCached)
                {
                    bool exists = locCached.Any(kv => StringComparer.OrdinalIgnoreCase.Equals(kv.Key, k));
                    if (!exists && v is not null)
                        locCached[k] = v.DeepClone();
                }
            }
        }

        if (TryGetArrayProperty(impNode, "FilterRecipes", out var impRecipes, out string recipesKeyName) && impRecipes is not null)
        {
            if (!TryGetArrayProperty(localNode, "FilterRecipes", out var locRecipes, out _) || locRecipes is null)
            {
                localNode[recipesKeyName] = impRecipes.DeepClone();
            }
            else
            {
                static DateTimeOffset ReadRecipeUpdatedUtc(JsonObject obj)
                {
                    var updated = TryReadTimestamp(TryGetPropertyNode(obj, "UpdatedUtc"));
                    return updated != DateTimeOffset.MinValue
                        ? updated
                        : TryReadTimestamp(TryGetPropertyNode(obj, "CreatedUtc"));
                }

                var byId = new Dictionary<string, (int Index, DateTimeOffset UpdatedUtc)>(StringComparer.OrdinalIgnoreCase);
                var byName = new Dictionary<string, (int Index, DateTimeOffset UpdatedUtc)>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < locRecipes.Count; i++)
                {
                    if (locRecipes[i] is not JsonObject obj) continue;
                    DateTimeOffset updated = ReadRecipeUpdatedUtc(obj);
                    string? id = TryGetStringProperty(obj, "Id")?.Trim();
                    string? name = TryGetStringProperty(obj, "Name")?.Trim();
                    if (!string.IsNullOrEmpty(id)) byId[id] = (i, updated);
                    if (!string.IsNullOrEmpty(name)) byName[name] = (i, updated);
                }

                foreach (var item in impRecipes)
                {
                    if (item is not JsonObject obj) continue;
                    string? id = TryGetStringProperty(obj, "Id")?.Trim();
                    string? name = TryGetStringProperty(obj, "Name")?.Trim();
                    if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(name)) continue;

                    DateTimeOffset impUpdated = ReadRecipeUpdatedUtc(obj);
                    (int Index, DateTimeOffset UpdatedUtc) existing = default;
                    bool matched = (!string.IsNullOrEmpty(id) && byId.TryGetValue(id, out existing))
                        || (!string.IsNullOrEmpty(name) && byName.TryGetValue(name, out existing));

                    if (matched)
                    {
                        if (impUpdated > existing.UpdatedUtc)
                        {
                            locRecipes[existing.Index] = obj.DeepClone();
                            if (!string.IsNullOrEmpty(id)) byId[id] = (existing.Index, impUpdated);
                            if (!string.IsNullOrEmpty(name)) byName[name] = (existing.Index, impUpdated);
                        }
                    }
                    else
                    {
                        int idx = locRecipes.Count;
                        locRecipes.Add(obj.DeepClone());
                        if (!string.IsNullOrEmpty(id)) byId[id] = (idx, impUpdated);
                        if (!string.IsNullOrEmpty(name)) byName[name] = (idx, impUpdated);
                    }
                }
            }
        }

        return Encoding.UTF8.GetBytes(localNode.ToJsonString(ClassificationRules.JsonOptions));
    }

    private static bool TryGetArrayProperty(JsonObject parent, string targetName, out JsonArray? value, out string actualKey)
    {
        foreach (var kv in parent)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key, targetName))
            {
                actualKey = kv.Key;
                value = kv.Value as JsonArray;
                return value is not null;
            }
        }
        actualKey = targetName;
        value = null;
        return false;
    }

    private static bool TryGetObjectProperty(JsonObject parent, string targetName, out JsonObject? value, out string actualKey)
    {
        foreach (var kv in parent)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key, targetName))
            {
                actualKey = kv.Key;
                value = kv.Value as JsonObject;
                return value is not null;
            }
        }
        actualKey = targetName;
        value = null;
        return false;
    }

    private static JsonNode? TryGetPropertyNode(JsonObject parent, string targetName)
    {
        foreach (var kv in parent)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key, targetName))
                return kv.Value;
        }
        return null;
    }

    private static string? TryGetStringProperty(JsonObject parent, string targetName)
    {
        var node = TryGetPropertyNode(parent, targetName);
        if (node is null) return null;
        try { return node.GetValue<string>(); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException) { return null; }
    }

    private static byte[] MergePlaylistContentsJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonNode.Parse(localBytes) as JsonObject;
        var imported = JsonNode.Parse(importedBytes) as JsonObject;
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        foreach (var (playlistName, impNode) in imported)
        {
            if (string.IsNullOrWhiteSpace(playlistName) || impNode is not JsonArray impItems)
                continue;

            string? existingKey = local.Select(kv => kv.Key)
                .FirstOrDefault(k => StringComparer.OrdinalIgnoreCase.Equals(k, playlistName));

            if (existingKey is null || local[existingKey] is not JsonArray locItems)
            {
                local[playlistName] = impItems.DeepClone();
                continue;
            }

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in locItems)
            {
                if (TryGetPlaylistEntryCanonicalKey(item) is { Length: > 0 } k)
                    seenKeys.Add(k);
            }

            foreach (var item in impItems)
            {
                if (item is null) continue;
                string? k = TryGetPlaylistEntryCanonicalKey(item);
                if (k is null || seenKeys.Add(k))
                    locItems.Add(item.DeepClone());
            }
        }

        return Encoding.UTF8.GetBytes(local.ToJsonString(AppStoresDefaultJsonContext.Indented.Options));
    }

    private static string? TryGetPlaylistEntryCanonicalKey(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        string? workshopId = TryGetStringProperty(obj, "WorkshopId");
        if (!string.IsNullOrWhiteSpace(workshopId))
            return WallpaperUsageKey.Normalize($"workshop:{workshopId.Trim()}") ?? $"workshop:{workshopId.Trim()}";

        string? projectPath = TryGetStringProperty(obj, "ProjectJsonPath");
        if (!string.IsNullOrWhiteSpace(projectPath))
            return WallpaperUsageKey.Normalize(projectPath) ?? projectPath.Trim();

        string? title = TryGetStringProperty(obj, "Title");
        return string.IsNullOrWhiteSpace(title) ? null : title.Trim();
    }

    private static byte[] MergeWorkshopCacheJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.WorkshopCache);
        var imported = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.WorkshopCache);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var mergedItems = new Dictionary<string, WorkshopItemMetadata>(local.Items ?? [], StringComparer.Ordinal);
        foreach (var (id, impMeta) in imported.Items ?? [])
        {
            if (string.IsNullOrWhiteSpace(id) || impMeta is null) continue;
            if (!mergedItems.TryGetValue(id, out var locMeta) || locMeta is null || impMeta.CheckedAt > locMeta.CheckedAt)
                mergedItems[id] = impMeta;
        }

        var mergedNames = new Dictionary<string, string>(local.Names ?? [], StringComparer.Ordinal);
        foreach (var (authorId, name) in imported.Names ?? [])
        {
            if (string.IsNullOrWhiteSpace(authorId) || string.IsNullOrWhiteSpace(name)) continue;
            if (!mergedNames.TryGetValue(authorId, out var existing) || string.IsNullOrWhiteSpace(existing))
                mergedNames[authorId] = name;
        }

        var merged = new WorkshopCache { Items = mergedItems, Names = mergedNames };
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.WorkshopCache);
    }

    private static byte[] MergeStringArrayJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.ListString) ?? [];
        var imported = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.ListString) ?? [];
        var merged = local.Concat(imported)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.ListString);
    }

    private static byte[] MergeJsonObjectUnion(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonNode.Parse(localBytes) as JsonObject;
        var imported = JsonNode.Parse(importedBytes) as JsonObject;
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        foreach (var (k, v) in imported)
        {
            if (v is null) continue;
            if (!local.ContainsKey(k) || local[k] is null)
                local[k] = v.DeepClone();
        }
        return Encoding.UTF8.GetBytes(local.ToJsonString(ClassificationRules.JsonOptions));
    }

    private static byte[] MergeMetadataJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonNode.Parse(StripUtf8Bom(localBytes)) as JsonObject;
        var imported = JsonNode.Parse(StripUtf8Bom(importedBytes)) as JsonObject;
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        foreach (var (impKey, impNode) in imported)
        {
            if (impNode is null) continue;
            string? existingKey = local.Select(kv => kv.Key)
                .FirstOrDefault(k => StringComparer.OrdinalIgnoreCase.Equals(k, impKey));

            if (existingKey is null || local[existingKey] is null)
            {
                local[impKey] = impNode.DeepClone();
                continue;
            }

            if (local[existingKey] is not JsonObject locObj || impNode is not JsonObject impObj)
                continue;

            MergeMetadataEntryFields(locObj, impObj);
        }

        return Encoding.UTF8.GetBytes(local.ToJsonString(ClassificationRules.JsonOptions));
    }

    private static void MergeMetadataEntryFields(JsonObject local, JsonObject imported)
    {
        static bool TryFindProp(JsonObject obj, string targetName, out string? actualKey, out JsonNode? value)
        {
            foreach (var kv in obj)
            {
                if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key, targetName))
                {
                    actualKey = kv.Key;
                    value = kv.Value;
                    return true;
                }
            }
            actualKey = null;
            value = null;
            return false;
        }

        static string? ReadString(JsonNode? node)
        {
            if (node is not JsonValue val) return null;
            return val.TryGetValue<string>(out var s) ? s : null;
        }

        static bool HasEffectiveRefinedRating(JsonObject obj, out string? ratingText)
        {
            ratingText = null;
            if (TryFindProp(obj, "RefinedRating", out _, out var rNode) && rNode is not null)
            {
                string? s = ReadString(rNode);
                if (!string.IsNullOrWhiteSpace(s) && !string.Equals(s, "Unknown", StringComparison.OrdinalIgnoreCase))
                {
                    ratingText = s;
                    return true;
                }
                if (rNode is JsonValue rv && rv.TryGetValue<int>(out int num) && num > 0 && Enum.IsDefined((ArchiveRating)num))
                {
                    ratingText = ((ArchiveRating)num).ToString();
                    return true;
                }
            }
            return false;
        }

        static bool IsTrueBool(JsonObject obj, string propName) =>
            TryFindProp(obj, propName, out _, out var bNode)
            && bNode is JsonValue bv
            && bv.TryGetValue<bool>(out bool b)
            && b;

        bool locHasRefined = HasEffectiveRefinedRating(local, out string? locRatingText);
        bool locLegacyR18 = IsTrueBool(local, "IsR18");
        bool impHasRefined = HasEffectiveRefinedRating(imported, out string? impRatingText);
        bool impLegacyR18 = IsTrueBool(imported, "IsR18");

        if (!locHasRefined && !locLegacyR18)
        {
            if (impHasRefined && TryFindProp(imported, "RefinedRating", out var impRatingKey, out var impRatingNode) && impRatingNode is not null)
            {
                TryFindProp(local, "RefinedRating", out var locRatingKey, out _);
                local[locRatingKey ?? impRatingKey!] = impRatingNode.DeepClone();
                if (TryFindProp(imported, "RatingSource", out var impSrcKey, out var impSrcNode) && impSrcNode is not null)
                {
                    TryFindProp(local, "RatingSource", out var locSrcKey, out _);
                    local[locSrcKey ?? impSrcKey!] = impSrcNode.DeepClone();
                }
                if (TryFindProp(local, "IsR18", out var locIsR18Key, out _) && locIsR18Key is not null)
                    local[locIsR18Key] = false;
            }
            else if (impLegacyR18 && TryFindProp(imported, "IsR18", out var impIsR18Key, out _))
            {
                TryFindProp(local, "IsR18", out var locIsR18Key, out _);
                local[locIsR18Key ?? impIsR18Key!] = true;
            }
        }
        else if (locHasRefined && impHasRefined
            && string.Equals(locRatingText, impRatingText, StringComparison.OrdinalIgnoreCase)
            && (!TryFindProp(local, "RatingSource", out var locSrcKey2, out var locSrcVal2) || locSrcVal2 is null)
            && TryFindProp(imported, "RatingSource", out var impSrcKey2, out var impSrcVal2) && impSrcVal2 is not null)
        {
            local[locSrcKey2 ?? impSrcKey2!] = impSrcVal2.DeepClone();
        }

        // Preserve local Alias / explicit empty DisplayNameOverride (which intentionally restores original title).
        bool locHasAlias = TryFindProp(local, "Alias", out _, out var locAliasNode)
            && !string.IsNullOrWhiteSpace(ReadString(locAliasNode));
        bool locHasOverride = TryFindProp(local, "DisplayNameOverride", out _, out var locOvrNode)
            && locOvrNode is not null;
        if (!locHasAlias && !locHasOverride)
        {
            if (TryFindProp(imported, "Alias", out var impAliasKey, out var impAliasNode)
                && !string.IsNullOrWhiteSpace(ReadString(impAliasNode)))
            {
                TryFindProp(local, "Alias", out var locAliasKey, out _);
                local[locAliasKey ?? impAliasKey!] = impAliasNode!.DeepClone();
            }
            if (TryFindProp(imported, "DisplayNameOverride", out var impOvrKey, out var impOvrNode)
                && impOvrNode is not null)
            {
                TryFindProp(local, "DisplayNameOverride", out var locOvrKey, out _);
                local[locOvrKey ?? impOvrKey!] = impOvrNode.DeepClone();
            }
        }

        bool locHasGroups = TryFindProp(local, "Groups", out var locGroupsKey, out var locGroupsNode)
            && locGroupsNode is JsonArray { Count: > 0 };
        if (!locHasGroups
            && TryFindProp(imported, "Groups", out var impGroupsKey, out var impGroupsNode)
            && impGroupsNode is JsonArray { Count: > 0 })
        {
            local[locGroupsKey ?? impGroupsKey!] = impGroupsNode.DeepClone();
        }

        foreach (var (impField, impFieldVal) in imported)
        {
            if (impFieldVal is null) continue;
            if (StringComparer.OrdinalIgnoreCase.Equals(impField, "RefinedRating")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "RatingSource")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "IsR18")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "Alias")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "DisplayNameOverride")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "Groups"))
                continue;

            if (!TryFindProp(local, impField, out var existingFieldKey, out var existingFieldVal) || existingFieldVal is null)
                local[existingFieldKey ?? impField] = impFieldVal.DeepClone();
        }
    }

    private static byte[] MergeAppearanceJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, AppStoresJsonContext.WebIndented.AppearanceSettings)?.Normalize();
        var imported = JsonSerializer.Deserialize(importedBytes, AppStoresJsonContext.WebIndented.AppearanceSettings)?.Normalize();
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        // Preserve local visual preferences while adopting non-empty backup sync folder if local has none.
        var merged = local with
        {
            ExtraBackupFolder = string.IsNullOrWhiteSpace(local.ExtraBackupFolder) ? imported.ExtraBackupFolder : local.ExtraBackupFolder,
            UiSoundCustomFolder = string.IsNullOrWhiteSpace(local.UiSoundCustomFolder) ? imported.UiSoundCustomFolder : local.UiSoundCustomFolder
        };
        return JsonSerializer.SerializeToUtf8Bytes(merged.Normalize(), AppStoresJsonContext.WebIndented.AppearanceSettings);
    }

    private static byte[] MergeSessionStateJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, AppStoresJsonContext.WebIndented.SessionState);
        if (local is { SchemaVersion: SessionState.CurrentSchemaVersion })
            return localBytes;
        var imported = JsonSerializer.Deserialize(importedBytes, AppStoresJsonContext.WebIndented.SessionState);
        if (imported is { SchemaVersion: SessionState.CurrentSchemaVersion })
            return JsonSerializer.SerializeToUtf8Bytes(imported.Normalize(), AppStoresJsonContext.WebIndented.SessionState);
        return localBytes.Length > 0 ? localBytes : importedBytes;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    private static byte[] MergeTourStateJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(StripUtf8Bom(localBytes), ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
        var imported = JsonSerializer.Deserialize(StripUtf8Bom(importedBytes), ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var mergedSeen = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (local.SeenTours is not null)
        {
            foreach (var (id, seenAt) in local.SeenTours)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    mergedSeen[id.Trim()] = seenAt;
            }
        }
        if (imported.SeenTours is not null)
        {
            foreach (var (id, seenAt) in imported.SeenTours)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                string key = id.Trim();
                if (!mergedSeen.TryGetValue(key, out var existing) || seenAt > existing)
                    mergedSeen[key] = seenAt;
            }
        }

        var merged = new InteractiveTourStateRecord(InteractiveTourState.CurrentVersion, mergedSeen);
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
    }

    internal sealed record BilibiliHarvestHistoryPayload(int Version, List<BilibiliCleanupHistoryEntry>? Entries);

    private static byte[] MergeBilibiliHarvestHistoryJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(StripUtf8Bom(localBytes), AppStoresJsonContext.WebIndented.BilibiliHarvestHistoryPayload);
        var imported = JsonSerializer.Deserialize(StripUtf8Bom(importedBytes), AppStoresJsonContext.WebIndented.BilibiliHarvestHistoryPayload);
        if (local?.Entries is null) return importedBytes;
        if (imported?.Entries is null) return localBytes;

        var dedup = new Dictionary<string, BilibiliCleanupHistoryEntry>(StringComparer.OrdinalIgnoreCase);
        void AddRange(IEnumerable<BilibiliCleanupHistoryEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (entry is null) continue;
                string key = $"{entry.Bvid}|{entry.SourceKind}|{entry.FavoriteMediaId?.ToString(CultureInfo.InvariantCulture) ?? ""}|{entry.TimestampUtc.ToUnixTimeSeconds()}|{entry.Action}";
                dedup.TryAdd(key, entry);
            }
        }

        AddRange(local.Entries);
        AddRange(imported.Entries);

        var mergedList = dedup.Values
            .OrderByDescending(e => e.TimestampUtc)
            .Take(2000)
            .ToList();
        var payload = new BilibiliHarvestHistoryPayload(Version: 1, Entries: mergedList);
        return JsonSerializer.SerializeToUtf8Bytes(payload, AppStoresJsonContext.WebIndented.BilibiliHarvestHistoryPayload);
    }

    internal sealed class RandomDeckHistoryPayload
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, WallpaperUsageEntry>? Entries { get; set; }
    }

    private static byte[] MergeRandomDeckHistoryJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(StripUtf8Bom(localBytes), AppStoresJsonContext.Vault.RandomDeckHistoryPayload);
        var imported = JsonSerializer.Deserialize(StripUtf8Bom(importedBytes), AppStoresJsonContext.Vault.RandomDeckHistoryPayload);
        if (local?.Entries is null) return importedBytes;
        if (imported?.Entries is null) return localBytes;

        var merged = new Dictionary<string, WallpaperUsageEntry>(StringComparer.OrdinalIgnoreCase);
        void MergeEntries(Dictionary<string, WallpaperUsageEntry> source)
        {
            foreach (var (rawKey, entry) in source)
            {
                if (entry is null) continue;
                string key = WallpaperUsageHistoryStore.NormalizeKey(rawKey);
                if (key.Length == 0) continue;

                long last = Math.Max(0L, entry.LastAppliedUnixMs);
                int count = Math.Max(0, entry.ApplyCount);
                if (merged.TryGetValue(key, out var existing))
                {
                    existing.LastAppliedUnixMs = Math.Max(existing.LastAppliedUnixMs, last);
                    existing.ApplyCount = Math.Max(existing.ApplyCount, count);
                }
                else
                {
                    merged[key] = new WallpaperUsageEntry
                    {
                        LastAppliedUnixMs = last,
                        ApplyCount = count
                    };
                }
            }
        }

        MergeEntries(local.Entries);
        MergeEntries(imported.Entries);

        Dictionary<string, WallpaperUsageEntry> bounded = merged.Count <= 10_000
            ? merged
            : merged.OrderByDescending(kv => kv.Value.LastAppliedUnixMs)
                .Take(10_000)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        var payload = new RandomDeckHistoryPayload { Version = 1, Entries = bounded };
        return JsonSerializer.SerializeToUtf8Bytes(payload, AppStoresJsonContext.Vault.RandomDeckHistoryPayload);
    }

    private static byte[] MergeLanguagePreferenceText(byte[] localBytes, byte[] importedBytes)
    {
        static string? NormalizeLang(byte[] bytes)
        {
            if (bytes.Length == 0) return null;
            string text = Encoding.UTF8.GetString(StripUtf8Bom(bytes)).Trim();
            if (text.Equals("en-US", StringComparison.OrdinalIgnoreCase)) return "en-US";
            if (text.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
            return null;
        }

        string? resolved = NormalizeLang(localBytes) ?? NormalizeLang(importedBytes);
        if (resolved is null)
            return localBytes.Length > 0 ? localBytes : importedBytes;
        return Encoding.UTF8.GetBytes(resolved);
    }

    private static DateTimeOffset TryReadTimestamp(JsonNode? node)
    {
        if (node is null) return DateTimeOffset.MinValue;
        try
        {
            if (DateTimeOffset.TryParse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                return dto;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException) { }
        return DateTimeOffset.MinValue;
    }
}
