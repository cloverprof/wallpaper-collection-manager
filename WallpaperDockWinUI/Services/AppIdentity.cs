namespace WallpaperDockWinUI.Services;

internal static class AppIdentity
{
    public const string Name = "WallArchivist";
    public static string Version => typeof(AppIdentity).Assembly.GetName().Version?.ToString(3) ?? "";
}
