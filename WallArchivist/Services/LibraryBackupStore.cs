using System.IO;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record LibraryBackup(int Version, DateTimeOffset CreatedAt, Dictionary<string, JsonElement> Files);

internal sealed class LibraryBackupStore(string profile)
{
    private const int Version = 1;
    private const int MaxBackupBytes = 24 * 1024 * 1024;
    private const string Rules = "classification.rules.json";
    private const string Manual = "classification.manual.json";
    private const string DirectorySettings = "classification.directory.json";
    private const string Favorites = "favorites.json";
    private const string Metadata = "metadata.json";
    private const string Categories = "categories.json";
    private const string Groups = "groups.json";
    private const string Playlists = "playlists.json";
    private const string PlaylistContents = "playlist_contents.json";
    private const string Playback = "playback_config.json";
    private const string ThemeOverrides = WallpaperThemeOverrideStore.FileName;
    private const string ThemePresets = ThemePresetStore.FileName;
    private const string WallpaperSets = WallpaperSetStore.FileName;
    private static readonly string[] RequiredSections =
        [Rules, Manual, DirectorySettings, Favorites, Metadata, Categories, Groups, Playlists, PlaylistContents, Playback];
    private static readonly string[] Sections =
        [Rules, Manual, DirectorySettings, Favorites, Metadata, Categories, Groups, Playlists, PlaylistContents, Playback, ThemeOverrides, ThemePresets, WallpaperSets];
    private static readonly JsonSerializerOptions Json = ClassificationRules.JsonOptions;

    private sealed record PlaybackSettings(string? CurrentPlayingPlaylist = null, int PlayInterval = 300,
        string? PlayOrder = "Sequential", bool IsPlaying = false);

    public static string Summarize(LibraryBackup backup)
    {
        int works = 0, manual = 0, groups = 0, playlists = 0, favorites = 0, themeOverrides = 0, themePresets = 0, manualSets = 0, smartSets = 0;
        try
        {
            if (backup.Files.TryGetValue(Rules, out var r) && r.TryGetProperty("works", out var w) && w.ValueKind == JsonValueKind.Array)
                works = w.GetArrayLength();
            if (backup.Files.TryGetValue(Manual, out var m) && m.ValueKind == JsonValueKind.Object)
                manual = m.EnumerateObject().Count();
            if (backup.Files.TryGetValue(Groups, out var g) && g.ValueKind == JsonValueKind.Array)
                groups = g.GetArrayLength();
            if (backup.Files.TryGetValue(Playlists, out var p) && p.ValueKind == JsonValueKind.Array)
                playlists = p.GetArrayLength();
            if (backup.Files.TryGetValue(Favorites, out var f) && f.ValueKind == JsonValueKind.Array)
                favorites = f.GetArrayLength();
            if (backup.Files.TryGetValue(ThemeOverrides, out var t) && t.ValueKind == JsonValueKind.Object)
                themeOverrides = t.EnumerateObject().Count();
            if (backup.Files.TryGetValue(ThemePresets, out var tp)
                && (tp.TryGetProperty("presets", out var tpArr) || tp.TryGetProperty("Presets", out tpArr))
                && tpArr.ValueKind == JsonValueKind.Array)
                themePresets = tpArr.GetArrayLength();
            if (backup.Files.TryGetValue(WallpaperSets, out var ws))
                (manualSets, smartSets) = WallpaperSetStore.CountEntries(ws);
        }
        catch { }
        string summary = UiText.Format($"内含：{works:N0} 作品规则 · {manual:N0} 条手动标签 · {groups:N0} 个分组 · {playlists:N0} 个播放列表 · {favorites:N0} 条收藏");
        if (themeOverrides > 0)
            summary += UiText.Format($" · {themeOverrides:N0} 条壁纸主题设置");
        if (themePresets > 0)
            summary += UiText.Format($" · {themePresets:N0} 套主题预设");
        if (manualSets > 0 || smartSets > 0)
            summary += UiText.Format($" · {manualSets:N0} 个壁纸集 · {smartSets:N0} 个智能集");
        return summary;
    }

