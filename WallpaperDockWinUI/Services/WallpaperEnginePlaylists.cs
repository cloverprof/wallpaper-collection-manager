using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallpaperDockWinUI.Classification;

namespace WallpaperDockWinUI.Services;

internal sealed record EnginePlaylist(string Name, bool CloudManaged);
internal sealed record EnginePlaylistAddition(int Added, int AlreadyPresent, int Unavailable);

internal sealed class WallpaperEnginePlaylists
{
    private readonly string _directory;
    private readonly string _path;

    public WallpaperEnginePlaylists(string? engineExecutable)
    {
        if (string.IsNullOrEmpty(engineExecutable) || !File.Exists(engineExecutable))
            throw new InvalidOperationException("未找到 Wallpaper Engine。");
        _directory = Path.GetDirectoryName(engineExecutable)!;
        _path = Path.Combine(_directory, "config.json");
    }

    public IReadOnlyList<EnginePlaylist> ReadPlaylists()
    {
        var (_, browser) = ReadConfig();
        return ReadPlaylistArray(browser, create: false).OfType<JsonObject>()
            .Select(node => (Name: GetText(node["name"]), CloudManaged: IsCloudManaged(node)))
            .Where(playlist => !string.IsNullOrWhiteSpace(playlist.Name))
            .Select(playlist => new EnginePlaylist(playlist.Name!, playlist.CloudManaged))
            .OrderBy(playlist => playlist.Name).ToArray();
    }

    public EnginePlaylistAddition Add(string name, bool create, IReadOnlyList<WallpaperInfo> wallpapers)
    {
        if (IsRunning()) throw new InvalidOperationException("请先从托盘退出 Wallpaper Engine。");
        var files = wallpapers.Select(wallpaper => GetWallpaperFile(wallpaper.ProjectJsonPath)).ToArray();
        var available = files.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        int unavailable = files.Count(file => file is null);
        if (available.Length == 0) return new(0, 0, unavailable);

        var (configuration, browser) = ReadConfig();
        var playlists = ReadPlaylistArray(browser, create);
        var matching = playlists.OfType<JsonObject>().Where(item => string.Equals(GetText(item["name"]), name,
            create ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).ToArray();
        if (create && matching.Length > 0) throw new InvalidOperationException("Wallpaper Engine 已有同名播放列表。");
        if (!create && matching.Length != 1)
            throw new InvalidOperationException("播放列表已更名、删除或重名。请刷新列表后重试。");
        var playlist = create ? NewPlaylist(name) : matching[0];
        if (IsCloudManaged(playlist))
            throw new InvalidOperationException("此列表由 Wallpaper Engine 的 Steam 云同步管理，请在 Wallpaper Engine 内修改。");
        if (playlist["items"] is not JsonArray entries)
            throw new InvalidDataException("Wallpaper Engine 播放列表格式无法识别。");
        var existing = entries.Select(item => NormalizeFile(GetText(item is JsonObject detail ? detail["file"] : item)))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = available.Where(file => !existing.Contains(file)).ToArray();
        if (added.Length == 0) return new(0, available.Length, unavailable);
        foreach (string file in added) entries.Add(file);
        if (create) playlists.Add(playlist);
        if (IsRunning()) throw new InvalidOperationException("Wallpaper Engine 已重新打开，请退出后重试。");
        ClassificationStore.WriteAtomic(_path, configuration.ToJsonString(ClassificationRules.JsonOptions), keepBackup: true);
        return new(added.Length, available.Length - added.Length, unavailable);
    }

    public bool IsRunning()
    {
        foreach (string name in new[] { "wallpaper32", "wallpaper64", "wallpaperui", "ui32", "ui64" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (Process process in processes)
                {
                    string? file;
                    try { file = process.MainModule?.FileName; }
                    catch (InvalidOperationException) when (process.HasExited) { continue; }
                    catch (System.ComponentModel.Win32Exception) { return true; }
                    if (file is not null && file.StartsWith(_directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            finally
            {
                foreach (Process process in processes) process.Dispose();
            }
        }
        return false;
    }

    private (JsonObject Config, JsonObject Browser) ReadConfig()
    {
        var root = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject
            ?? throw new InvalidDataException("Wallpaper Engine 配置格式无法识别。");
        var profile = root.FirstOrDefault(entry => entry.Key.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)).Value;
        if (profile is not JsonObject settings)
            throw new InvalidDataException("请先打开 Wallpaper Engine，初始化当前 Windows 用户的配置。");
        var general = ObjectAt(settings, "general");
        return (root, ObjectAt(general, "browser"));
    }

    private static JsonObject ObjectAt(JsonObject parent, string property)
    {
        if (parent[property] is JsonObject value) return value;
        if (parent.ContainsKey(property)) throw new InvalidDataException("Wallpaper Engine 配置格式无法识别。");
        var created = new JsonObject();
        parent.Add(property, created);
        return created;
    }

    private static JsonArray ReadPlaylistArray(JsonObject browser, bool create)
    {
        if (browser["playlists"] is JsonArray lists) return lists;
        if (browser.ContainsKey("playlists")) throw new InvalidDataException("Wallpaper Engine 播放列表格式无法识别。");
        var empty = new JsonArray();
        if (create) browser.Add("playlists", empty);
        return empty;
    }

    private static JsonObject NewPlaylist(string name) => new()
    {
        ["name"] = name,
        ["syncDisabled"] = true,
        ["items"] = new JsonArray(),
        ["settings"] = new JsonObject
        {
            ["delay"] = 60, ["order"] = "random", ["mode"] = "timer", ["transition"] = "0",
            ["transitiontime"] = 1500, ["videosequence"] = false, ["updateonpause"] = false
        }
    };

    private static bool IsCloudManaged(JsonObject playlist) =>
        !(playlist["syncDisabled"] is JsonValue disabled && disabled.TryGetValue<bool>(out bool local) && local)
        && playlist["syncid"] is JsonValue id && id.TryGetValue<int>(out _);

    private static string? GetWallpaperFile(string? projectPath)
    {
        if (string.IsNullOrEmpty(projectPath) || !File.Exists(projectPath)) return null;
        try
        {
            using var project = JsonDocument.Parse(File.ReadAllText(projectPath));
            var root = project.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string directory = Path.GetDirectoryName(projectPath)!;
            string package = Path.Combine(directory, "scene.pkg");
            if (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && string.Equals(type.GetString(), "scene", StringComparison.OrdinalIgnoreCase) && File.Exists(package))
                return NormalizeFile(package);
            if (!root.TryGetProperty("file", out var file) || file.ValueKind != JsonValueKind.String
                || file.GetString() is not { Length: > 0 } relative || Path.IsPathRooted(relative))
                return null;
            string path = Path.GetFullPath(relative, directory);
            return path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                ? NormalizeFile(path) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string? GetText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? NormalizeFile(string? path) => path?.Replace('\\', '/');
}
