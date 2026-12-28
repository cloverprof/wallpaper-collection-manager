using WallArchivist.Services;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WallArchivist.Classification;

internal sealed record LoadedClassificationRules(ClassificationRules Rules, string? Notice, string Revision, bool IsLocal);

internal sealed class ClassificationStore(string directory, string defaultsPath, string? recoveryDirectory = null)
{
    public const int MaxRuleBytes = 8 * 1024 * 1024;
    private const string RulesFileName = "classification.rules.json";
    private const string CommunityRulesFileName = "classification.community.json";
    private const string CommunityStateFileName = "classification.community.meta.json";
    private readonly string _rulesPath = Path.Combine(directory, RulesFileName);
    private readonly string _recoveryPath = Path.Combine(directory, RulesFileName + ".last-good");
    private readonly string? _independentRecoveryPath = recoveryDirectory is null ? null : Path.Combine(recoveryDirectory, RulesFileName);
    private readonly string _communityRulesPath = Path.Combine(directory, CommunityRulesFileName);
    private readonly string _communityStatePath = Path.Combine(directory, CommunityStateFileName);
    private readonly string _authorPath = Path.Combine(directory, "classification.workshop.json");
    private readonly string _directorySettingsPath = Path.Combine(directory, "classification.directory.json");
    private readonly string _manualTagsPath = Path.Combine(directory, "classification.manual.json");
    private readonly string _reviewQueuePath = Path.Combine(directory, "Review", "queue.json");

    public LoadedClassificationRules ReadRules()
    {
        try
        {
            string contents = ReadRuleText(_rulesPath);
            var loaded = ParseRules(contents, null, isLocal: true);
            RefreshRecoverySnapshot(contents);
            return loaded;
        }
        catch (Exception error) when (IsRuleReadFailure(error))
        {
            foreach (string backup in RuleBackups())
            {
                try { return ParseRules(ReadRuleText(backup), "已从本地备份加载分类规则。", isLocal: true); }
                catch (Exception backupError) when (IsRuleReadFailure(backupError))
                {
                    System.Diagnostics.Debug.WriteLine($"Could not read classification backup {backup}: {backupError.Message}");
                }
            }

            System.Diagnostics.Debug.WriteLine($"Could not read classification rules {_rulesPath}: {error.Message}");
            string notice = error is FileNotFoundException or DirectoryNotFoundException
                ? "当前配置尚无本地分类规则，已加载内置规则。"
                : $"本地分类规则无法读取，已加载内置规则。{error.Message}";
            return ParseRules(ReadRuleText(defaultsPath), notice, isLocal: false);
        }
    }

    private static LoadedClassificationRules ParseRules(string contents, string? notice, bool isLocal) =>
        new(ClassificationRules.Parse(contents), notice, RevisionOf(contents), isLocal);

