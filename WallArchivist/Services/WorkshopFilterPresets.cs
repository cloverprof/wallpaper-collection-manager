using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WallArchivist.Services;

/// <summary>
/// Serializable Workshop search query persisted inside presets.
/// By construction, this DTO contains NO <c>UserApiKey</c> or <see cref="WorkshopApiKeyOptions"/>
/// and always strips <see cref="WallpaperRatingFilter.Mature"/> (R-18).
/// </summary>
internal sealed record WorkshopPersistedSearchQuery
{
    public string SearchText { get; set; } = "";
    public string[] ExcludedTerms { get; set; } = [];
    public string[] RequiredTags { get; set; } = [];
    public string[][] RequiredTagGroups { get; set; } = [];
    public string[] ExcludedTags { get; set; } = [];
    public string[] Categories { get; set; } = [];
    public string[] WallpaperTypes { get; set; } = [];
    public WorkshopResolutionFilter? Resolution { get; set; }
    public WallpaperRatingFilter RatingFilter { get; set; } = WallpaperRatingFilter.Everyone;
    public WorkshopFileSizeFilter? FileSize { get; set; }
    public WorkshopBrowseSort Sort { get; set; } = WorkshopBrowseSort.TrendingWeek;
    public uint TrendDays { get; set; }
    public WorkshopDateRange? CreatedRange { get; set; }
    public WorkshopDateRange? UpdatedRange { get; set; }
    public WorkshopBrowseMode Mode { get; set; } = WorkshopBrowseMode.Items;
    public ulong AuthorSteamId { get; set; }
    public ulong[] AuthorSteamIds { get; set; } = [];
    public WorkshopCreatorViewMode CreatorView { get; set; } = WorkshopCreatorViewMode.Folders;
    public ulong CollectionId { get; set; }
    public bool HideLocallyInstalled { get; set; }

    public WorkshopSearchQuery ToSearchQuery(bool allowRememberQuestionable) => new()
    {
        SearchText = SearchText ?? "",
        ExcludedTerms = ExcludedTerms ?? [],
        RequiredTags = RequiredTags ?? [],
        RequiredTagGroups = (RequiredTagGroups ?? [])
            .Where(static g => g is { Length: > 0 })
            .Select(static g => new WorkshopTagGroup(g))
            .ToArray(),
        ExcludedTags = ExcludedTags ?? [],
        Categories = Categories ?? [],
        WallpaperTypes = WallpaperTypes ?? [],
        Resolution = Resolution,
        RatingFilter = WorkshopFilterPresetsStore.SanitizeRatingForPersistence(RatingFilter, allowRememberQuestionable),
        FileSize = FileSize,
        Sort = Enum.IsDefined(Sort) ? Sort : WorkshopBrowseSort.TrendingWeek,
        TrendDays = TrendDays,
        CreatedRange = CreatedRange,
        UpdatedRange = UpdatedRange,
        Mode = Enum.IsDefined(Mode) ? Mode : WorkshopBrowseMode.Items,
        AuthorSteamId = AuthorSteamId,
        AuthorSteamIds = NormalizeAuthorIds(AuthorSteamIds),
        CollectionId = CollectionId,
        Page = 1u,
        HideLocallyInstalled = HideLocallyInstalled,
        ApiKeyOptions = null // Never persisted or restored from presets.
    };

