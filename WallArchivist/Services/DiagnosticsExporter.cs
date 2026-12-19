using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal sealed record DiagnosticsMonitorSnapshot(
    int Index,
    int Width,
    int Height,
    int DpiPercent,
    bool IsPrimary);

internal sealed record DiagnosticsModelStatus(
    string FileName,
    bool Present,
    long SizeBytes);

internal sealed record DiagnosticsSnapshot(
    string AppVersion,
    string Architecture,
    string RuntimeVersion,
    string OsDescription,
    string OsBuild,
    AppInstallMode InstallMode,
    string InstallDirectory,
    string ProfileDirectory,
    bool WallGlassPresent,
    bool WallGlassAvailable,
    string WindowFinish,
    bool LowMemoryMode,
    bool AutoCheckUpdates,
    DateTimeOffset? LastUpdateCheckUtc,
    int LibraryWallpaperCount,
    IReadOnlyList<DiagnosticsMonitorSnapshot> Monitors,
    IReadOnlyList<DiagnosticsModelStatus> BundledModels,
    string? RecentCrashTail);

internal static class DiagnosticsExporter
{
    internal const int MaxCrashLogBytes = 64 * 1024;
    internal const string CrashLogFileName = "last-crash.log";

    private static readonly Regex WindowsUsersPathRegex = new(
        @"(?<prefix>(?:[A-Za-z]:)?[\\/]+Users[\\/]+)(?<user>[^\\/\r\n\t""'<>|]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] BundledModelFiles =
    [
        LocalVisionModels.AnimeFaceModelFile,
        LocalVisionModels.HumanFaceModelFile,
        LocalVisionModels.VisualEncoderModelFile,
        LocalVisionModels.SceneryBankFile,
        LocalVisionModels.VibeBankFile
    ];

    internal static string DefaultCrashLogPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppIdentity.Name,
            CrashLogFileName);

    internal static void WriteBoundedCrashLog(
        string source,
        Exception? exception,
        string? rawMessage = null,
        string? overrideLogPath = null,
        string? userProfileOverride = null,
        string? userNameOverride = null)
    {
        try
        {
            var sb = new StringBuilder(2048);
            sb.AppendLine($"TimestampUTC: {DateTimeOffset.UtcNow:O}");
            sb.AppendLine($"AppVersion: {AppUpdateService.GetCurrentVersion()} ({RuntimeInformation.ProcessArchitecture})");
            sb.AppendLine($"OS: {RuntimeInformation.OSDescription}");
            sb.AppendLine($"Source: {source}");
            if (!string.IsNullOrWhiteSpace(rawMessage))
                sb.AppendLine($"Message: {rawMessage}");
            if (exception is not null)
            {
                sb.AppendLine($"ExceptionType: {exception.GetType().FullName}");
                sb.AppendLine(exception.ToString());
            }

            string sanitized = SanitizeText(sb.ToString(), userProfileOverride, userNameOverride);
            byte[] payload = TruncateUtf8Bytes(sanitized, MaxCrashLogBytes);

            string primaryPath = !string.IsNullOrWhiteSpace(overrideLogPath)
                ? overrideLogPath
                : DefaultCrashLogPath;

            if (TryWriteBytes(primaryPath, payload))
                return;

            // Non-blocking fallback when primary path is unavailable
            if (string.IsNullOrWhiteSpace(overrideLogPath))
            {
                string fallback = Path.Combine(Path.GetTempPath(), $"{AppIdentity.Name}-{CrashLogFileName}");
                _ = TryWriteBytes(fallback, payload);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Crash logger failed safely: {ex.Message}");
        }
    }

    internal static string? ReadCrashLogTail(
        string? overrideLogPath = null,
        int maxChars = 4096,
        string? userProfileOverride = null,
        string? userNameOverride = null)
    {
        string path = !string.IsNullOrWhiteSpace(overrideLogPath) ? overrideLogPath : DefaultCrashLogPath;
        if (!File.Exists(path)) return null;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0) return null;

            int bytesToRead = (int)Math.Min(fs.Length, MaxCrashLogBytes);
            if (fs.Length > bytesToRead)
                fs.Seek(-bytesToRead, SeekOrigin.End);

            byte[] buffer = new byte[bytesToRead];
            int offset = 0;
            while (offset < bytesToRead)
            {
                int read = fs.Read(buffer, offset, bytesToRead - offset);
                if (read == 0) break;
                offset += read;
            }

            string text = Encoding.UTF8.GetString(buffer, 0, offset).Trim();
            if (text.Length > maxChars)
                text = "…\n" + text[^maxChars..];

            return SanitizeText(text, userProfileOverride, userNameOverride);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string SanitizeText(string? input, string? userProfileOverride = null, string? userNameOverride = null)
    {
        if (string.IsNullOrEmpty(input)) return "";
        string result = input;

        string userProfile = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string userName = userNameOverride ?? Environment.UserName;

        // 1. Scrub exact %USERPROFILE% path (both backslash and forward-slash variants)
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string trimmed = Path.TrimEndingDirectorySeparator(userProfile.Trim());
            if (trimmed.Length >= 3)
            {
                string replacedBackslash = ReplaceProfilePrefix(trimmed, '\\');
                result = result.Replace(trimmed, replacedBackslash, StringComparison.OrdinalIgnoreCase);

                string forward = trimmed.Replace('\\', '/');
                string replacedForward = ReplaceProfilePrefix(forward, '/');
                result = result.Replace(forward, replacedForward, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 2. Scrub any Windows \Users\<name> or /Users/<name> path segment
        result = WindowsUsersPathRegex.Replace(result, "${prefix}<USER>");

        // 3. Scrub Windows username occurrences (case-insensitive) safely
        if (!string.IsNullOrWhiteSpace(userName) && userName.Trim().Length >= 2)
        {
            string trimmedUser = userName.Trim();
            string escaped = Regex.Escape(trimmedUser);

            // Scrub DOMAIN\username, \username\, /username/, and standalone word-boundary occurrences
            result = Regex.Replace(
                result,
                $@"(?i)(?<![A-Za-z0-9_]){escaped}(?![A-Za-z0-9_])",
                "<USER>",
                RegexOptions.CultureInvariant);
        }

        return result;
    }

    internal static DiagnosticsSnapshot CaptureSnapshot(
        int libraryWallpaperCount,
        IReadOnlyList<DiagnosticsMonitorSnapshot> monitors,
        AppearanceSettings settings,
        string? appDirectory = null,
        string? profileDirectory = null,
        string? modelsDirectory = null,
        string? crashLogPath = null)
    {
        string appDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory ?? AppContext.BaseDirectory));
        string profDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileDirectory ?? LocalDataPaths.ProfileDirectory));
        bool wallGlassPresent = File.Exists(Path.Combine(appDir, "wall_glass.dll"));
        bool wallGlassAvailable = wallGlassPresent
            && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            && RuntimeInformation.ProcessArchitecture == Architecture.X64;

