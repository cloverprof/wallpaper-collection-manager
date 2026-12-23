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
    public string SearchText { get; init; } = "";
    public string[] ExcludedTerms { get; init; } = [];
    public string[] RequiredTags { get; init; } = [];
    public string[][] RequiredTagGroups { get; init; } = [];
    public string[] ExcludedTags { get; init; } = [];
    public string[] Categories { get; init; } = [];
    public string[] WallpaperTypes { get; init; } = [];
    public WorkshopResolutionFilter? Resolution { get; init; }
    public WallpaperRatingFilter RatingFilter { get; init; } = WallpaperRatingFilter.Everyone;
    public WorkshopFileSizeFilter? FileSize { get; init; }
    public WorkshopBrowseSort Sort { get; init; } = WorkshopBrowseSort.TrendingWeek;
    public uint TrendDays { get; init; }
    public WorkshopDateRange? CreatedRange { get; init; }
    public WorkshopDateRange? UpdatedRange { get; init; }
    public WorkshopBrowseMode Mode { get; init; } = WorkshopBrowseMode.Items;
    public ulong AuthorSteamId { get; init; }
    public ulong CollectionId { get; init; }
    public bool HideLocallyInstalled { get; init; }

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
        CollectionId = CollectionId,
        Page = 1u,
        HideLocallyInstalled = HideLocallyInstalled,
        ApiKeyOptions = null // Never persisted or restored from presets.
    };

    public static WorkshopPersistedSearchQuery FromSearchQuery(
        WorkshopSearchQuery query,
        bool allowRememberQuestionable) => new()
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
        CollectionId = query.CollectionId,
        HideLocallyInstalled = query.HideLocallyInstalled
    };

    private static string[] NormalizeStrings(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0) return [];
        return values
            .Where(static v => !string.IsNullOrWhiteSpace(v))
            .Select(static v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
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

internal sealed record WorkshopFilterPresetsDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public bool RememberQuestionable { get; init; }
    public WorkshopFilterPreset[] Presets { get; init; } = [];
    public WorkshopSearchHistoryEntry[] RecentSearches { get; init; } = [];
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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _filePath;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private WorkshopFilterPresetsDocument _document = new();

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
        // Hard invariant: Mature (R-18) is NEVER persisted under any circumstance.
        var sanitized = (rating & WallpaperRatingFilter.All) & ~WallpaperRatingFilter.Mature;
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
        var loaded = TryReadAtomic(_filePath);
        var normalized = NormalizeDocument(loaded ?? new WorkshopFilterPresetsDocument());
        lock (_gate)
            _document = normalized;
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

        string json = JsonSerializer.Serialize(sanitized, JsonOptions);
        return TryWriteAtomic(_filePath, json);
    }

    public WorkshopFilterPreset UpsertPreset(
        string name,
        WorkshopSearchQuery query,
        bool? allowRememberQuestionable = null)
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
            var persisted = WorkshopPersistedSearchQuery.FromSearchQuery(query, rememberQ);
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

    public bool DeletePreset(string nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return false;
        bool removed;
        lock (_gate)
        {
            var list = _document.Presets
                .Where(p => !string.Equals(p.Id, nameOrId, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(p.Name, nameOrId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            removed = list.Length != _document.Presets.Length;
            if (removed)
                _document = _document with { Presets = list };
        }

        if (removed) Save();
        return removed;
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

        return new WorkshopFilterPresetsDocument
        {
            SchemaVersion = WorkshopFilterPresetsDocument.CurrentSchemaVersion,
            RememberQuestionable = rememberQ,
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
            var parsed = JsonSerializer.Deserialize<WorkshopFilterPresetsDocument>(fs, JsonOptions);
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