    public static WorkshopPersistedSearchQuery FromSearchQuery(
        WorkshopSearchQuery query,
        bool allowRememberQuestionable,
        WorkshopCreatorViewMode creatorView = WorkshopCreatorViewMode.Folders) => new()
    {
        SearchText = (query.SearchText ?? "").Trim(),
        ExcludedTerms = NormalizeStrings(query.ExcludedTerms),
        RequiredTags = NormalizeStrings(query.RequiredTags),
        RequiredTagGroups = query.RequiredTagGroups
            .Where(static g => g is not null && !g.IsEmpty)
            .Select(static g => g.GetNormalizedTags())
            .ToArray(),
        ExcludedTags = NormalizeStrings(query.ExcludedTags),
        Categories = NormalizeStrings(query.Categories),
        WallpaperTypes = NormalizeStrings(query.WallpaperTypes),
        Resolution = query.Resolution is { IsEmpty: false } r ? r : null,
        RatingFilter = WorkshopFilterPresetsStore.SanitizeRatingForPersistence(query.RatingFilter, allowRememberQuestionable),
        FileSize = query.FileSize is { IsRestricted: true } fs ? fs : null,
        Sort = Enum.IsDefined(query.Sort) ? query.Sort : WorkshopBrowseSort.TrendingWeek,
        TrendDays = query.TrendDays,
        CreatedRange = query.CreatedRange is { IsRestricted: true } cr ? cr : null,
        UpdatedRange = query.UpdatedRange is { IsRestricted: true } ur ? ur : null,
        Mode = Enum.IsDefined(query.Mode) ? query.Mode : WorkshopBrowseMode.Items,
        AuthorSteamId = query.AuthorSteamId,
        AuthorSteamIds = NormalizeAuthorIds(query.AuthorSteamIds),
        CreatorView = Enum.IsDefined(creatorView) ? creatorView : WorkshopCreatorViewMode.Folders,
        CollectionId = query.CollectionId,
        HideLocallyInstalled = query.HideLocallyInstalled
    };

    internal static ulong[] NormalizeAuthorIds(IReadOnlyList<ulong>? ids) =>
        ids is not { Count: > 0 } ? []
        : ids.Where(static id => id != 0).Distinct().Take(WorkshopCreatorInputParser.MaxCreatorScope).ToArray();

