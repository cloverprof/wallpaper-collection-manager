using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallpaperDockWinUI.Classification;

namespace WallpaperDockWinUI.Services;

internal sealed record EnginePlaylist(string Name, bool CloudManaged);
internal sealed record EnginePlaylistAddition(int Added, int AlreadyPresent, int Unavailable);
internal sealed record EnginePlaylistSnapshot(string Name, bool CloudManaged, JsonObject Data)
{
    public JsonArray Items => (JsonArray)Data["items"]!;
}

internal sealed class WallpaperEnginePlaylists
{
    private readonly string _directory;
    private readonly string _path;
    private readonly string _writeMutexName;

    public WallpaperEnginePlaylists(string? engineExecutable)
    {
        if (string.IsNullOrEmpty(engineExecutable) || !File.Exists(engineExecutable))
            throw new InvalidOperationException(UiText.Get("未找到 Wallpaper Engine。"));
        _directory = Path.GetDirectoryName(Path.GetFullPath(engineExecutable))!;
        _path = Path.Combine(_directory, "config.json");
        _writeMutexName = @"Local\WallArchivist.Playlists-" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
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

    public EnginePlaylistSnapshot ReadPlaylist(string name)
    {
        var (_, browser) = ReadConfig();
        var playlist = FindPlaylist(ReadPlaylistArray(browser, create: false), name);
        _ = PlaylistItems(playlist);
        return new(name, IsCloudManaged(playlist), playlist);
    }

    public EnginePlaylistAddition Add(string name, bool create, IReadOnlyList<WallpaperInfo> wallpapers)
    {
        var files = wallpapers.Select(wallpaper => GetWallpaperFile(wallpaper.ProjectJsonPath)).ToArray();
        var available = files.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        int unavailable = files.Count(file => file is null);
        if (available.Length == 0) return new(0, 0, unavailable);

        return UpdateConfig(() => AppendFiles(name, create, available, unavailable));
    }

    private EnginePlaylistAddition AppendFiles(string name, bool create, string[] available, int unavailable)
    {
        var (configuration, browser) = ReadConfig();
        var playlists = ReadPlaylistArray(browser, create);
        var playlist = create ? NewPlaylist(CheckName(playlists, name)) : FindPlaylist(playlists, name);
        if (IsCloudManaged(playlist))
            throw new InvalidOperationException(UiText.Get("此列表由 Wallpaper Engine 的 Steam 云同步管理，请在 Wallpaper Engine 内修改。"));
        var entries = PlaylistItems(playlist);
        var existing = entries.Select(PlaylistItemFile).Select(NormalizeFile)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = available.Where(file => !existing.Contains(file)).ToArray();
        if (added.Length == 0) return new(0, available.Length, unavailable);
        foreach (string file in added) entries.Add(file);
        if (create) playlists.Add(playlist);
        WriteConfig(configuration);
        return new(added.Length, available.Length - added.Length, unavailable);
    }

    public string Save(EnginePlaylistSnapshot original, string name, IReadOnlyList<JsonNode?> items) =>
        UpdateConfig(() =>
        {
            var (configuration, browser) = ReadConfig();
            var playlists = ReadPlaylistArray(browser, create: original.CloudManaged);
            JsonObject playlist;
            if (original.CloudManaged)
            {
                name = CheckName(playlists, name);
                playlist = NewPlaylist(name);
                if (original.Data["settings"] is JsonObject settings) playlist["settings"] = settings.DeepClone();
                playlists.Add(playlist);
            }
            else
            {
                playlist = FindPlaylist(playlists, original.Name);
                if (IsCloudManaged(playlist) || !JsonNode.DeepEquals(PlaylistItems(playlist), original.Items))
                    throw new InvalidOperationException(UiText.Get("播放列表已在 Wallpaper Engine 中更新。请刷新后重新编辑。"));
                name = CheckName(playlists, name, playlist);
                playlist["name"] = name;
            }
            playlist["items"] = new JsonArray(items.Select(item => item?.DeepClone()).ToArray());
            WriteConfig(configuration);
            return name;
        });

    public async Task WaitForExitAsync(CancellationToken cancellation)
    {
        while (IsRunning()) await Task.Delay(350, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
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

    private T UpdateConfig<T>(Func<T> update)
    {
        using var mutex = new Mutex(false, _writeMutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new TimeoutException(UiText.Get("另一个操作正在保存播放列表。请稍后重试。"));
        }
        catch (AbandonedMutexException)
        {
            // Ownership has already transferred. Read the atomic file again before updating it.
        }
        try
        {
            if (IsRunning()) throw new InvalidOperationException(UiText.Get("请先从托盘退出 Wallpaper Engine。"));
            return update();
        }
        finally { mutex.ReleaseMutex(); }
    }

    private void WriteConfig(JsonObject configuration)
    {
        string text = configuration.ToJsonString(ClassificationRules.JsonOptions);
        if (IsRunning()) throw new InvalidOperationException(UiText.Get("Wallpaper Engine 已重新打开，请退出后重试。"));
        ClassificationStore.WriteAtomic(_path, text, keepBackup: true);
    }

    private (JsonObject Config, JsonObject Browser) ReadConfig()
    {
        var root = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject
            ?? throw new InvalidDataException(UiText.Get("Wallpaper Engine 配置格式无法识别。"));
        var profile = root.FirstOrDefault(entry => entry.Key.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)).Value;
        if (profile is not JsonObject settings)
            throw new InvalidDataException(UiText.Get("请先打开 Wallpaper Engine，初始化当前 Windows 用户的配置。"));
        var general = ObjectAt(settings, "general");
        return (root, ObjectAt(general, "browser"));
    }

    private static JsonObject ObjectAt(JsonObject parent, string property)
    {
        if (parent[property] is JsonObject value) return value;
        if (parent.ContainsKey(property)) throw new InvalidDataException(UiText.Get("Wallpaper Engine 配置格式无法识别。"));
        var created = new JsonObject();
        parent.Add(property, created);
        return created;
    }

    private static JsonArray ReadPlaylistArray(JsonObject browser, bool create)
    {
        if (browser["playlists"] is JsonArray lists) return lists;
        if (browser.ContainsKey("playlists")) throw new InvalidDataException(UiText.Get("Wallpaper Engine 播放列表格式无法识别。"));
        var empty = new JsonArray();
        if (create) browser.Add("playlists", empty);
        return empty;
    }

    private static JsonObject FindPlaylist(JsonArray playlists, string name)
    {
        var matching = playlists.OfType<JsonObject>()
            .Where(item => string.Equals(GetText(item["name"]), name, StringComparison.Ordinal)).Take(2).ToArray();
        return matching.Length == 1 ? matching[0]
            : throw new InvalidOperationException(UiText.Get("播放列表已更名、删除或重名。请刷新列表后重试。"));
    }

    private static string CheckName(JsonArray playlists, string name, JsonObject? editing = null)
    {
        if (string.Equals(GetText(editing?["name"]), name, StringComparison.Ordinal)) return name;
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException(UiText.Get("请输入播放列表名称。"));
        if (playlists.OfType<JsonObject>().Any(item => !ReferenceEquals(item, editing)
            && string.Equals(GetText(item["name"]), name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(UiText.Get("Wallpaper Engine 已有同名播放列表。"));
        return name;
    }

    private static JsonArray PlaylistItems(JsonObject playlist) => playlist["items"] as JsonArray
        ?? throw new InvalidDataException(UiText.Get("Wallpaper Engine 播放列表格式无法识别。"));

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
        && playlist["syncid"] is JsonValue id
        && (id.TryGetValue<long>(out _) || !string.IsNullOrWhiteSpace(GetText(id)));

    internal static string? PlaylistItemFile(JsonNode? item) =>
        GetText(item is JsonObject detail ? detail["file"] : item);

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