    private static string RevisionOf(string contents) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contents)));

    private static bool IsRuleReadFailure(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException;

    private IEnumerable<string> RuleBackups()
    {
        yield return _recoveryPath;
        if (_independentRecoveryPath is not null) yield return _independentRecoveryPath;
        yield return _rulesPath + ".previous";
    }

    public string SaveRules(ClassificationRules rules)
    {
        string contents = rules.ToJson();
        if (Encoding.UTF8.GetByteCount(contents) > MaxRuleBytes)
            throw new InvalidDataException(UiText.Get("规则文件不得大于 8 MB。"));
        _ = ClassificationRules.Parse(contents);
        WriteAtomic(_rulesPath, contents, keepBackup: true);
        RefreshRecoverySnapshot(contents);
        return RevisionOf(contents);
    }

    private void RefreshRecoverySnapshot(string contents)
    {
        RefreshRecoverySnapshot(_recoveryPath, contents);
        if (_independentRecoveryPath is not null) RefreshRecoverySnapshot(_independentRecoveryPath, contents);
    }

    private static void RefreshRecoverySnapshot(string path, string contents)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= MaxRuleBytes
                && string.Equals(ReadRuleText(path), contents, StringComparison.Ordinal))
                return;

            WriteAtomic(path, contents);
        }
        catch (Exception error) when (IsRuleReadFailure(error))
        {
            System.Diagnostics.Debug.WriteLine($"Could not save classification backup {path}: {error.Message}");
        }
    }

    internal Dictionary<string, WallpaperTagOverrides> ReadTagOverrides()
    {
        try { return ReadTagOverridesFile(_manualTagsPath); }
        catch (Exception error) when (IsRuleReadFailure(error))
        {
            string previousPath = _manualTagsPath + ".previous";
            if (!File.Exists(previousPath))
            {
                if (error is FileNotFoundException or DirectoryNotFoundException)
                    return new(StringComparer.OrdinalIgnoreCase);
                throw;
            }
            return ReadTagOverridesFile(previousPath);
        }
    }

    private static Dictionary<string, WallpaperTagOverrides> ReadTagOverridesFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var records = JsonSerializer.Deserialize(stream, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides)
            ?? throw new InvalidDataException(UiText.Get("手动标签文件格式不正确。"));
        ValidateTagOverrides(records);
        return new(records, StringComparer.OrdinalIgnoreCase);
    }

    internal static void ValidateTagOverrides(Dictionary<string, WallpaperTagOverrides> records)
    {
        if (records.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is not { Added: not null, Removed: not null }
            || pair.Value.Added.Any(tag => tag is null || !WallpaperTagOverrides.CanEdit(tag.Key)
                || string.IsNullOrWhiteSpace(tag.Name) || tag.SearchAliases?.Any(alias => alias is null) == true)
            || pair.Value.Removed.Any(key => !WallpaperTagOverrides.CanEdit(key))))
            throw new InvalidDataException(UiText.Get("手动标签文件有无效的标签。"));
    }

    internal void SaveTagOverrides(Dictionary<string, WallpaperTagOverrides> records) =>
        WriteAtomic(_manualTagsPath, JsonSerializer.Serialize(records, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides), keepBackup: true);

    internal static T? ReadJsonWithPreviousFallback<T>(
        string primaryPath,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo,
        Action<T>? validate = null,
        long maxBytes = MaxRuleBytes) where T : class
    {
        string backupPath = primaryPath + ".previous";
        ReadOnlySpan<string> candidates = [primaryPath, backupPath];
        for (int i = 0; i < candidates.Length; i++)
        {
            string candidate = candidates[i];
            if (!File.Exists(candidate)) continue;
            try
            {
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length == 0 || stream.Length > maxBytes)
                    throw new InvalidDataException($"JSON file size out of range: {stream.Length}");
                var parsed = JsonSerializer.Deserialize(stream, jsonTypeInfo)
                    ?? throw new InvalidDataException("JSON deserialized to null.");
                validate?.Invoke(parsed);
                if (i == 1)
                    System.Diagnostics.Debug.WriteLine($"Recovered {primaryPath} from .previous backup.");
                return parsed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not read {candidate}: {ex.Message}");
            }
        }
        return null;
    }

    internal static T? ReadJsonWithPreviousFallback<T>(
        string primaryPath,
        JsonSerializerOptions? options = null,
        Action<T>? validate = null,
        long maxBytes = MaxRuleBytes) where T : class
    {
        string backupPath = primaryPath + ".previous";
        ReadOnlySpan<string> candidates = [primaryPath, backupPath];
        for (int i = 0; i < candidates.Length; i++)
        {
            string candidate = candidates[i];
            if (!File.Exists(candidate)) continue;
            try
            {
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length == 0 || stream.Length > maxBytes)
                    throw new InvalidDataException($"JSON file size out of range: {stream.Length}");
                var parsed = JsonSerializer.Deserialize<T>(stream, options)
                    ?? throw new InvalidDataException("JSON deserialized to null.");
                validate?.Invoke(parsed);
                if (i == 1)
                    System.Diagnostics.Debug.WriteLine($"Recovered {primaryPath} from .previous backup.");
                return parsed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not read {candidate}: {ex.Message}");
            }
        }
        return null;
    }

    internal ClassificationReviewQueue? ReadReviewQueue()
    {
        string backupPath = _reviewQueuePath + ".previous";
        ReadOnlySpan<string> candidates = [_reviewQueuePath, backupPath];
        for (int i = 0; i < candidates.Length; i++)
        {
            string candidate = candidates[i];
            try
            {
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length == 0 || stream.Length > MaxRuleBytes)
                    throw new InvalidDataException("Review queue file size out of range.");
                var queue = ClassificationReviewQueue.Read(stream);
                if (i == 1)
                    System.Diagnostics.Debug.WriteLine($"Recovered classification review queue {_reviewQueuePath} from .previous backup.");
                return queue;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception error) when (IsRuleReadFailure(error))
            {
                System.Diagnostics.Debug.WriteLine($"Could not read classification review queue {candidate}: {error.Message}");
            }
        }
        return null;
    }

    internal void SaveReviewQueue(ClassificationReviewQueue queue) =>
        WriteAtomic(_reviewQueuePath, JsonSerializer.Serialize(queue, ClassificationJsonContext.WebIndented.ClassificationReviewQueue), keepBackup: true);

    public WorkshopCache ReadWorkshopCache()
    {
        try
        {
            if (File.Exists(_authorPath))
            {
                using var stream = new FileStream(_authorPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return JsonSerializer.Deserialize(stream, ClassificationJsonContext.WebIndented.WorkshopCache) ?? new();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read Workshop author cache: {ex.Message}");
        }
        return new();
    }

    public void SaveWorkshopCache(WorkshopCache cache) =>
        WriteAtomic(_authorPath, JsonSerializer.Serialize(cache, ClassificationJsonContext.WebIndented.WorkshopCache));

    public ClassificationDirectorySettings ReadDirectorySettings()
    {
        var loaded = ReadJsonWithPreviousFallback(
            _directorySettingsPath,
            ClassificationJsonContext.WebIndented.ClassificationDirectorySettings);
        return loaded is not null ? NormalizeDirectorySettings(loaded) : new([], [], []);
    }

    internal static ClassificationDirectorySettings NormalizeDirectorySettings(ClassificationDirectorySettings settings)
    {
        var groupings = (settings.Groupings ?? []).Where(pair => pair.Key >= 0 && ClassificationFolderPath.IsActiveFacetKind(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var hidden = (settings.HiddenFolders ?? []).OfType<HiddenClassificationFolder>()
            .Where(entry => ClassificationFolderPath.IsActiveFacetKind(entry.Key.Kind) && entry.Key.Id is not null && !string.IsNullOrWhiteSpace(entry.Name))
            .DistinctBy(entry => entry.Key).ToArray();
        var covers = (settings.Covers ?? []).OfType<ClassificationFolderCover>()
            .Where(cover => cover.Path is { Length: > 0 } && !string.IsNullOrWhiteSpace(cover.WallpaperIdentity)
                && cover.Path.All(key => ClassificationFolderPath.IsActiveFacetKind(key.Kind) && key.Id is not null)).ToArray();
        return new(groupings, hidden, covers)
        {
            SortRules = GallerySortRule.Normalize(settings.SortRules),
            SavedViews = SavedGalleryView.Normalize(settings.SavedViews),
            SceneryShortcut = SceneryShortcut.Normalize(settings.SceneryShortcut),
            DisplayPrefixes = WallpaperDisplayPrefixSettings.Normalize(settings.DisplayPrefixes),
            ShowTopicWorksInWorkView = settings.ShowTopicWorksInWorkView
        };
    }

    public void SaveDirectorySettings(ClassificationDirectorySettings settings) =>
        WriteAtomic(_directorySettingsPath, JsonSerializer.Serialize(settings, ClassificationJsonContext.WebIndented.ClassificationDirectorySettings), keepBackup: true);

    public LoadedCommunityLayer ReadCommunityLayer()
    {
        var state = ReadCommunityState();
        // Combine gates indexing. Keep the baseline available for offline delta imports while disabled.
        bool hasDownloaded = File.Exists(_communityRulesPath);
        if (hasDownloaded)
        {
            try
            {
                string contents = ReadRuleText(_communityRulesPath);
                var rules = ClassificationRules.Parse(contents);
                string sha = CommunityClassification.ComputeSha256(contents);
                var effectiveState = state with
                {
                    Sha256 = sha,
                    Source = string.IsNullOrWhiteSpace(state.Source) || state.Source == "bundled" ? "online" : state.Source
                };
                return new(rules, effectiveState, sha, true, null);
            }
            catch (Exception error) when (IsRuleReadFailure(error))
            {
                string backup = _communityRulesPath + ".previous";
                if (File.Exists(backup))
                {
                    try
                    {
                        string contents = ReadRuleText(backup);
                        var rules = ClassificationRules.Parse(contents);
                        string sha = CommunityClassification.ComputeSha256(contents);
                        return new(rules, state with { Sha256 = sha }, sha, true, UiText.Get("社区分类缓存异常，已从上一版缓存恢复。"));
                    }
                    catch (Exception backupError) when (IsRuleReadFailure(backupError))
                    {
                        System.Diagnostics.Debug.WriteLine($"Could not read community backup {backup}: {backupError.Message}");
                    }
                }
            }
        }

        try
        {
            string bundledText = ReadRuleText(defaultsPath);
            var bundledRules = ClassificationRules.Parse(bundledText);
            string bundledSha = CommunityClassification.ComputeSha256(bundledText);
            var bundledManifest = TryReadBundledManifest(defaultsPath);
            var bundledState = state with
            {
                Source = "bundled",
                Sha256 = bundledSha,
                InstalledVersion = bundledManifest?.Version,
                InstalledRevision = bundledManifest?.Revision ?? 0,
                UpdatedAt = bundledManifest?.UpdatedAt
            };
            return new(bundledRules, bundledState, bundledSha, false,
                hasDownloaded ? UiText.Get("社区分类缓存无法读取，已回退到随包内置版本。") : null);
        }
        catch (Exception error) when (IsRuleReadFailure(error))
        {
            System.Diagnostics.Debug.WriteLine($"Could not read bundled community baseline {defaultsPath}: {error.Message}");
            return new(new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null), state with { Source = "bundled" }, "", false, null);
        }
    }

    private static CommunityPackManifest? TryReadBundledManifest(string defaultsPath)
    {
        string? dir = Path.GetDirectoryName(defaultsPath);
        if (string.IsNullOrEmpty(dir)) return null;
        string manifestPath = Path.Combine(dir, "CommunityManifest.json");
        if (!File.Exists(manifestPath)) return null;
        try
        {
            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length <= 0 || stream.Length > 256 * 1024) return null;
            var manifest = JsonSerializer.Deserialize(stream, ClassificationJsonContext.WebIndented.CommunityPackManifest);
            if (manifest is null
                || !string.Equals(manifest.Format, CommunityPackManifest.CurrentFormat, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(manifest.Version))
                return null;
            return manifest;
        }
        catch (Exception error) when (IsRuleReadFailure(error))
        {
            System.Diagnostics.Debug.WriteLine($"Could not read bundled community manifest {manifestPath}: {error.Message}");
            return null;
        }
    }

    public CommunityLocalState ReadCommunityState()
    {
        try
        {
            if (File.Exists(_communityStatePath))
            {
                using var stream = new FileStream(_communityStatePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (JsonSerializer.Deserialize(stream, ClassificationJsonContext.WebIndented.CommunityLocalState) is { } state)
                    return state;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read community state: {error.Message}");
        }
        return new CommunityLocalState();
    }

    public void SaveCommunityState(CommunityLocalState state) =>
        WriteAtomic(_communityStatePath, JsonSerializer.Serialize(state, ClassificationJsonContext.WebIndented.CommunityLocalState));

    public string SaveCommunityPack(string rawJson, CommunityLocalState state)
    {
        if (Encoding.UTF8.GetByteCount(rawJson) > MaxRuleBytes)
            throw new InvalidDataException(UiText.Get("社区分类包不得大于 8 MB。"));
        CommunityClassification.RequireCatalogContent(ClassificationRules.Parse(rawJson));
        string sha = CommunityClassification.ComputeSha256(rawJson);
        WriteAtomic(_communityRulesPath, rawJson, keepBackup: true);
        SaveCommunityState(state with { Sha256 = sha });
        return sha;
    }

    public void ResetCommunityToBundled()
    {
        foreach (string path in new[] { _communityRulesPath, _communityRulesPath + ".previous" })
        {
            if (File.Exists(path)) File.Delete(path);
        }
        var current = ReadCommunityState();
        SaveCommunityState(new CommunityLocalState
        {
            Enabled = true,
            InstalledVersion = null,
            InstalledRevision = 0,
            UpdatedAt = null,
            Sha256 = null,
            Source = "bundled",
            CategoryRedirects = current.CategoryRedirects
        });
    }

    public static string ReadRuleText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxRuleBytes) throw new InvalidDataException(UiText.Get("规则文件不得大于 8 MB。"));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static void WriteAtomic(string path, string contents, bool keepBackup = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, contents);
            if (keepBackup && File.Exists(path))
            {
                string backupPath = path + ".previous";
                try
                {
                    if (File.Exists(backupPath) && (File.GetAttributes(backupPath) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(backupPath, File.GetAttributes(backupPath) & ~FileAttributes.ReadOnly);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine($"Could not clear readonly on backup {backupPath}: {ex.Message}");
                }
                File.Replace(temporary, path, backupPath);
            }
            else
                File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not clean up temporary file {temporary}: {ex.Message}");
            }
        }
    }
}
