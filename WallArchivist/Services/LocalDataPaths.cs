using System.IO;

namespace WallArchivist.Services;

internal static class LocalDataPaths
{
    internal const string ProfileVariable = "WALLARCHIVIST_DATA_DIRECTORY";
    internal const string InstallationProfileFile = "WallArchivist.profile.txt";
    internal const string InstallationRecoveryFile = "WallArchivist.recovery.txt";
    internal const string LegacyInstallationProfileFile = "WallpaperDock.profile.txt";

    private static readonly Lazy<string> CurrentProfile = new(() => ResolveProfileDirectory(
        Environment.GetCommandLineArgs(),
        Environment.GetEnvironmentVariable(ProfileVariable) ?? Environment.GetEnvironmentVariable("WALLPAPERDOCK_DATA_DIRECTORY"),
        AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    private static readonly Lazy<bool> ExplicitProfileOverride = new(() => HasExplicitProfileOverride(
        Environment.GetCommandLineArgs(),
        Environment.GetEnvironmentVariable(ProfileVariable) ?? Environment.GetEnvironmentVariable("WALLPAPERDOCK_DATA_DIRECTORY")));

    private static readonly Lazy<string?> CurrentClassificationRecovery = new(() => ResolveClassificationRecoveryDirectory(
        ProfileDirectory, AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    public static string ProfileDirectory => CurrentProfile.Value;
    internal static bool IsExplicitProfileOverride => ExplicitProfileOverride.Value;
    public static string? ClassificationRecoveryDirectory => CurrentClassificationRecovery.Value;

    internal static bool HasExplicitProfileOverride(string[] arguments, string? environmentDirectory)
    {
        int option = Array.FindIndex(arguments, argument => argument.Equals("--profile", StringComparison.OrdinalIgnoreCase));
        if (option >= 0 && option + 1 < arguments.Length
            && !string.IsNullOrWhiteSpace(arguments[option + 1])
            && !arguments[option + 1].StartsWith("--", StringComparison.Ordinal))
            return true;

        return !string.IsNullOrWhiteSpace(environmentDirectory);
    }

    internal static string LegacyActiveProfilePath(string localAppData) =>
        Path.Combine(localAppData, "WallpaperDock", "active-profile.txt");

    internal static string ResolveProfileDirectory(string[] arguments, string? environmentDirectory,
        string installationDirectory, string localAppData)
    {
        int option = Array.FindIndex(arguments, argument => argument.Equals("--profile", StringComparison.OrdinalIgnoreCase));
        if (option >= 0 && option + 1 < arguments.Length
            && !string.IsNullOrWhiteSpace(arguments[option + 1])
            && !arguments[option + 1].StartsWith("--", StringComparison.Ordinal))
            return Path.GetFullPath(arguments[option + 1]);

        if (!string.IsNullOrWhiteSpace(environmentDirectory)) return Path.GetFullPath(environmentDirectory);

        return ReadProfilePath(Path.Combine(installationDirectory, InstallationProfileFile), localAppData)
            ?? ReadProfilePath(LegacyActiveProfilePath(localAppData), localAppData)
            ?? ReadProfilePath(Path.Combine(installationDirectory, LegacyInstallationProfileFile), localAppData)
            ?? Path.Combine(localAppData, AppIdentity.Name);
    }

    internal static string? ResolveClassificationRecoveryDirectory(string profileDirectory, string installationDirectory, string localAppData)
    {
        string? installedProfile = ReadProfilePath(Path.Combine(installationDirectory, InstallationProfileFile), localAppData);
        string profile = Path.TrimEndingDirectorySeparator(profileDirectory);
        if (installedProfile is null || !string.Equals(profile, Path.TrimEndingDirectorySeparator(installedProfile), StringComparison.OrdinalIgnoreCase))
            return null;

        string? recovery = ReadProfilePath(Path.Combine(installationDirectory, InstallationRecoveryFile), localAppData);
        return recovery is null || string.Equals(profile, Path.TrimEndingDirectorySeparator(recovery), StringComparison.OrdinalIgnoreCase)
            ? null : recovery;
    }

    private static string? ReadProfilePath(string path, string localAppData)
    {
        if (!File.Exists(path)) return null;
        try
        {
            string directory = File.ReadAllText(path).Trim();
            return directory.Length > 0 ? Path.GetFullPath(directory, localAppData) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read the profile path at {path}: {error.Message}");
            return null;
        }
    }
}
