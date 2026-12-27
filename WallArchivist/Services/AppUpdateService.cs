using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal enum AppInstallMode
{
    Portable,
    Installed
}

internal readonly record struct AppSemVer(int Major, int Minor, int Patch, string Prerelease = "") : IComparable<AppSemVer>
{
    private static readonly Regex Pattern = new(
        @"^[vV]?(?<maj>0|[1-9]\d*)\.(?<min>0|[1-9]\d*)\.(?<pat>0|[1-9]\d*)(?:\.(?<rev>0|[1-9]\d*))?(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    internal static bool TryParse(string? raw, out AppSemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (trimmed.Length > 64) return false;

        var match = Pattern.Match(trimmed);
        if (!match.Success) return false;

        if (!int.TryParse(match.Groups["maj"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            || !int.TryParse(match.Groups["min"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minor)
            || !int.TryParse(match.Groups["pat"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int patch))
            return false;

        // Assembly 4-part versions like 0.7.0.0 are tolerated when 4th segment is 0; non-zero 4th segment is rejected for strict SemVer.
        if (match.Groups["rev"].Success && match.Groups["rev"].Value != "0")
            return false;

        string pre = match.Groups["pre"].Success ? match.Groups["pre"].Value : "";
        version = new AppSemVer(major, minor, patch, pre);
        return true;
    }

    public int CompareTo(AppSemVer other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        bool thisPre = IsPrerelease;
        bool otherPre = other.IsPrerelease;
        if (!thisPre && !otherPre) return 0;
        if (!thisPre && otherPre) return 1;  // 1.0.0 > 1.0.0-beta.1
        if (thisPre && !otherPre) return -1; // 1.0.0-beta.1 < 1.0.0

        string[] a = Prerelease.Split('.');
        string[] b = other.Prerelease.Split('.');
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            if (string.Equals(a[i], b[i], StringComparison.Ordinal)) continue;
            bool aNum = long.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out long aVal);
            bool bNum = long.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out long bVal);
            if (aNum && bNum) return aVal.CompareTo(bVal);
            if (aNum) return -1; // Numeric identifiers have lower precedence than non-numeric
            if (bNum) return 1;
            return StringComparer.Ordinal.Compare(a[i], b[i]);
        }
        return a.Length.CompareTo(b.Length);
    }

    public static bool operator <(AppSemVer left, AppSemVer right) => left.CompareTo(right) < 0;
    public static bool operator >(AppSemVer left, AppSemVer right) => left.CompareTo(right) > 0;
    public static bool operator <=(AppSemVer left, AppSemVer right) => left.CompareTo(right) <= 0;
    public static bool operator >=(AppSemVer left, AppSemVer right) => left.CompareTo(right) >= 0;

    public override string ToString() => IsPrerelease
        ? $"{Major}.{Minor}.{Patch}-{Prerelease}"
        : $"{Major}.{Minor}.{Patch}";
}

internal sealed record AppReleaseAsset(string Name, string DownloadUrl, long SizeBytes);

internal sealed record AppReleaseInfo(
    string TagName,
    AppSemVer Version,
    string Name,
    string Body,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    AppReleaseAsset? PortableZipAsset,
    AppReleaseAsset? PortableZipSha256Asset,
    AppReleaseAsset? InstallerAsset,
    AppReleaseAsset? InstallerSha256Asset)
{
    internal bool HasPortablePayload => PortableZipAsset is not null && PortableZipSha256Asset is not null;
    internal bool HasInstallerPayload => InstallerAsset is not null && InstallerSha256Asset is not null;
}

internal sealed record AppUpdateCheckResult(
    AppSemVer CurrentVersion,
    AppReleaseInfo? LatestRelease,
    bool UpdateAvailable,
    bool Failed,
    string? ErrorMessage);

internal sealed record AppUpdateProgress(string Stage, double? Percent);

internal static class AppUpdateService
{
    internal const string LatestReleaseApiUrl = "https://api.github.com/repos/cloverprof/wallpaper-collection-manager/releases/latest";
    internal const string ReleasesPageUrl = "https://github.com/cloverprof/wallpaper-collection-manager/releases/latest";
    internal const string QuarkMirrorUrl = "https://pan.quark.cn/s/12e0425b6c56";
    internal const string InnoUninstallSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F6E2A5C-7D4B-4E91-9A3C-5B1D2E8F4A60}_is1";
    internal const string LastCheckFileName = "update-check.txt";

    internal static readonly TimeSpan SilentCheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShaDownloadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PackageDownloadTimeout = TimeSpan.FromMinutes(10);

    private const int MaxReleaseJsonBytes = 512 * 1024;
    private const int MaxShaFileBytes = 64 * 1024;
    private const long MaxDownloadBytes = 1024L * 1024 * 1024; // 1 GB safety cap
    internal const int MaxZipEntries = 5000;
    internal const long MaxZipTotalBytes = 1536L * 1024 * 1024; // 1.5 GB uncompressed cap

    internal static readonly string[] PreservedFileNames =
    [
        "wall_glass.dll",
        LocalDataPaths.InstallationProfileFile,
        LocalDataPaths.InstallationRecoveryFile,
        LocalDataPaths.LegacyInstallationProfileFile
    ];

    internal static readonly string[] ProtectedDirectoryNames =
    [
        "Library",
        "Backups",
        "AutoBackup"
    ];

    private static readonly string[] TrustedDownloadHosts =
    [
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    ];

    private static readonly Lazy<HttpClient> SharedClient = new(CreateHttpClient);

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"WallArchivist/{GetCurrentVersion()}");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    internal static AppSemVer GetCurrentVersion()
    {
        var assembly = typeof(AppIdentity).Assembly;
        string? infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (AppSemVer.TryParse(infoVer, out var parsedInfo))
            return parsedInfo;

        if (AppSemVer.TryParse(AppIdentity.Version, out var parsedIdentity))
            return parsedIdentity;

        var v = assembly.GetName().Version;
        return v is not null ? new AppSemVer(v.Major, v.Minor, Math.Max(0, v.Build)) : new AppSemVer(0, 7, 0);
    }

    internal static AppInstallMode DetectInstallMode(string? appDirectory = null)
    {
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory ?? AppContext.BaseDirectory));
        if (File.Exists(Path.Combine(dir, "unins000.exe")))
            return AppInstallMode.Installed;

        if (OperatingSystem.IsWindows())
        {
            if (MatchesUninstallRegistryLocation(RegistryHive.CurrentUser, dir)
                || MatchesUninstallRegistryLocation(RegistryHive.LocalMachine, dir))
                return AppInstallMode.Installed;
        }

        return AppInstallMode.Portable;
    }

    private static bool MatchesUninstallRegistryLocation(RegistryHive hive, string appDir)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var subKey = baseKey.OpenSubKey(InnoUninstallSubKey);
            string? location = subKey?.GetValue("InstallLocation") as string;
            if (string.IsNullOrWhiteSpace(location)) return false;
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location.Trim()));
            return string.Equals(normalized, appDir, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return false;
        }
    }

    internal static DateTimeOffset? ReadLastSilentCheckUtc(string profileDirectory)
    {
        string path = Path.Combine(profileDirectory, LastCheckFileName);
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (fs.Length == 0 || fs.Length > 128) return null;
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string raw = reader.ReadToEnd().Trim();
            return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool ShouldRunSilentCheck(string profileDirectory, DateTimeOffset? nowUtc = null)
    {
        var last = ReadLastSilentCheckUtc(profileDirectory);
        if (last is null) return true;
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var elapsed = now - last.Value;
        return elapsed < TimeSpan.Zero || elapsed >= SilentCheckInterval;
    }

    internal static void RecordSilentCheckAttempt(string profileDirectory, DateTimeOffset? nowUtc = null)
    {
        try
        {
            string path = Path.Combine(profileDirectory, LastCheckFileName);
            string text = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            ClassificationStore.WriteAtomic(path, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Could not save update check timestamp: {ex.Message}");
        }
    }

    internal static async Task<AppUpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var current = GetCurrentVersion();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CheckTimeout);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var resp = await SharedClient.Value.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == (HttpStatusCode)429)
            {
                return new AppUpdateCheckResult(current, null, false, true,
                    UiText.Get("GitHub 请求达到速率限制，请稍后重试或使用夸克网盘高速镜像。"));
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(current, null, false, true,
                    UiText.Format($"检查更新失败（HTTP {(int)resp.StatusCode}），可使用夸克网盘镜像或稍后重试。"));
            }

            string json = await ReadBoundedStringAsync(resp.Content, MaxReleaseJsonBytes, timeoutCts.Token).ConfigureAwait(false);
            var release = ParseLatestReleaseJson(json);
            if (release is null)
            {
                return new AppUpdateCheckResult(current, null, false, true,
                    UiText.Get("无法解析发布版本信息。"));
            }

            bool available = release.Version > current;
            return new AppUpdateCheckResult(current, release, available, false, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AppUpdateCheckResult(current, null, false, true,
                UiText.Get("连接 GitHub 超时，可改用夸克网盘高速镜像查看更新。"));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException)
        {
            Debug.WriteLine($"App update check failed: {ex.Message}");
            return new AppUpdateCheckResult(current, null, false, true,
                UiText.Get("当前无法连接更新服务器，请检查网络或使用夸克网盘镜像。"));
        }
    }

    internal static AppReleaseInfo? ParseLatestReleaseJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxReleaseJsonBytes)
            return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
            return null;

        string tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString()?.Trim() ?? "" : "";
        if (!AppSemVer.TryParse(tagName, out var version))
            return null;

        string name = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString()?.Trim() ?? tagName : tagName;
        string body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
        string htmlUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString()?.Trim() ?? ReleasesPageUrl : ReleasesPageUrl;
        if (!IsTrustedHttpsUrl(htmlUrl))
            htmlUrl = ReleasesPageUrl;

        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(pubProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            publishedAt = dt;

        var assets = new List<AppReleaseAsset>();
        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string assetName = item.TryGetProperty("name", out var n) ? n.GetString()?.Trim() ?? "" : "";
                string downloadUrl = item.TryGetProperty("browser_download_url", out var u) ? u.GetString()?.Trim() ?? "" : "";
                long size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz) ? Math.Max(0, sz) : 0;
                if (assetName.Length == 0 || !IsTrustedHttpsUrl(downloadUrl)) continue;
                assets.Add(new AppReleaseAsset(assetName, downloadUrl, size));
            }
        }

        AppReleaseAsset? portableZip = assets
            .FirstOrDefault(a => a.Name.StartsWith("WallArchivist-", StringComparison.OrdinalIgnoreCase)
                && a.Name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => a.Name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase));

        AppReleaseAsset? portableSha = portableZip is not null
            ? FindMatchingSha256Asset(assets, portableZip.Name)
            : null;

        AppReleaseAsset? installer = assets
            .FirstOrDefault(a => a.Name.StartsWith("WallArchivist-Setup-", StringComparison.OrdinalIgnoreCase)
                && a.Name.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => a.Name.StartsWith("WallArchivist-Setup", StringComparison.OrdinalIgnoreCase)
                && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

        AppReleaseAsset? installerSha = installer is not null
            ? FindMatchingSha256Asset(assets, installer.Name)
            : null;

        return new AppReleaseInfo(
            tagName,
            version,
            string.IsNullOrWhiteSpace(name) ? tagName : name,
            body,
            htmlUrl,
            publishedAt,
            portableZip,
            portableSha,
            installer,
            installerSha);
    }

    private static AppReleaseAsset? FindMatchingSha256Asset(List<AppReleaseAsset> assets, string targetFileName)
    {
        return assets.FirstOrDefault(a => string.Equals(a.Name, targetFileName + ".sha256", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => string.Equals(a.Name, "sha256sums.txt", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsTrustedHttpsUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return TrustedDownloadHosts.Any(host => string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase));
    }

    internal static string FormatReleaseNotesPreview(string? body, int maxLines = 10, int maxChars = 600)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var sb = new StringBuilder();
        int lineCount = 0;
        using var reader = new StringReader(body);
        while (reader.ReadLine() is { } rawLine)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("![", StringComparison.Ordinal) || line.StartsWith("<img", StringComparison.OrdinalIgnoreCase))
                continue;

            // Lightly clean markdown headings & bold markers for crisp plain-text dialog display
            line = line.TrimStart('#', ' ').Replace("**", "", StringComparison.Ordinal);
            if (line.Length == 0) continue;

            if (lineCount >= maxLines || sb.Length + line.Length + 2 > maxChars)
            {
                if (sb.Length > 0) sb.AppendLine("…");
                break;
            }
            sb.AppendLine(line);
            lineCount++;
        }
        return sb.ToString().TrimEnd();
    }

    internal static string? ParseExpectedSha256(string? shaContent, string? targetFileName = null)
    {
        if (string.IsNullOrWhiteSpace(shaContent)) return null;
        string? firstValid = null;
        using var reader = new StringReader(shaContent);
        while (reader.ReadLine() is { } rawLine)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            string hashCandidate = parts[0].Trim();
            if (!IsHexSha256(hashCandidate)) continue;

            string normalizedHash = hashCandidate.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(targetFileName))
                return normalizedHash;

            if (parts.Length >= 2)
            {
                string listedName = parts[1].Trim().TrimStart('*');
                listedName = Path.GetFileName(listedName);
                if (string.Equals(listedName, targetFileName, StringComparison.OrdinalIgnoreCase))
                    return normalizedHash;
            }
            else
            {
                firstValid ??= normalizedHash;
            }
        }
        return firstValid;
    }

    private static bool IsHexSha256(string value)
    {
        if (value.Length != 64) return false;
        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    internal static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static async Task<bool> VerifyFileSha256Async(string filePath, string shaContent, string? targetFileName = null, CancellationToken ct = default)
    {
        string? expected = ParseExpectedSha256(shaContent, targetFileName);
        if (expected is null) return false;
        string actual = await ComputeFileSha256Async(filePath, ct).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actual),
            Encoding.ASCII.GetBytes(expected));
    }

    internal static void ExtractZipSafely(string zipPath, string destinationDir,
        int maxEntries = MaxZipEntries, long maxTotalBytes = MaxZipTotalBytes)
    {
        Directory.CreateDirectory(destinationDir);
        string destFull = Path.GetFullPath(destinationDir);
        string destPrefix = destFull.EndsWith(Path.DirectorySeparatorChar)
            ? destFull
            : destFull + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > maxEntries)
            throw new InvalidDataException($"ZIP archive exceeds entry limit ({archive.Entries.Count} > {maxEntries}).");

        // Pass 1: Validate every entry path before writing any bytes to disk (ZipSlip defense).
        var validated = new List<(ZipArchiveEntry Entry, string TargetPath, bool IsDirectory)>(archive.Entries.Count);
        foreach (var entry in archive.Entries)
        {
            string entryName = entry.FullName;
            if (string.IsNullOrEmpty(entryName))
                throw new InvalidDataException("ZIP archive contains an empty entry path.");
            if (entryName.IndexOf('\0') >= 0)
                throw new InvalidDataException($"ZIP entry contains NUL byte: {entryName}");

            string normalizedRel = entryName.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalizedRel) || normalizedRel.StartsWith("\\", StringComparison.Ordinal) || normalizedRel.Contains(':'))
                throw new InvalidDataException($"ZIP entry uses a rooted or drive-qualified path: {entryName}");

            string combined = Path.GetFullPath(Path.Combine(destFull, normalizedRel));
            bool isDir = entryName.EndsWith('/') || entryName.EndsWith('\\');
            if (!combined.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase)
                && !(isDir && string.Equals(combined, destFull, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"ZIP entry escapes extraction directory (ZipSlip blocked): {entryName}");

            validated.Add((entry, combined, isDir));
        }

        // Pass 2: Extract with real-time streaming byte counter (ZipBomb defense).
        long totalWritten = 0;
        byte[] buffer = new byte[81920];
        foreach (var (entry, targetPath, isDir) in validated)
        {
            if (isDir)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            using var entryStream = entry.Open();
            using var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
            int read;
            while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalWritten += read;
                if (totalWritten > maxTotalBytes)
                    throw new InvalidDataException($"ZIP archive exceeds maximum uncompressed size ({maxTotalBytes} bytes).");
                outStream.Write(buffer, 0, read);
            }
        }
    }

    internal static string LocateExtractedAppRoot(string extractDir)
    {
        if (File.Exists(Path.Combine(extractDir, "WallArchivist.exe")))
            return extractDir;

        foreach (string subDir in Directory.EnumerateDirectories(extractDir))
        {
            if (File.Exists(Path.Combine(subDir, "WallArchivist.exe")))
                return subDir;
        }
        throw new InvalidDataException("Update package does not contain WallArchivist.exe.");
    }

    internal static bool ShouldPreserveRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        string normalized = relativePath.Replace('/', '\\').TrimStart('\\');
        if (normalized.Length == 0) return false;

        foreach (string file in PreservedFileNames)
        {
            if (string.Equals(normalized, file, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        foreach (string dir in ProtectedDirectoryNames)
        {
            if (string.Equals(normalized, dir, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Reference C# implementation of the lossless in-place swap logic (used by unit tests and verified to match the staged PowerShell swapper).
    /// Backs up existing App binaries into <paramref name="backupDir"/>, replaces app binaries from <paramref name="payloadDir"/>,
    /// preserves wall_glass.dll / WallArchivist.profile.txt / WallArchivist.recovery.txt, and NEVER touches Library/Backups/AutoBackup.
    /// </summary>
    internal static void ApplyStagedPayload(string payloadDir, string targetAppDir, string backupDir)
    {
        Directory.CreateDirectory(targetAppDir);
        Directory.CreateDirectory(backupDir);

        // 1. Back up current App binaries (excluding protected data directories and prior update backups)
        foreach (string srcFile in EnumerateUnprotectedFiles(targetAppDir))
        {
            string rel = Path.GetRelativePath(targetAppDir, srcFile);
            string backupDest = Path.Combine(backupDir, rel);
            string? backupParent = Path.GetDirectoryName(backupDest);
            if (!string.IsNullOrEmpty(backupParent)) Directory.CreateDirectory(backupParent);
            File.Copy(srcFile, backupDest, overwrite: true);
        }

        // 2. Copy payload files while preserving existing protected files & never touching Library/Backups/AutoBackup
        try
        {
            foreach (string payloadFile in EnumerateUnprotectedFiles(payloadDir))
            {
                string rel = Path.GetRelativePath(payloadDir, payloadFile);
                string destPath = Path.Combine(targetAppDir, rel);

                if (ShouldPreserveRelativePath(rel) && File.Exists(destPath))
                    continue;

                string? destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destParent)) Directory.CreateDirectory(destParent);
                File.Copy(payloadFile, destPath, overwrite: true);
            }
        }
        catch
        {
            // Best-effort rollback from backupDir so targetAppDir is never left half-overwritten
            try
            {
                foreach (string backupFile in Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(backupDir, backupFile);
                    if (IsProtectedOrBackupSubtree(rel)) continue;
                    string destPath = Path.Combine(targetAppDir, rel);
                    string? destParent = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(destParent)) Directory.CreateDirectory(destParent);
                    File.Copy(backupFile, destPath, overwrite: true);
                }
            }
            catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"ApplyStagedPayload rollback warning: {rollbackEx.Message}");
            }
            throw;
        }
    }

    private static IEnumerable<string> EnumerateUnprotectedFiles(string rootDir)
    {
        foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.TopDirectoryOnly))
        {
            string rel = Path.GetRelativePath(rootDir, file);
            if (!IsProtectedOrBackupSubtree(rel))
                yield return file;
        }

        foreach (string subDir in Directory.EnumerateDirectories(rootDir, "*", SearchOption.TopDirectoryOnly))
        {
            string relDir = Path.GetRelativePath(rootDir, subDir);
            if (IsProtectedOrBackupSubtree(relDir))
                continue;

            foreach (string file in Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories))
                yield return file;
        }
    }

    private static bool IsProtectedOrBackupSubtree(string relativePath)
    {
        string normalized = relativePath.Replace('/', '\\').TrimStart('\\');
        foreach (string dir in ProtectedDirectoryNames)
        {
            if (string.Equals(normalized, dir, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return normalized.StartsWith("Backup-before-update-", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsUacCancelledException(Exception? ex) =>
        ex is System.ComponentModel.Win32Exception w32 && w32.NativeErrorCode == 1223;

    internal static string FormatUpdateFailureMessage(Exception ex, out bool isUserCancelled)
    {
        if (ex is OperationCanceledException)
        {
            isUserCancelled = true;
            return UiText.Get("已取消更新。");
        }
        if (IsUacCancelledException(ex))
        {
            isUserCancelled = true;
            return UiText.Get("已取消管理员授权，可随时重试更新。");
        }
        isUserCancelled = false;
        return UiText.Format($"自动更新失败：{ex.Message}");
    }

    internal static async Task<string> DownloadAndStageUpdateAsync(
        AppReleaseInfo release,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct,
        HttpClient? httpClient = null,
        AppInstallMode? installModeOverride = null,
        string? workDirOverride = null)
    {
        AppInstallMode mode = installModeOverride ?? DetectInstallMode();
        string safeTag = SanitizePathToken(release.TagName);
        string workDir = !string.IsNullOrWhiteSpace(workDirOverride)
            ? workDirOverride
            : Path.Combine(Path.GetTempPath(), $"WallArchivist-Update-{safeTag}");
        if (string.IsNullOrWhiteSpace(workDirOverride) && Directory.Exists(workDir))
        {
            try { Directory.Delete(workDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                workDir = Path.Combine(Path.GetTempPath(), $"WallArchivist-Update-{safeTag}-{DateTime.UtcNow:HHmmss}");
            }
        }
        Directory.CreateDirectory(workDir);

        // If installed via Setup and release provides WallArchivist-Setup-*.exe + SHA-256, verify & use Setup directly.
        if (mode == AppInstallMode.Installed && release.HasInstallerPayload)
        {
            var installer = release.InstallerAsset!;
            var installerSha = release.InstallerSha256Asset!;
            string exePath = Path.Combine(workDir, Path.GetFileName(installer.Name));

            progress?.Report(new AppUpdateProgress(UiText.Get("正在获取 SHA-256 校验值…"), 0));
            string shaText = await DownloadSmallTextAsync(installerSha.DownloadUrl, ct, httpClient).ConfigureAwait(false);
            if (ParseExpectedSha256(shaText, installer.Name) is null)
                throw new InvalidDataException(UiText.Get("官方 SHA-256 校验文件格式无效，已中止更新。"));

            progress?.Report(new AppUpdateProgress(UiText.Format($"正在下载安装程序 {installer.Name}…"), 0));
            await DownloadFileAsync(installer.DownloadUrl, exePath, installer.SizeBytes, progress, UiText.Get("正在下载安装程序…"), ct, httpClient).ConfigureAwait(false);

            progress?.Report(new AppUpdateProgress(UiText.Get("正在校验 SHA-256 完整性…"), null));
            bool ok = await VerifyFileSha256Async(exePath, shaText, installer.Name, ct).ConfigureAwait(false);
            if (!ok)
            {
                TryDeleteFile(exePath);
                throw new InvalidDataException(UiText.Get("安装程序 SHA-256 校验失败，已中止更新以保证安全。"));
            }

            return exePath;
        }

        // Portable in-place update path (strict SHA-256 + ZipSlip + lossless swapper)
        if (!release.HasPortablePayload)
            throw new InvalidOperationException(UiText.Get("此发布版本缺少官方便携包或 SHA-256 校验文件，请使用夸克网盘或 GitHub 发布页手动更新。"));

        var zipAsset = release.PortableZipAsset!;
        var shaAsset = release.PortableZipSha256Asset!;
        string zipPath = Path.Combine(workDir, Path.GetFileName(zipAsset.Name));

        progress?.Report(new AppUpdateProgress(UiText.Get("正在获取 SHA-256 校验值…"), 0));
        string shaContent = await DownloadSmallTextAsync(shaAsset.DownloadUrl, ct, httpClient).ConfigureAwait(false);
        if (ParseExpectedSha256(shaContent, zipAsset.Name) is null)
            throw new InvalidDataException(UiText.Get("官方 SHA-256 校验文件格式无效，已中止更新。"));

        progress?.Report(new AppUpdateProgress(UiText.Format($"正在下载 {zipAsset.Name}…"), 0));
        await DownloadFileAsync(zipAsset.DownloadUrl, zipPath, zipAsset.SizeBytes, progress, UiText.Get("正在下载更新包…"), ct, httpClient).ConfigureAwait(false);

        progress?.Report(new AppUpdateProgress(UiText.Get("正在严格校验 SHA-256…"), 92));
        bool verified = await VerifyFileSha256Async(zipPath, shaContent, zipAsset.Name, ct).ConfigureAwait(false);
        if (!verified)
        {
            TryDeleteFile(zipPath);
            throw new InvalidDataException(UiText.Get("更新包 SHA-256 校验未通过，文件可能已损坏，已中止更新。"));
        }

        progress?.Report(new AppUpdateProgress(UiText.Get("正在安全解压并检查路径…"), 96));
        string extractDir = Path.Combine(workDir, "extracted");
        await Task.Run(() => ExtractZipSafely(zipPath, extractDir), ct).ConfigureAwait(false);
        string payloadRoot = LocateExtractedAppRoot(extractDir);

        progress?.Report(new AppUpdateProgress(UiText.Get("正在准备无损替换脚本…"), 99));
        string targetAppDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        string[] relaunchArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        string scriptPath = StageInPlaceSwapScript(workDir, payloadRoot, targetAppDir, Environment.ProcessId, relaunchArgs);

        return scriptPath;
    }

    internal static string StageInPlaceSwapScript(
        string workDir,
        string payloadRoot,
        string targetAppDir,
        int currentPid,
        string[] relaunchArgs)
    {
        string psPath = Path.Combine(workDir, "apply-update.ps1");
        string parentDir = Path.GetDirectoryName(targetAppDir) ?? targetAppDir;
        string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string backupDir = Path.Combine(parentDir, $"Backup-before-update-{timestamp}");

        static string PsQuote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

        string argsArrayLiteral = relaunchArgs.Length == 0
            ? "@()"
            : "@(" + string.Join(", ", relaunchArgs.Select(PsQuote)) + ")";

        string preservedLiteral = "@(" + string.Join(", ", PreservedFileNames.Select(PsQuote)) + ")";
        string protectedDirsLiteral = "@(" + string.Join(", ", ProtectedDirectoryNames.Select(PsQuote)) + ")";

        string script = $$"""
$ErrorActionPreference = 'Stop'
$CurrentPid = {{currentPid}}
$PayloadDir = {{PsQuote(payloadRoot)}}
$TargetDir = {{PsQuote(targetAppDir)}}
$BackupDir = {{PsQuote(backupDir)}}
$WorkDir = {{PsQuote(workDir)}}
$RelaunchArgs = {{argsArrayLiteral}}
$PreservedFiles = {{preservedLiteral}}
$ProtectedDirs = {{protectedDirsLiteral}}

# 1. Wait for current WallArchivist process to exit cleanly AND release exe lock (up to 30 seconds)
$exePath = Join-Path $TargetDir 'WallArchivist.exe'
function Test-IsExeUnlocked([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return $true }
    try {
        $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        $fs.Close()
        return $true
    } catch {
        return $false
    }
}

$deadline = [DateTime]::UtcNow.AddSeconds(30)
$readyToSwap = $false
while ([DateTime]::UtcNow -lt $deadline) {
    $proc = Get-Process -Id $CurrentPid -ErrorAction SilentlyContinue
    if ((-not $proc) -and (Test-IsExeUnlocked $exePath)) {
        $readyToSwap = $true
        break
    }
    Start-Sleep -Milliseconds 250
}

# Abort safely if the app is still alive or exe remains locked after timeout (NEVER partially overwrite)
if (-not $readyToSwap) {
    try {
        $logPath = Join-Path $WorkDir 'update-abort.log'
        "Aborted update: process $CurrentPid still running or $exePath remained locked after 30s timeout." | Set-Content -LiteralPath $logPath -Encoding UTF8
    } catch { Write-Warning "Unable to write update-abort.log: $($_.Exception.Message)" }
    exit 1
}

function Test-IsProtectedPath([string]$relPath) {
    $norm = $relPath.Replace('/', '\').TrimStart('\')
    foreach ($d in $ProtectedDirs) {
        if ($norm.Equals($d, [System.StringComparison]::OrdinalIgnoreCase) -or $norm.StartsWith($d + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    if ($norm.StartsWith('Backup-before-update-', [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    return $false
}

function Test-IsPreservedFile([string]$relPath) {
    $norm = $relPath.Replace('/', '\').TrimStart('\')
    foreach ($f in $PreservedFiles) {
        if ($norm.Equals($f, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    return $false
}

function Start-WallArchivistRelaunch {
    if (Test-Path -LiteralPath $exePath) {
        if ($RelaunchArgs.Count -gt 0) {
            $quotedArgs = foreach ($arg in $RelaunchArgs) {
                if ($arg -match '[\s"]') {
                    '"' + ($arg -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
                } else {
                    $arg
                }
            }
            Start-Process -FilePath $exePath -ArgumentList ($quotedArgs -join ' ') -WorkingDirectory $TargetDir
        } else {
            Start-Process -FilePath $exePath -WorkingDirectory $TargetDir
        }
    }
}

function Get-UnprotectedFiles([string]$rootDir) {
    $result = New-Object System.Collections.Generic.List[System.IO.FileInfo]
    foreach ($topFile in (Get-ChildItem -LiteralPath $rootDir -File -ErrorAction SilentlyContinue)) {
        $rel = $topFile.FullName.Substring($rootDir.Length).TrimStart('\', '/')
        if (-not (Test-IsProtectedPath $rel)) { $result.Add($topFile) }
    }
    foreach ($topDir in (Get-ChildItem -LiteralPath $rootDir -Directory -ErrorAction SilentlyContinue)) {
        $relDir = $topDir.FullName.Substring($rootDir.Length).TrimStart('\', '/')
        if (Test-IsProtectedPath $relDir) { continue }
        foreach ($nested in (Get-ChildItem -LiteralPath $topDir.FullName -Recurse -File -ErrorAction SilentlyContinue)) {
            $result.Add($nested)
        }
    }
    return $result
}

# 2. Backup existing App binaries to sibling Backup-before-update-<timestamp> (pruning Library/Backups/AutoBackup up front)
New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null
$existingFiles = Get-UnprotectedFiles $TargetDir
foreach ($file in $existingFiles) {
    $rel = $file.FullName.Substring($TargetDir.Length).TrimStart('\', '/')
    if (Test-IsProtectedPath $rel) { continue }
    $dest = Join-Path $BackupDir $rel
    $destParent = Split-Path -Parent $dest
    if ($destParent -and -not (Test-Path -LiteralPath $destParent)) {
        New-Item -ItemType Directory -Force -Path $destParent | Out-Null
    }
    Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
}

# 3. Copy new payload files into TargetDir with automatic rollback from $BackupDir on any copy failure
try {
    $payloadFiles = Get-UnprotectedFiles $PayloadDir
    foreach ($file in $payloadFiles) {
        $rel = $file.FullName.Substring($PayloadDir.Length).TrimStart('\', '/')
        if (Test-IsProtectedPath $rel) { continue }
        $dest = Join-Path $TargetDir $rel
        if ((Test-IsPreservedFile $rel) -and (Test-Path -LiteralPath $dest)) { continue }
        $destParent = Split-Path -Parent $dest
        if ($destParent -and -not (Test-Path -LiteralPath $destParent)) {
            New-Item -ItemType Directory -Force -Path $destParent | Out-Null
        }
        Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
    }
} catch {
    $errMsg = $_.Exception.Message
    try {
        $logPath = Join-Path $WorkDir 'update-rollback.log'
        "Update copy failed ($errMsg); rolling back from $BackupDir" | Set-Content -LiteralPath $logPath -Encoding UTF8
    } catch { Write-Warning "Unable to write update-rollback.log: $($_.Exception.Message)" }
    try {
        $backupFiles = Get-ChildItem -LiteralPath $BackupDir -Recurse -File -ErrorAction SilentlyContinue
        foreach ($bf in $backupFiles) {
            $rel = $bf.FullName.Substring($BackupDir.Length).TrimStart('\', '/')
            if (Test-IsProtectedPath $rel) { continue }
            $restoreDest = Join-Path $TargetDir $rel
            $restoreParent = Split-Path -Parent $restoreDest
            if ($restoreParent -and -not (Test-Path -LiteralPath $restoreParent)) {
                New-Item -ItemType Directory -Force -Path $restoreParent | Out-Null
            }
            try { Copy-Item -LiteralPath $bf.FullName -Destination $restoreDest -Force }
            catch { Write-Warning "Rollback copy failed for ${rel}: $($_.Exception.Message)" }
        }
    } catch { Write-Warning "Rollback sweep failed: $($_.Exception.Message)" }
    try { Start-WallArchivistRelaunch }
    catch { Write-Warning "Relaunch after rollback failed: $($_.Exception.Message)" }
    exit 1
}

# 4. Relaunch WallArchivist.exe with original arguments (preserve spaces & quotes in Win32 command line)
Start-WallArchivistRelaunch

# 5. Best-effort cleanup of temp staging folder (backup directory stays intact)
try {
    Start-Sleep -Milliseconds 500
    Remove-Item -LiteralPath $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
} catch { Write-Warning "Temp cleanup skipped: $($_.Exception.Message)" }
""";

        File.WriteAllText(psPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return psPath;
    }

    internal static void LaunchStagedUpdate(string stagedPath)
    {
        if (stagedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            using var setupProc = Process.Start(new ProcessStartInfo
            {
                FileName = stagedPath,
                Arguments = "/CLOSEAPPLICATIONS",
                UseShellExecute = true
            });
            if (setupProc is null)
                throw new InvalidOperationException(UiText.Get("未能启动更新程序，请尝试手动更新。"));
            return;
        }

        string powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(powershell)) powershell = "powershell.exe";

        var psi = new ProcessStartInfo
        {
            FileName = powershell,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(stagedPath);
        using var psProc = Process.Start(psi);
        if (psProc is null)
            throw new InvalidOperationException(UiText.Get("未能启动更新程序，请尝试手动更新。"));
    }

    private static bool IsHtmlMediaType(string? mediaType) =>
        string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);

    internal static async Task<string> DownloadSmallTextAsync(
        string url,
        CancellationToken ct,
        HttpClient? httpClient = null,
        TimeSpan? timeoutOverride = null)
    {
        if (!IsTrustedHttpsUrl(url))
            throw new InvalidDataException("Untrusted update download host.");

        var client = httpClient ?? SharedClient.Value;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutOverride ?? ShaDownloadTimeout);
        try
        {
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            string? finalUrl = resp.RequestMessage?.RequestUri?.AbsoluteUri;
            if (!IsTrustedHttpsUrl(finalUrl))
                throw new InvalidDataException("Untrusted redirect host for update checksum.");

            if (IsHtmlMediaType(resp.Content.Headers.ContentType?.MediaType))
                throw new InvalidDataException("Update server returned an HTML page instead of a checksum file.");

            return await ReadBoundedStringAsync(resp.Content, MaxShaFileBytes, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(UiText.Get("下载更新包超时，请检查网络后重试。"));
        }
    }

    internal static async Task DownloadFileAsync(
        string url,
        string destinationPath,
        long expectedSize,
        IProgress<AppUpdateProgress>? progress,
        string stageLabel,
        CancellationToken ct,
        HttpClient? httpClient = null,
        TimeSpan? timeoutOverride = null)
    {
        if (!IsTrustedHttpsUrl(url))
            throw new InvalidDataException("Untrusted update download host.");

        var client = httpClient ?? SharedClient.Value;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutOverride ?? PackageDownloadTimeout);
        try
        {
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            string? finalUrl = resp.RequestMessage?.RequestUri?.AbsoluteUri;
            if (!IsTrustedHttpsUrl(finalUrl))
                throw new InvalidDataException("Untrusted redirect host for update download.");

            if (IsHtmlMediaType(resp.Content.Headers.ContentType?.MediaType))
                throw new InvalidDataException("Update server returned an HTML page instead of an update package.");

            long? headerContentLength = resp.Content.Headers.ContentLength;
            long totalBytes = headerContentLength ?? expectedSize;
            if (totalBytes > MaxDownloadBytes)
                throw new InvalidDataException("Update package exceeds maximum allowed size.");

            long downloaded = 0;
            try
            {
                await using var netStream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                int lastReportedPct = -1;
                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    downloaded += read;
                    if (downloaded > MaxDownloadBytes)
                        throw new InvalidDataException("Update download exceeded maximum allowed size.");
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);

                    if (totalBytes > 0)
                    {
                        int pct = (int)Math.Clamp(downloaded * 90 / totalBytes, 0, 90);
                        if (pct != lastReportedPct)
                        {
                            lastReportedPct = pct;
                            progress?.Report(new AppUpdateProgress(stageLabel, pct));
                        }
                    }
                }
                await fileStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                TryDeleteFile(destinationPath);
                throw;
            }

            if (downloaded <= 0)
            {
                TryDeleteFile(destinationPath);
                throw new InvalidDataException("Downloaded update file is empty.");
            }
            if (headerContentLength is { } expectedLen && downloaded != expectedLen)
            {
                TryDeleteFile(destinationPath);
                throw new InvalidDataException($"Downloaded update file is truncated ({downloaded} of {expectedLen} bytes).");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDeleteFile(destinationPath);
            throw new TimeoutException(UiText.Get("下载更新包超时，请检查网络后重试。"));
        }
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidDataException($"Response exceeds {maxBytes} bytes.");

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"Response exceeds {maxBytes} bytes.");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SanitizePathToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c) || c is '.' or '-' or '_')
                sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "latest";
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