    public string[] ListAutoBackups(int limit = 10)
    {
        string dir = Path.Combine(profile, "Backups");
        if (!Directory.Exists(dir)) return [];
        try
        {
            return Directory.EnumerateFiles(dir, "before-restore-*.json")
                .Where(f => !f.EndsWith(".raw.json", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(limit)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Export(string path, string currentRules)
    {
        string target = Path.GetFullPath(path);
        if (Sections.Any(section => string.Equals(target, Path.GetFullPath(Path.Combine(profile, section)), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(UiText.Get("请将备份保存为单独的文件。"));
        Write(path, Capture(currentRules));
    }

    public LibraryBackup Capture(string currentRules)
    {
        var files = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (string name in Sections)
        {
            string path = Path.Combine(profile, name);
            string contents = name == Rules ? currentRules : File.Exists(path) ? ReadBounded(path) : DefaultSection(name);
            files[name] = Normalize(name, JsonSerializer.Deserialize<JsonElement>(contents, Json), WorkshopWallpaperReference.ForPath);
        }
        return new(Version, DateTimeOffset.UtcNow, files);
    }

    public static void Write(string path, LibraryBackup backup)
    {
        string json = JsonSerializer.Serialize(backup, Json);
        if (Encoding.UTF8.GetByteCount(json) > MaxBackupBytes) throw new InvalidDataException(UiText.Get("备份不得大于 24 MB。"));
        ClassificationStore.WriteAtomic(path, json);
    }

    public static LibraryBackup Read(string path)
    {
        var backup = JsonSerializer.Deserialize<LibraryBackup>(ReadBounded(path), Json)
            ?? throw new InvalidDataException(UiText.Get("找不到可还原的备份数据。"));
        if (backup.Version != Version || backup.CreatedAt == default || backup.Files is null
            || RequiredSections.Any(section => !backup.Files.ContainsKey(section))
            || backup.Files.Keys.Any(key => !Sections.Contains(key, StringComparer.Ordinal)))
            throw new InvalidDataException(UiText.Get("备份版本或配置项目不完整。"));
        var normalized = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (string name in Sections)
        {
            if (backup.Files.TryGetValue(name, out var element))
                normalized[name] = Normalize(name, element, WorkshopWallpaperReference.ForPath);
            else
                normalized[name] = Normalize(name, JsonSerializer.Deserialize<JsonElement>(DefaultSection(name), Json), WorkshopWallpaperReference.ForPath);
        }
        return backup with { Files = normalized };
    }

    public string Restore(LibraryBackup backup, string currentRules, IReadOnlyList<WallpaperInfo> library)
    {
        var paths = library.Where(wallpaper => wallpaper.ProjectJsonPath is { Length: > 0 })
            .GroupBy(WorkshopWallpaperReference.ForWallpaper, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().ProjectJsonPath!, StringComparer.OrdinalIgnoreCase);
        string Resolve(string reference)
        {
            if (paths.TryGetValue(reference, out string? path)) return path;
            return reference.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase)
                || reference.StartsWith("unavailable:", StringComparison.OrdinalIgnoreCase)
                ? reference : $"unavailable:{reference}";
        }
        var replacement = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in Sections)
        {
            if (backup.Files.TryGetValue(name, out var element))
            {
                Func<string, string> mapper = name == ThemeOverrides
                    ? key => ResolveThemeOverrideKey(key, paths)
                    : Resolve;
                replacement[name] = Normalize(name, element, mapper).GetRawText();
            }
        }
        var original = Sections.ToDictionary(name => name, name =>
        {
            string path = Path.Combine(profile, name);
            return File.Exists(path) ? ReadBounded(path) : null;
        });
        string rollback = Path.Combine(profile, "Backups",
            $"before-restore-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        try { Write(rollback, Capture(currentRules)); }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            // Preserve the original bytes even if damaged settings cannot form a readable backup.
            rollback = Path.ChangeExtension(rollback, ".raw.json");
            ClassificationStore.WriteAtomic(rollback, JsonSerializer.Serialize(original, Json));
        }

        var applied = new List<string>();
        try
        {
            foreach (string name in Sections)
            {
                if (!replacement.TryGetValue(name, out string? content)) continue;
                ClassificationStore.WriteAtomic(Path.Combine(profile, name), content);
                applied.Add(name);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            var rollbackErrors = new List<Exception>();
            foreach (string name in applied.AsEnumerable().Reverse())
            {
                try
                {
                    string path = Path.Combine(profile, name);
                    if (original[name] is { } text) ClassificationStore.WriteAtomic(path, text);
                    else File.Delete(path);
                }
                catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
                {
                    rollbackErrors.Add(rollbackError);
                }
            }
            if (rollbackErrors.Count > 0)
                throw new IOException(UiText.Format($"还原中断。更新前的配置包保存在 {rollback}。"), error);
            throw;
        }
        return rollback;
    }

    private static JsonElement Normalize(string name, JsonElement value, Func<string, string> map)
    {
        return name switch
        {
            Rules => SerializeRules(value),
            Manual => SerializeManual(value),
            DirectorySettings => JsonSerializer.SerializeToElement(
                ClassificationStore.NormalizeDirectorySettings(Read<ClassificationDirectorySettings>(value)), Json),
            Favorites => JsonSerializer.SerializeToElement(Read<List<string>>(value).Where(HasText)
                .Select(map).Distinct(StringComparer.OrdinalIgnoreCase)),
            Metadata => JsonSerializer.SerializeToElement(MapKeys(Read<Dictionary<string, WallpaperMetadata>>(value), map)),
            Categories => JsonSerializer.SerializeToElement(MapKeys(Read<Dictionary<string, string>>(value), map)),
            Groups or Playlists => JsonSerializer.SerializeToElement(Read<List<string>>(value).Where(HasText).Distinct()),
            PlaylistContents => SerializePlaylists(value, map),
            Playback => JsonSerializer.SerializeToElement(Read<PlaybackSettings>(value) with { IsPlaying = false }),
            ThemeOverrides => SerializeThemeOverrides(value, map),
            ThemePresets => ThemePresetStore.NormalizeDocumentJson(value),
            WallpaperSets => WallpaperSetStore.NormalizeDocumentJson(value),
            _ => throw new InvalidDataException(UiText.Get("备份含无法识别的项目。"))
        };
    }

    private static string ResolveThemeOverrideKey(string reference, Dictionary<string, string> paths)
    {
        if (reference.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
            return WallpaperThemeKey.FromDirectory(reference) ?? reference;
        if (paths.TryGetValue(reference, out string? path) && WallpaperThemeKey.FromPath(path) is { } key)
            return key;
        return WallpaperThemeKey.FromPath(reference) ?? reference;
    }

    private static JsonElement SerializeThemeOverrides(JsonElement value, Func<string, string> map)
    {
        var records = Read<Dictionary<string, WallpaperThemeOverride>>(value);
        var normalized = WallpaperThemeOverrideStore.NormalizeMap(records, k => WallpaperThemeKey.MapForBackup(map(k)));
        return JsonSerializer.SerializeToElement(normalized, Json);
    }

    private static JsonElement SerializeRules(JsonElement value)
    {
        string text = value.GetRawText();
        if (Encoding.UTF8.GetByteCount(text) > ClassificationStore.MaxRuleBytes)
            throw new InvalidDataException(UiText.Get("分类规则不得大于 8 MB。"));
        return JsonSerializer.SerializeToElement(ClassificationRules.Parse(text), Json);
    }

    private static JsonElement SerializeManual(JsonElement value)
    {
        var records = Read<Dictionary<string, WallpaperTagOverrides>>(value);
        ClassificationStore.ValidateTagOverrides(records);
        return JsonSerializer.SerializeToElement(records, Json);
    }

    private static JsonElement SerializePlaylists(JsonElement value, Func<string, string> map)
    {
        var playlists = Read<Dictionary<string, List<WallpaperInfo>>>(value);
        var result = playlists.Where(pair => HasText(pair.Key) && pair.Value is not null).ToDictionary(pair => pair.Key,
            pair => pair.Value.OfType<WallpaperInfo>().Select(wallpaper =>
            {
                string reference = WorkshopWallpaperReference.ForWallpaper(wallpaper);
                return new WallpaperInfo
                {
                    Title = wallpaper.Title, WorkshopId = wallpaper.WorkshopId,
                    ProjectJsonPath = map(reference)
                };
            }).Where(wallpaper => HasText(wallpaper.ProjectJsonPath)).Distinct().ToList());
        return JsonSerializer.SerializeToElement(result);
    }

    private static Dictionary<string, T> MapKeys<T>(Dictionary<string, T> entries, Func<string, string> map) =>
        entries.Where(pair => HasText(pair.Key) && pair.Value is not null)
            .GroupBy(pair => map(pair.Key), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.OrdinalIgnoreCase);

    private static T Read<T>(JsonElement value) where T : class => value.Deserialize<T>(Json)
        ?? throw new InvalidDataException(UiText.Get("备份项目的格式不正确。"));

    private static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);

    private static string DefaultSection(string name) => name switch
    {
        Favorites or Groups or Playlists => "[]",
        Playback => "{\"PlayInterval\":300,\"PlayOrder\":\"Sequential\",\"IsPlaying\":false}",
        ThemePresets => "{\"version\":1,\"presets\":[]}",
        _ => "{}"
    };

    private static string ReadBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxBackupBytes) throw new InvalidDataException(UiText.Get("备份不得大于 24 MB。"));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
