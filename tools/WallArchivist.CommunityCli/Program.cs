using System.Globalization;

if (CommunityCli.TryHandle(args, out int exitCode))
{
    Environment.ExitCode = exitCode;
    return;
}

Console.Error.WriteLine("Usage: WallArchivist.CommunityCli <--sanitize-submission | --validate-submission | --build-community | --validate-community | --encode-code | --decode-code> ...");
Environment.ExitCode = 2;

namespace WallArchivist.Services
{
    public interface ISteamLibraryService
    {
        List<string> GetAllSteamLibraryPaths();
        string? GetSteamPath();
    }

    internal static class WorkshopSubscriptions
    {
        public static ulong IdOf(WallpaperInfo wallpaper) =>
            ulong.TryParse(wallpaper.WorkshopId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : 0;
    }
}