        var models = new List<DiagnosticsModelStatus>(BundledModelFiles.Length);
        foreach (string file in BundledModelFiles)
        {
            string path = LocalVisionModels.ResolvePath(file, modelsDirectory);
            if (File.Exists(path))
            {
                long size = 0;
                try { size = new FileInfo(path).Length; } catch (IOException) { }
                models.Add(new DiagnosticsModelStatus(file, true, size));
            }
            else
            {
                models.Add(new DiagnosticsModelStatus(file, false, 0));
            }
        }

        var osVer = Environment.OSVersion.Version;
        string osBuild = $"{osVer.Major}.{osVer.Minor}.{osVer.Build}";

        return new DiagnosticsSnapshot(
            AppVersion: AppUpdateService.GetCurrentVersion().ToString(),
            Architecture: RuntimeInformation.ProcessArchitecture.ToString(),
            RuntimeVersion: RuntimeInformation.FrameworkDescription,
            OsDescription: RuntimeInformation.OSDescription.Trim(),
            OsBuild: osBuild,
            InstallMode: AppUpdateService.DetectInstallMode(appDir),
            InstallDirectory: appDir,
            ProfileDirectory: profDir,
            WallGlassPresent: wallGlassPresent,
            WallGlassAvailable: wallGlassAvailable,
            WindowFinish: settings.Finish.ToString(),
            LowMemoryMode: settings.LowMemory,
            AutoCheckUpdates: settings.AutoCheckUpdates,
            LastUpdateCheckUtc: AppUpdateService.ReadLastSilentCheckUtc(profDir),
            LibraryWallpaperCount: Math.Max(0, libraryWallpaperCount),
            Monitors: monitors,
            BundledModels: models,
            RecentCrashTail: ReadCrashLogTail(crashLogPath));
    }

    internal static DiagnosticsMonitorSnapshot CreateMonitorSnapshot(
        int index,
        int x,
        int y,
        int width,
        int height,
        bool isPrimary)
    {
        int dpiPct = QueryMonitorDpiPercent(
            x + Math.Max(1, width / 2),
            y + Math.Max(1, height / 2));
        return new DiagnosticsMonitorSnapshot(
            Index: index,
            Width: width,
            Height: height,
            DpiPercent: dpiPct,
            IsPrimary: isPrimary);
    }

    internal static string BuildReport(
        DiagnosticsSnapshot snapshot,
        string? userProfileOverride = null,
        string? userNameOverride = null)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("=== WallArchivist Diagnostics Report (Privacy-Sanitized) ===");
        sb.AppendLine($"GeneratedUTC: {DateTimeOffset.UtcNow:O}");
        sb.AppendLine($"AppVersion: v{snapshot.AppVersion} ({snapshot.Architecture})");
        sb.AppendLine($"InstallMode: {snapshot.InstallMode}");
        sb.AppendLine($"InstallPath: {snapshot.InstallDirectory}");
        sb.AppendLine($"ProfilePath: {snapshot.ProfileDirectory}");
        sb.AppendLine($"OS: {snapshot.OsDescription} (Build {snapshot.OsBuild})");
        sb.AppendLine($"Runtime: {snapshot.RuntimeVersion}");
        sb.AppendLine($"WindowFinish: {snapshot.WindowFinish} (LowMemory={snapshot.LowMemoryMode})");
        sb.AppendLine($"WallGlassDll: {(snapshot.WallGlassAvailable ? "Present & Available" : snapshot.WallGlassPresent ? "Present (Unsupported OS/Arch)" : "Not Present")}");
        sb.AppendLine($"AutoCheckUpdates: {snapshot.AutoCheckUpdates} (LastCheckUTC={(snapshot.LastUpdateCheckUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "Never")})");
        sb.AppendLine($"LibraryItemCount: {snapshot.LibraryWallpaperCount} (count only; no titles, tags, or filenames included)");

        sb.AppendLine();
        sb.AppendLine($"[Displays ({snapshot.Monitors.Count})]");
        if (snapshot.Monitors.Count == 0)
        {
            sb.AppendLine("  (none detected)");
        }
        else
        {
            foreach (var m in snapshot.Monitors)
            {
                string primary = m.IsPrimary ? " [Primary]" : "";
                sb.AppendLine($"  Display #{m.Index}{primary}: {m.Width}x{m.Height} @ {m.DpiPercent}% DPI");
            }
        }

        sb.AppendLine();
        sb.AppendLine("[Bundled ONNX Models]");
        foreach (var model in snapshot.BundledModels)
        {
            string status = model.Present
                ? $"Present ({FormatBytes(model.SizeBytes)})"
                : "Missing";
            sb.AppendLine($"  {model.FileName}: {status}");
        }

        sb.AppendLine();
        sb.AppendLine("[Recent Crash Log Tail]");
        if (string.IsNullOrWhiteSpace(snapshot.RecentCrashTail))
        {
            sb.AppendLine("  (no crash log recorded)");
        }
        else
        {
            sb.AppendLine(snapshot.RecentCrashTail);
        }

        // Defense-in-depth: sanitize the entire final report text before returning.
        return SanitizeText(sb.ToString(), userProfileOverride, userNameOverride);
    }

    private static string ReplaceProfilePrefix(string profilePath, char sep)
    {
        int lastSep = profilePath.LastIndexOf(sep);
        return lastSep >= 0 ? profilePath[..(lastSep + 1)] + "<USER>" : "<USER>";
    }

    private static byte[] TruncateUtf8Bytes(string text, int maxBytes)
    {
        byte[] raw = Encoding.UTF8.GetBytes(text);
        if (raw.Length <= maxBytes) return raw;

        const string suffix = "\n[truncated at 64 KB]";
        byte[] suffixBytes = Encoding.UTF8.GetBytes(suffix);
        int limit = Math.Max(0, maxBytes - suffixBytes.Length);

        // Back up cleanly to a UTF-8 lead byte boundary so we never split a multibyte sequence.
        while (limit > 0 && (raw[limit] & 0b1100_0000) == 0b1000_0000)
            limit--;

        byte[] bounded = new byte[limit + suffixBytes.Length];
        Buffer.BlockCopy(raw, 0, bounded, 0, limit);
        Buffer.BlockCopy(suffixBytes, 0, bounded, limit, suffixBytes.Length);
        return bounded;
    }

    private static bool TryWriteBytes(string path, byte[] bytes)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    private static int QueryMonitorDpiPercent(int x, int y)
    {
        if (!OperatingSystem.IsWindows()) return 100;
        try
        {
            nint hMonitor = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
            if (hMonitor != 0 && GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 48)
                return (int)Math.Round(dpiX * 100.0 / 96.0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return 100;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