    private static string[] NormalizeStrings(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0) return [];
        return values
            .Where(static v => !string.IsNullOrWhiteSpace(v))
            .Select(static v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool EqualsValue(WorkshopPersistedSearchQuery? other)
    {
        if (other is null) return false;
        static bool SetEq(string[]? a, string[]? b)
        {
            var sa = NormalizeStrings(a);
            var sb = NormalizeStrings(b);
            return sa.Length == sb.Length && new HashSet<string>(sa, StringComparer.OrdinalIgnoreCase).SetEquals(sb);
        }

        return string.Equals((SearchText ?? "").Trim(), (other.SearchText ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
            && Sort == other.Sort
            && TrendDays == other.TrendDays
            && Mode == other.Mode
            && AuthorSteamId == other.AuthorSteamId
            && AuthorIdsEqual(AuthorSteamIds, other.AuthorSteamIds)
            && CreatorView == other.CreatorView
            && CollectionId == other.CollectionId
            && HideLocallyInstalled == other.HideLocallyInstalled
            && SetEq(ExcludedTerms, other.ExcludedTerms)
            && SetEq(RequiredTags, other.RequiredTags)
            && TagGroupsEqual(RequiredTagGroups, other.RequiredTagGroups)
            && SetEq(ExcludedTags, other.ExcludedTags)
            && SetEq(Categories, other.Categories)
            && SetEq(WallpaperTypes, other.WallpaperTypes)
            && FileSize == other.FileSize
            && CreatedRange == other.CreatedRange
            && UpdatedRange == other.UpdatedRange
            && ResolutionEquals(Resolution, other.Resolution);
    }

    private static bool AuthorIdsEqual(ulong[]? a, ulong[]? b) =>
        NormalizeAuthorIds(a).AsSpan().SequenceEqual(NormalizeAuthorIds(b));

    private static bool TagGroupsEqual(string[][]? a, string[][]? b)
    {
        static string[] NormalizeGroups(string[][]? groups)
        {
            if (groups is null || groups.Length == 0) return [];
            var normalized = new List<string>(groups.Length);
            foreach (var group in groups)
            {
                var tags = NormalizeStrings(group);
                if (tags.Length == 0) continue;
                Array.Sort(tags, StringComparer.OrdinalIgnoreCase);
                normalized.Add(string.Join("\u001f", tags));
            }
            normalized.Sort(StringComparer.OrdinalIgnoreCase);
            return normalized.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        var na = NormalizeGroups(a);
        var nb = NormalizeGroups(b);
        if (na.Length != nb.Length) return false;
        for (int i = 0; i < na.Length; i++)
        {
            if (!string.Equals(na[i], nb[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool ResolutionEquals(WorkshopResolutionFilter? a, WorkshopResolutionFilter? b)
    {
        bool aEmpty = a is null || a.IsEmpty;
        bool bEmpty = b is null || b.IsEmpty;
        if (aEmpty && bEmpty) return true;
        if (aEmpty || bEmpty) return false;
        return a!.IncludeDynamic == b!.IncludeDynamic
            && a.IncludeMultiMonitor == b.IncludeMultiMonitor
            && a.IncludePortrait == b.IncludePortrait
            && new HashSet<string>(NormalizeStrings(a.Tags), StringComparer.OrdinalIgnoreCase)
                .SetEquals(NormalizeStrings(b.Tags))
            && new HashSet<string>(NormalizeStrings(a.AspectRatios), StringComparer.OrdinalIgnoreCase)
                .SetEquals(NormalizeStrings(b.AspectRatios));
    }
}

internal sealed record WorkshopFilterPreset(
    string Id,
    string Name,
    WorkshopPersistedSearchQuery Query,
    DateTimeOffset UpdatedUtc);

internal sealed record WorkshopSearchHistoryEntry(
    string Text,
    WorkshopBrowseMode Mode,
    DateTimeOffset UsedUtc);

/// <summary>
/// Auto-remembered Workshop browse controls persisted across window closes.
/// By construction, this DTO contains NO <c>SearchText</c>, NO <c>RatingFilter</c> (R-18),
/// and NO <c>UserApiKey</c> / <see cref="WorkshopApiKeyOptions"/>.
/// </summary>
internal sealed record WorkshopLastBrowseState(
    WorkshopBrowseSort Sort = WorkshopBrowseSort.TrendingWeek,
    string[]? RequiredTags = null,
    string[]? ExcludedTags = null,
    bool HideLocallyInstalled = false,
    ulong[]? AuthorSteamIds = null,
    WorkshopCreatorViewMode CreatorView = WorkshopCreatorViewMode.Folders)
{
    public WorkshopLastBrowseState Normalize()
    {
        var req = (RequiredTags ?? [])
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Select(static t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToArray();
        var reqSet = new HashSet<string>(req, StringComparer.OrdinalIgnoreCase);
        var excl = (ExcludedTags ?? [])
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Select(static t => t.Trim())
            .Where(t => !reqSet.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToArray();

        return new WorkshopLastBrowseState(
            Sort: Enum.IsDefined(Sort) ? Sort : WorkshopBrowseSort.TrendingWeek,
            RequiredTags: req,
            ExcludedTags: excl,
            HideLocallyInstalled: HideLocallyInstalled,
            AuthorSteamIds: WorkshopPersistedSearchQuery.NormalizeAuthorIds(AuthorSteamIds),
            CreatorView: Enum.IsDefined(CreatorView) ? CreatorView : WorkshopCreatorViewMode.Folders);
    }
}

internal sealed record WorkshopFilterPresetsDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public bool RememberQuestionable { get; set; }
    public string? ActivePresetId { get; set; }
    public WorkshopLastBrowseState? LastBrowseState { get; set; }
    public WorkshopFilterPreset[] Presets { get; set; } = [];
    public WorkshopSearchHistoryEntry[] RecentSearches { get; set; } = [];
}

/// <summary>
/// Atomically persists Workshop filter presets and recent search history inside the profile JSON directory.
/// Hard safety invariants:
/// <list type="bullet">
///   <item><description><see cref="WallpaperRatingFilter.Mature"/> (R-18) is ALWAYS stripped on save and load.</description></item>
///   <item><description><c>UserApiKey</c> / <see cref="WorkshopApiKeyOptions"/> are NEVER written to disk.</description></item>
/// </list>
/// </summary>
internal sealed class WorkshopFilterPresetsStore
{
    internal const string FileName = "workshop-filter-presets.json";
    internal const int MaxPresets = 50;
    internal const int MaxRecentSearches = 30;
    internal const int MaxFileBytes = 2 * 1024 * 1024;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> ExternalReloadGenerations =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _filePath;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private WorkshopFilterPresetsDocument _document = new();
    private long _seenExternalGeneration;

    internal static void NotifyExternalFileChanged(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string normalized = Path.GetFullPath(filePath);
        ExternalReloadGenerations.AddOrUpdate(normalized, 1, (_, current) => current + 1);
    }

    private static long CurrentExternalGeneration(string fullPath) =>
        ExternalReloadGenerations.TryGetValue(fullPath, out long gen) ? gen : 0;

    public WorkshopFilterPresetsStore()
        : this(LocalDataPaths.ProfileDirectory, TimeProvider.System) { }

    public WorkshopFilterPresetsStore(string profileDirectory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        _filePath = Path.Combine(Path.GetFullPath(profileDirectory), FileName);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string FilePath => _filePath;

    /// <summary>
    /// Strips <see cref="WallpaperRatingFilter.Mature"/> unconditionally, and strips
    /// <see cref="WallpaperRatingFilter.Questionable"/> / <see cref="WallpaperRatingFilter.Unknown"/>
    /// unless <paramref name="allowRememberQuestionable"/> is explicitly enabled.
    /// </summary>
    public static WallpaperRatingFilter SanitizeRatingForPersistence(
        WallpaperRatingFilter rating,
        bool allowRememberQuestionable)
    {
        // Hard invariant: Mature (R-18) and Nsfw are NEVER persisted under any circumstance.
        var sanitized = (rating & WallpaperRatingFilter.LegacyAll) & ~WallpaperRatingFilter.Mature;
        if (!allowRememberQuestionable)
            sanitized &= ~(WallpaperRatingFilter.Questionable | WallpaperRatingFilter.Unknown);

        return sanitized == WallpaperRatingFilter.None ? WallpaperRatingFilter.Everyone : sanitized;
    }

    public static WorkshopSearchQuery SanitizeQueryForPersistence(
        WorkshopSearchQuery query,
        bool allowRememberQuestionable)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query with
        {
            RatingFilter = SanitizeRatingForPersistence(query.RatingFilter, allowRememberQuestionable),
            ApiKeyOptions = null
        };
    }

    public WorkshopFilterPresetsDocument Load()
    {
        long gen = CurrentExternalGeneration(_filePath);
        var loaded = TryReadAtomic(_filePath);
        var normalized = NormalizeDocument(loaded ?? new WorkshopFilterPresetsDocument());
        lock (_gate)
        {
            _document = normalized;
            _seenExternalGeneration = gen;
        }
        return normalized;
    }

    public WorkshopFilterPresetsDocument GetSnapshot()
    {
        lock (_gate)
            return _document;
    }

    public bool Save()
    {
        WorkshopFilterPresetsDocument sanitized;
        lock (_gate)
        {
            sanitized = NormalizeDocument(_document);
            _document = sanitized;
        }

        string json = JsonSerializer.Serialize(sanitized, AppStoresJsonContext.WebIndented.WorkshopFilterPresetsDocument);
        return TryWriteAtomic(_filePath, json);
    }

    public WorkshopFilterPreset UpsertPreset(
        string name,
        WorkshopSearchQuery query,
        bool? allowRememberQuestionable = null,
        WorkshopCreatorViewMode creatorView = WorkshopCreatorViewMode.Folders)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(query);

        string trimmedName = name.Trim();
        DateTimeOffset now = _timeProvider.GetUtcNow();
        WorkshopFilterPreset created;

        lock (_gate)
        {
            // Fail closed: callers cannot override a disabled store-level RememberQuestionable setting.
            bool rememberQ = _document.RememberQuestionable && (allowRememberQuestionable ?? true);
            var persisted = WorkshopPersistedSearchQuery.FromSearchQuery(query, rememberQ, creatorView);
            var list = _document.Presets.ToList();
            int existingIdx = list.FindIndex(p => string.Equals(p.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
            string id = existingIdx >= 0 ? list[existingIdx].Id : Guid.NewGuid().ToString("N");
            created = new WorkshopFilterPreset(id, trimmedName, persisted, now);

            if (existingIdx >= 0)
                list[existingIdx] = created;
            else
                list.Insert(0, created);

            if (list.Count > MaxPresets)
                list.RemoveRange(MaxPresets, list.Count - MaxPresets);

            _document = _document with { Presets = list.ToArray() };
        }

        Save();
        return created;
    }

    public WorkshopFilterPreset? OverwritePreset(
        string idOrName,
        WorkshopSearchQuery query,
        bool? allowRememberQuestionable = null,
        WorkshopCreatorViewMode creatorView = WorkshopCreatorViewMode.Folders)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(idOrName)) return null;

        DateTimeOffset now = _timeProvider.GetUtcNow();
        WorkshopFilterPreset? updated = null;
        lock (_gate)
        {
            // Fail closed: callers cannot override a disabled store-level RememberQuestionable setting.
            bool rememberQ = _document.RememberQuestionable && (allowRememberQuestionable ?? true);
            var persisted = WorkshopPersistedSearchQuery.FromSearchQuery(query, rememberQ, creatorView);
            var list = _document.Presets.ToList();
            int idx = list.FindIndex(p =>
                string.Equals(p.Id, idOrName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return null;

            updated = list[idx] with { Query = persisted, UpdatedUtc = now };
            list[idx] = updated;
            _document = _document with { Presets = list.ToArray(), ActivePresetId = updated.Id };
        }

        Save();
        return updated;
    }

    public WorkshopFilterPreset? RenamePreset(string idOrName, string rawNewName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return null;
        string trimmedName = PresetBarState.NormalizeName(rawNewName);
        if (trimmedName.Length == 0)
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        DateTimeOffset now = _timeProvider.GetUtcNow();
        WorkshopFilterPreset? updated = null;
        lock (_gate)
        {
            var list = _document.Presets.ToList();
            int idx = list.FindIndex(p =>
                string.Equals(p.Id, idOrName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return null;

            if (list.Where((_, i) => i != idx).Any(p => string.Equals(p.Name, trimmedName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(UiText.Get("已存在同名预设。"));

            updated = list[idx] with { Name = trimmedName, UpdatedUtc = now };
            list[idx] = updated;
            _document = _document with { Presets = list.ToArray() };
        }

        Save();
        return updated;
    }

    public void SaveLastBrowseState(
        WorkshopBrowseSort sort,
        IEnumerable<string>? requiredTags,
        IEnumerable<string>? excludedTags,
        bool hideLocallyInstalled,
        string? activePresetId = null,
        IReadOnlyList<ulong>? authorSteamIds = null,
        WorkshopCreatorViewMode creatorView = WorkshopCreatorViewMode.Folders)
    {
        var state = new WorkshopLastBrowseState(
            Sort: sort,
            RequiredTags: requiredTags?.ToArray() ?? [],
            ExcludedTags: excludedTags?.ToArray() ?? [],
            HideLocallyInstalled: hideLocallyInstalled,
            AuthorSteamIds: WorkshopPersistedSearchQuery.NormalizeAuthorIds(authorSteamIds),
            CreatorView: creatorView).Normalize();

        lock (_gate)
        {
            long currentGen = CurrentExternalGeneration(_filePath);
            if (currentGen != _seenExternalGeneration)
            {
                var reloaded = TryReadAtomic(_filePath);
                _document = NormalizeDocument(reloaded ?? new WorkshopFilterPresetsDocument());
                _seenExternalGeneration = currentGen;
            }
            _document = NormalizeDocument(_document with
            {
                LastBrowseState = state,
                ActivePresetId = string.IsNullOrWhiteSpace(activePresetId) ? null : activePresetId.Trim()
            });
        }

        Save();
    }

    public bool DeletePreset(string nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return false;
        bool removed;
        lock (_gate)
        {
            bool activeDeleted = _document.Presets.Any(p =>
                (string.Equals(p.Id, nameOrId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Name, nameOrId, StringComparison.OrdinalIgnoreCase))
                && string.Equals(p.Id, _document.ActivePresetId, StringComparison.OrdinalIgnoreCase));
            var list = _document.Presets
                .Where(p => !string.Equals(p.Id, nameOrId, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(p.Name, nameOrId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            removed = list.Length != _document.Presets.Length;
            if (removed)
                _document = _document with { Presets = list, ActivePresetId = activeDeleted ? null : _document.ActivePresetId };
        }

        if (removed) Save();
        return removed;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    public static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        WorkshopFilterPresetsDocument? local;
        WorkshopFilterPresetsDocument? imported;
        try { local = JsonSerializer.Deserialize(StripUtf8Bom(localBytes), AppStoresJsonContext.WebIndented.WorkshopFilterPresetsDocument); }
        catch (JsonException) { local = null; }
        try { imported = JsonSerializer.Deserialize(StripUtf8Bom(importedBytes), AppStoresJsonContext.WebIndented.WorkshopFilterPresetsDocument); }
        catch (JsonException) { imported = null; }

        if (local is null || local.SchemaVersion != WorkshopFilterPresetsDocument.CurrentSchemaVersion)
            return imported is { SchemaVersion: WorkshopFilterPresetsDocument.CurrentSchemaVersion }
                ? JsonSerializer.SerializeToUtf8Bytes(NormalizeDocument(imported with { RememberQuestionable = false }), AppStoresJsonContext.WebIndented.WorkshopFilterPresetsDocument)
                : localBytes;
        if (imported is null || imported.SchemaVersion != WorkshopFilterPresetsDocument.CurrentSchemaVersion)
            return JsonSerializer.SerializeToUtf8Bytes(NormalizeDocument(local), AppStoresJsonContext.WebIndented.WorkshopFilterPresetsDocument);

        // Fail closed on RememberQuestionable: never widen rating persistence from an imported backup.
        bool allowQ = local.RememberQuestionable;
        var normLocal = NormalizeDocument(local);
        var normImp = NormalizeDocument(imported with { RememberQuestionable = allowQ });

        var byId = new Dictionary<string, WorkshopFilterPreset>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in normLocal.Presets)
        {
            byId[p.Id] = p;
            byName[p.Name] = p.Id;
        }
        foreach (var imp in normImp.Presets)
        {
            var sanitized = imp with
            {
                Query = imp.Query with { RatingFilter = SanitizeRatingForPersistence(imp.Query.RatingFilter, allowQ) }
            };
            if (byId.TryGetValue(sanitized.Id, out var exId))
            {
                if (sanitized.UpdatedUtc > exId.UpdatedUtc) byId[sanitized.Id] = sanitized;
            }
            else if (byName.TryGetValue(sanitized.Name, out string? exKey) && byId.TryGetValue(exKey, out var exName))
            {
                if (sanitized.UpdatedUtc > exName.UpdatedUtc) byId[exKey] = sanitized with { Id = exKey };
            }
            else
            {
                byId[sanitized.Id] = sanitized;
                byName[sanitized.Name] = sanitized.Id;
            }
        }

        var mergedHistory = normLocal.RecentSearches
            .Concat(normImp.RecentSearches)
            .GroupBy(static h => (Text: h.Text.ToLowerInvariant(), h.Mode))
            .Select(static g => g.OrderByDescending(static h => h.UsedUtc).First())
            .OrderByDescending(static h => h.UsedUtc)
            .Take(MaxRecentSearches)
            .ToArray();

        var merged = NormalizeDocument(new WorkshopFilterPresetsDocument
        {
            SchemaVersion = WorkshopFilterPresetsDocument.CurrentSchemaVersion,
            RememberQuestionable = allowQ,
            ActivePresetId = normLocal.ActivePresetId,
            LastBrowseState = normLocal.LastBrowseState ?? normImp.LastBrowseState,
            Presets = byId.Values.OrderByDescending(static p => p.UpdatedUtc).Take(MaxPresets).ToArray(),
            RecentSearches = mergedHistory
        });
        return JsonSerializer.SerializeToUtf8Bytes(merged, AppStoresJsonContext.WebIndented.WorkshopFilterPresetsDocument);
    }

    public void RecordRecentSearch(string? queryText, WorkshopBrowseMode mode = WorkshopBrowseMode.Items)
    {
        string trimmed = (queryText ?? "").Trim();
        if (trimmed.Length == 0) return;

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            var list = _document.RecentSearches
                .Where(h => !(string.Equals(h.Text, trimmed, StringComparison.OrdinalIgnoreCase) && h.Mode == mode))
                .ToList();
            list.Insert(0, new WorkshopSearchHistoryEntry(trimmed, mode, now));
            if (list.Count > MaxRecentSearches)
                list.RemoveRange(MaxRecentSearches, list.Count - MaxRecentSearches);
            _document = _document with { RecentSearches = list.ToArray() };
        }

        Save();
    }

    public void ClearRecentSearches()
    {
        lock (_gate)
        {
            if (_document.RecentSearches.Length == 0) return;
            _document = _document with { RecentSearches = [] };
        }
        Save();
    }

    public void SetRememberQuestionable(bool enabled)
    {
        lock (_gate)
        {
            _document = NormalizeDocument(_document with { RememberQuestionable = enabled });
        }
        Save();
    }

    private static WorkshopFilterPresetsDocument NormalizeDocument(WorkshopFilterPresetsDocument doc)
    {
        bool rememberQ = doc.RememberQuestionable;
        var presets = (doc.Presets ?? [])
            .Where(static p => p is not null && !string.IsNullOrWhiteSpace(p.Name) && p.Query is not null)
            .Select(p => p with
            {
                Id = string.IsNullOrWhiteSpace(p.Id) ? Guid.NewGuid().ToString("N") : p.Id.Trim(),
                Name = p.Name.Trim(),
                Query = p.Query with
                {
                    RatingFilter = SanitizeRatingForPersistence(p.Query.RatingFilter, rememberQ),
                    Sort = Enum.IsDefined(p.Query.Sort) ? p.Query.Sort : WorkshopBrowseSort.TrendingWeek,
                    Mode = Enum.IsDefined(p.Query.Mode) ? p.Query.Mode : WorkshopBrowseMode.Items
                }
            })
            .Take(MaxPresets)
            .ToArray();

        var history = (doc.RecentSearches ?? [])
            .Where(static h => h is not null && !string.IsNullOrWhiteSpace(h.Text))
            .Select(static h => h with
            {
                Text = h.Text.Trim(),
                Mode = Enum.IsDefined(h.Mode) ? h.Mode : WorkshopBrowseMode.Items
            })
            .Take(MaxRecentSearches)
            .ToArray();

        string? activeId = string.IsNullOrWhiteSpace(doc.ActivePresetId) ? null : doc.ActivePresetId.Trim();
        if (activeId is not null && !presets.Any(p => string.Equals(p.Id, activeId, StringComparison.OrdinalIgnoreCase)))
            activeId = null;

        return new WorkshopFilterPresetsDocument
        {
            SchemaVersion = WorkshopFilterPresetsDocument.CurrentSchemaVersion,
            RememberQuestionable = rememberQ,
            ActivePresetId = activeId,
            LastBrowseState = doc.LastBrowseState?.Normalize(),
            Presets = presets,
            RecentSearches = history
        };
    }

    private static WorkshopFilterPresetsDocument? TryReadAtomic(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, AppStoresJsonContext.WebIndented.WorkshopFilterPresetsDocument);
            if (parsed is null || parsed.SchemaVersion != WorkshopFilterPresetsDocument.CurrentSchemaVersion)
                return null;
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopFilterPresetsStore.Load fallback ({path}): {ex.Message}");
            return null;
        }
    }

    private static bool TryWriteAtomic(string path, string json)
    {
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopFilterPresetsStore write skipped ({path}): {ex.Message}");
            return false;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
