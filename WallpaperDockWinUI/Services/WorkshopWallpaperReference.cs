namespace WallpaperDockWinUI.Services;

internal static class WorkshopWallpaperReference
{
    public static string ForPath(string path)
    {
        var parts = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 5 && parts[^1].Equals("project.json", StringComparison.OrdinalIgnoreCase)
            && parts[^3] == "431960" && parts[^4].Equals("content", StringComparison.OrdinalIgnoreCase)
            && parts[^5].Equals("workshop", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(parts[^2], out ulong id) && id != 0)
            return $"workshop:{id}";
        return path;
    }

    public static string ForWallpaper(WallpaperInfo wallpaper)
    {
        ulong id = WorkshopSubscriptions.IdOf(wallpaper);
        return id == 0 ? ForPath(wallpaper.ProjectJsonPath ?? "") : $"workshop:{id}";
    }

    public static string ExistingKey<T>(IReadOnlyDictionary<string, T> records, string path)
    {
        string reference = ForPath(path);
        return !records.ContainsKey(path) && records.ContainsKey(reference) ? reference : path;
    }
}
