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

    internal static class WallpaperUsageKey
    {
        public static string? Normalize(string? rawKeyOrPath, string? workshopId = null)
        {
            if (!string.IsNullOrWhiteSpace(workshopId))
            {
                string trimmedId = workshopId.Trim();
                if (trimmedId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
                    trimmedId = trimmedId["workshop:".Length..].Trim();
                if (ulong.TryParse(trimmedId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsedId) && parsedId != 0)
                    return $"workshop:{parsedId}";
            }

            if (string.IsNullOrWhiteSpace(rawKeyOrPath)) return null;
            string trimmed = rawKeyOrPath.Trim();
            if (trimmed.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
            {
                string idPart = trimmed["workshop:".Length..].Trim();
                return ulong.TryParse(idPart, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) && parsed != 0
                    ? $"workshop:{parsed}"
                    : null;
            }
            if (trimmed.StartsWith("local:", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("unavailable:", StringComparison.OrdinalIgnoreCase))
                return trimmed;

            string reference = WorkshopWallpaperReference.ForPath(trimmed);
            return string.IsNullOrWhiteSpace(reference) ? null : reference;
        }
    }
}
