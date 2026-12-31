using System.IO;

namespace WallArchivist.Services;

internal sealed record SmokeLaunchOptions(string? ScreenshotPath, bool NoFocusSteal)
{
    internal const string ScreenshotArgument = "--smoke-screenshot";
    internal const string NoFocusStealArgument = "--no-focus-steal";

    private static readonly Lazy<SmokeLaunchOptions> LazyCurrent = new(() =>
        Parse(Environment.GetCommandLineArgs(), LocalDataPaths.IsExplicitProfileOverride));

    internal static SmokeLaunchOptions Current => LazyCurrent.Value;

    internal static SmokeLaunchOptions Parse(string[]? arguments, bool hasExplicitProfileOverride)
    {
        if (!hasExplicitProfileOverride || arguments is null || arguments.Length == 0)
            return new SmokeLaunchOptions(null, false);

        string? screenshotPath = null;
        bool noFocusSteal = false;

        for (int i = 0; i < arguments.Length; i++)
        {
            string token = arguments[i];
            if (token.Equals(NoFocusStealArgument, StringComparison.OrdinalIgnoreCase))
            {
                noFocusSteal = true;
                continue;
            }

            if (token.Equals(ScreenshotArgument, StringComparison.OrdinalIgnoreCase)
                && i + 1 < arguments.Length)
            {
                string candidate = arguments[i + 1].Trim().Trim('"');
                if (candidate.Length > 0 && !candidate.StartsWith("--", StringComparison.Ordinal))
                {
                    try
                    {
                        screenshotPath = Path.GetFullPath(candidate);
                        noFocusSteal = true;
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        System.Diagnostics.Debug.WriteLine($"Ignoring invalid {ScreenshotArgument} path: {ex.Message}");
                    }
                    i++;
                }
            }
        }

        return new SmokeLaunchOptions(screenshotPath, noFocusSteal);
    }
}
