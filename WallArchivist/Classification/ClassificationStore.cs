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
    private readonly string _rulesPath = Path.Combine(directory, RulesFileName);
    private readonly string _recoveryPath = Path.Combine(directory, RulesFileName + ".last-good");
    private readonly string? _independentRecoveryPath = recoveryDirectory is null ? null : Path.Combine(recoveryDirectory, RulesFileName);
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
            try { return ReadTagOverridesFile(_manualTagsPath + ".previous"); }
            catch (Exception backupError) when (error is FileNotFoundException or DirectoryNotFoundException
                && backupError is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private static Dictionary<string, WallpaperTagOverrides> ReadTagOverridesFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var records = JsonSerializer.Deserialize<Dictionary<string, WallpaperTagOverrides>>(stream, ClassificationRules.JsonOptions)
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
        WriteAtomic(_manualTagsPath, JsonSerializer.Serialize(records, ClassificationRules.JsonOptions), keepBackup: true);

    internal ClassificationReviewQueue? ReadReviewQueue()
    {
        try
        {
            using var stream = new FileStream(_reviewQueuePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return ClassificationReviewQueue.Read(stream);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal void SaveReviewQueue(ClassificationReviewQueue queue) =>
        WriteAtomic(_reviewQueuePath, JsonSerializer.Serialize(queue, ClassificationRules.JsonOptions));

    public WorkshopCache ReadWorkshopCache()
    {
        try
        {
            if (File.Exists(_authorPath))
                return JsonSerializer.Deserialize<WorkshopCache>(File.ReadAllText(_authorPath), ClassificationRules.JsonOptions) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read Workshop author cache: {ex.Message}");
        }
        return new();
    }

    public void SaveWorkshopCache(WorkshopCache cache) =>
        WriteAtomic(_authorPath, JsonSerializer.Serialize(cache, ClassificationRules.JsonOptions));

    public ClassificationDirectorySettings ReadDirectorySettings()
    {
        try
        {
            if (File.Exists(_directorySettingsPath) && JsonSerializer.Deserialize<ClassificationDirectorySettings>(
                    File.ReadAllText(_directorySettingsPath), ClassificationRules.JsonOptions) is { } settings)
                return NormalizeDirectorySettings(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read classification directory settings: {ex.Message}");
        }
        return new([], [], []);
    }

    internal static ClassificationDirectorySettings NormalizeDirectorySettings(ClassificationDirectorySettings settings)
    {
        var groupings = (settings.Groupings ?? []).Where(pair => pair.Key >= 0 && Enum.IsDefined(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var hidden = (settings.HiddenFolders ?? []).OfType<HiddenClassificationFolder>()
            .Where(entry => Enum.IsDefined(entry.Key.Kind) && entry.Key.Id is not null && !string.IsNullOrWhiteSpace(entry.Name))
            .DistinctBy(entry => entry.Key).ToArray();
        var covers = (settings.Covers ?? []).OfType<ClassificationFolderCover>()
            .Where(cover => cover.Path is { Length: > 0 } && !string.IsNullOrWhiteSpace(cover.WallpaperIdentity)
                && cover.Path.All(key => Enum.IsDefined(key.Kind) && key.Id is not null)).ToArray();
        return new(groupings, hidden, covers)
        {
            SortRules = GallerySortRule.Normalize(settings.SortRules),
            SavedViews = SavedGalleryView.Normalize(settings.SavedViews),
            SceneryShortcut = SceneryShortcut.Normalize(settings.SceneryShortcut),
            DisplayPrefixes = WallpaperDisplayPrefixSettings.Normalize(settings.DisplayPrefixes)
        };
    }

    public void SaveDirectorySettings(ClassificationDirectorySettings settings) =>
        WriteAtomic(_directorySettingsPath, JsonSerializer.Serialize(settings, ClassificationRules.JsonOptions));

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
                File.Replace(temporary, path, path + ".previous");
            else
                File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
