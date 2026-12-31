using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class SmokeLaunchOptionsChecks
{
    public static void Run(Action<bool, string> check)
    {
        var noArgs = SmokeLaunchOptions.Parse([], hasExplicitProfileOverride: true);
        check(noArgs.ScreenshotPath is null && !noArgs.NoFocusSteal,
            "SmokeLaunchOptions: empty args keep smoke mode disabled");

        string sample = Path.Combine("temp", "shot.png");
        var blockedWithoutProfile = SmokeLaunchOptions.Parse(
            ["--smoke-screenshot", sample], hasExplicitProfileOverride: false);
        check(blockedWithoutProfile.ScreenshotPath is null && !blockedWithoutProfile.NoFocusSteal,
            "SmokeLaunchOptions: refuses --smoke-screenshot without explicit --profile override");

        var parsed = SmokeLaunchOptions.Parse(
            ["WallArchivist.exe", "--profile", @"C:\temp\p", "--smoke-screenshot", $"\"{sample}\""],
            hasExplicitProfileOverride: true);
        check(parsed.ScreenshotPath == Path.GetFullPath(sample) && parsed.NoFocusSteal,
            "SmokeLaunchOptions: parses quoted --smoke-screenshot path and enforces NoFocusSteal");

        var flagValue = SmokeLaunchOptions.Parse(
            ["--smoke-screenshot", "--windowed"],
            hasExplicitProfileOverride: true);
        check(flagValue.ScreenshotPath is null && !flagValue.NoFocusSteal,
            "SmokeLaunchOptions: ignores flag-like token after --smoke-screenshot");

        var missingValue = SmokeLaunchOptions.Parse(
            ["--smoke-screenshot"],
            hasExplicitProfileOverride: true);
        check(missingValue.ScreenshotPath is null && !missingValue.NoFocusSteal,
            "SmokeLaunchOptions: ignores trailing --smoke-screenshot with no value");

        var noFocusOnly = SmokeLaunchOptions.Parse(
            ["--no-focus-steal"],
            hasExplicitProfileOverride: true);
        check(noFocusOnly.ScreenshotPath is null && noFocusOnly.NoFocusSteal,
            "SmokeLaunchOptions: enables --no-focus-steal independently with explicit profile");

        var noFocusWithoutProfile = SmokeLaunchOptions.Parse(
            ["--no-focus-steal"],
            hasExplicitProfileOverride: false);
        check(!noFocusWithoutProfile.NoFocusSteal,
            "SmokeLaunchOptions: ignores --no-focus-steal without explicit profile override");

        Console.WriteLine("SmokeLaunchOptions checks passed.");
    }
}
