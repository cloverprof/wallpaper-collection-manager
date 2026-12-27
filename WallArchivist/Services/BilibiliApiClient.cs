using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal enum BilibiliQrPollState
{
    Waiting,
    Scanned,
    Expired,
    Success,
    Error
}

internal enum BilibiliSourceKind
{
    WatchLater,
    FavoriteFolder,
    AiImport
}

internal sealed record BilibiliSessionData(
    string SessData,
    string BiliJct,
    string DedeUserId,
    DateTimeOffset SavedAtUtc)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(SessData)
        && !string.IsNullOrWhiteSpace(BiliJct)
        && !string.IsNullOrWhiteSpace(DedeUserId);
}

internal sealed record BilibiliQrGenerateResult(
    string QrcodeKey,
    string Url,
    QrCodeMatrix QrMatrix);

internal sealed record BilibiliQrPollResult(
    BilibiliQrPollState State,
    int Code,
    string Message,
    BilibiliSessionData? Session = null);

internal sealed record BilibiliAccountInfo(
    long Mid,
    string Nickname,
    string AvatarUrl,
    bool IsLoggedIn);

internal sealed record BilibiliFavoriteFolder(
    long MediaId,
    string Title,
    int MediaCount,
    int Attr);

internal sealed record BilibiliVideoItem(
    long Aid,
    string Bvid,
    string Title,
    string CoverUrl,
    string Description,
    string? PinnedComment,
    string[] Tags,
    string CategoryName,
    string OwnerName,
    long OwnerMid,
    int DurationSeconds,
    BilibiliSourceKind SourceKind,
    string SourceName,
    long? FavoriteMediaId = null)
{
    public string VideoUrl =>
        !string.IsNullOrWhiteSpace(Bvid)
            ? $"https://www.bilibili.com/video/{Bvid}"
            : (Aid > 0 ? $"https://www.bilibili.com/video/av{Aid}" : "");
}

internal sealed record BilibiliFavoritePage(
    IReadOnlyList<BilibiliVideoItem> Items,
    bool HasMore,
    int TotalCount,
    int RawCount = -1);

internal sealed record BilibiliVideoDetail(
    long Aid,
    string Bvid,
    string Title,
    string Description,
    string CoverUrl,
    string CategoryName,
    string OwnerName,
    long OwnerMid,
    int DurationSeconds,
    string[] Tags);

internal sealed record BilibiliCleanupResult(
    bool Success,
    int Code,
    string Message);

internal interface IBilibiliApiClient
{
    bool HasSavedSession { get; }
    bool IsLoggedIn { get; }
    bool IsReplyRateLimited => false;

    Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct);
    Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct);
    void Logout();

    Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct);
    Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct);
    Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct);
    Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct);
    Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct);
    Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct);
    Task<string?> GetPinnedCommentTextAsync(long aid, long ownerMid, CancellationToken ct) =>
        GetPinnedCommentTextAsync(aid, ct);
    Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct);

    Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct);
    Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct);
}

/// <summary>
/// Windows DPAPI (CurrentUser scope) encryption wrapper via crypt32.dll so Bilibili session cookies
/// stay protected at rest without requiring additional NuGet dependencies.
/// </summary>
internal static class WindowsDpapi
{
    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public nint PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    public static byte[] ProtectCurrentUser(byte[] plainBytes, byte[]? optionalEntropy = null)
    {
        ArgumentNullException.ThrowIfNull(plainBytes);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI is only supported on Windows.");

        DataBlob inBlob = default;
        DataBlob entropyBlob = default;
        DataBlob outBlob = default;
        nint entropyPtr = 0;

        try
        {
            inBlob.CbData = plainBytes.Length;
            inBlob.PbData = Marshal.AllocHGlobal(Math.Max(1, plainBytes.Length));
            if (plainBytes.Length > 0)
                Marshal.Copy(plainBytes, 0, inBlob.PbData, plainBytes.Length);

            if (optionalEntropy is { Length: > 0 })
            {
                entropyBlob.CbData = optionalEntropy.Length;
                entropyBlob.PbData = Marshal.AllocHGlobal(optionalEntropy.Length);
                Marshal.Copy(optionalEntropy, 0, entropyBlob.PbData, optionalEntropy.Length);
                entropyPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
                Marshal.StructureToPtr(entropyBlob, entropyPtr, false);
            }

            if (!CryptProtectData(ref inBlob, "WallArchivist Bilibili Session", entropyPtr, 0, 0, CryptProtectUiForbidden, out outBlob))
                throw new CryptographicException($"DPAPI CryptProtectData failed (Win32 error {Marshal.GetLastWin32Error()}).");

            var encrypted = new byte[outBlob.CbData];
            if (outBlob.CbData > 0)
                Marshal.Copy(outBlob.PbData, encrypted, 0, outBlob.CbData);
            return encrypted;
        }
        finally
        {
            if (inBlob.PbData != 0)
            {
                ZeroMemory(inBlob.PbData, inBlob.CbData);
                Marshal.FreeHGlobal(inBlob.PbData);
            }
            if (entropyBlob.PbData != 0) Marshal.FreeHGlobal(entropyBlob.PbData);
            if (entropyPtr != 0) Marshal.FreeHGlobal(entropyPtr);
            if (outBlob.PbData != 0) LocalFree(outBlob.PbData);
        }
    }

    public static byte[] UnprotectCurrentUser(byte[] encryptedBytes, byte[]? optionalEntropy = null)
    {
        ArgumentNullException.ThrowIfNull(encryptedBytes);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI is only supported on Windows.");
        if (encryptedBytes.Length == 0)
            throw new CryptographicException("Encrypted DPAPI payload is empty.");

        DataBlob inBlob = default;
        DataBlob entropyBlob = default;
        DataBlob outBlob = default;
        nint entropyPtr = 0;

        try
        {
            inBlob.CbData = encryptedBytes.Length;
            inBlob.PbData = Marshal.AllocHGlobal(encryptedBytes.Length);
            Marshal.Copy(encryptedBytes, 0, inBlob.PbData, encryptedBytes.Length);

            if (optionalEntropy is { Length: > 0 })
            {
                entropyBlob.CbData = optionalEntropy.Length;
                entropyBlob.PbData = Marshal.AllocHGlobal(optionalEntropy.Length);
                Marshal.Copy(optionalEntropy, 0, entropyBlob.PbData, optionalEntropy.Length);
                entropyPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
                Marshal.StructureToPtr(entropyBlob, entropyPtr, false);
            }

            if (!CryptUnprotectData(ref inBlob, 0, entropyPtr, 0, 0, CryptProtectUiForbidden, out outBlob))
                throw new CryptographicException($"DPAPI CryptUnprotectData failed (Win32 error {Marshal.GetLastWin32Error()}).");

            var plain = new byte[outBlob.CbData];
            if (outBlob.CbData > 0)
                Marshal.Copy(outBlob.PbData, plain, 0, outBlob.CbData);
            return plain;
        }
        finally
        {
            if (inBlob.PbData != 0) Marshal.FreeHGlobal(inBlob.PbData);
            if (entropyBlob.PbData != 0) Marshal.FreeHGlobal(entropyBlob.PbData);
            if (entropyPtr != 0) Marshal.FreeHGlobal(entropyPtr);
            if (outBlob.PbData != 0)
            {
                ZeroMemory(outBlob.PbData, outBlob.CbData);
                LocalFree(outBlob.PbData);
            }
        }
    }

    private static void ZeroMemory(nint ptr, int length)
    {
        if (ptr == 0 || length <= 0) return;
        for (int i = 0; i < length; i++)
            Marshal.WriteByte(ptr, i, 0);
    }
}

/// <summary>
/// Persists official Bilibili QR login session cookies encrypted via Windows DPAPI CurrentUser scope
/// into bilibili-session.local.dat inside LocalDataPaths.ProfileDirectory.
/// </summary>
internal sealed class BilibiliSessionStore
{
    public const string FileName = "bilibili-session.local.dat";

    private static readonly byte[] SessionEntropy =
        Encoding.UTF8.GetBytes("WallArchivist.BilibiliSession.v1");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string SessionFilePath { get; }

    public BilibiliSessionStore(string? profileDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory)
            ? LocalDataPaths.ProfileDirectory
            : profileDirectory;
        SessionFilePath = Path.Combine(dir, FileName);
    }

    public bool HasSavedSession => File.Exists(SessionFilePath);

    public void Save(BilibiliSessionData session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsValid)
            throw new ArgumentException("Bilibili session cookies are incomplete.", nameof(session));

        string? dir = Path.GetDirectoryName(SessionFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(session, JsonOptions);
        string? tempPath = null;
        try
        {
            byte[] encrypted = WindowsDpapi.ProtectCurrentUser(plain, SessionEntropy);
            tempPath = $"{SessionFilePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tempPath, encrypted);
            File.Move(tempPath, SessionFilePath, overwrite: true);
            tempPath = null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public BilibiliSessionData? Load()
    {
        if (!File.Exists(SessionFilePath))
            return null;

        try
        {
            byte[] encrypted = File.ReadAllBytes(SessionFilePath);
            if (encrypted.Length == 0 || encrypted.Length > 64 * 1024)
                return null;

            byte[] plain = WindowsDpapi.UnprotectCurrentUser(encrypted, SessionEntropy);
            try
            {
                var session = JsonSerializer.Deserialize<BilibiliSessionData>(plain, JsonOptions);
                return session is { IsValid: true } ? session : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            Debug.WriteLine($"Failed to load Bilibili DPAPI session: {ex.GetType().Name}");
            return null;
        }
    }

    public void Delete()
    {
        try
        {
            if (File.Exists(SessionFilePath))
                File.Delete(SessionFilePath);
            string legacyTempPath = SessionFilePath + ".tmp";
            if (File.Exists(legacyTempPath))
                File.Delete(legacyTempPath);
            string? dir = Path.GetDirectoryName(SessionFilePath);
            string baseName = Path.GetFileName(SessionFilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                foreach (string stale in Directory.GetFiles(dir, baseName + ".*.tmp"))
                {
                    try { File.Delete(stale); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Failed to delete Bilibili session file: {ex.GetType().Name}");
        }
    }
}

/// <summary>
/// Implements official Bilibili Web WBI parameter signing (mixin key derived from /x/web-interface/nav).
/// </summary>
internal static class BilibiliWbiSigner
{
    private static readonly int[] MixinKeyEncTab =
    [
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
        27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
        37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
        22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52
    ];

    private static readonly char[] FilteredChars = ['!', '\'', '(', ')', '*'];

    public static string ExtractKeyFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        int slash = url.LastIndexOf('/');
        string file = slash >= 0 ? url[(slash + 1)..] : url;
        int dot = file.IndexOf('.');
        return dot >= 0 ? file[..dot] : file;
    }

    public static string ComputeMixinKey(string imgKey, string subKey)
    {
        string raw = imgKey + subKey;
        if (raw.Length < 64) return "";
        var sb = new StringBuilder(32);
        for (int i = 0; i < 32; i++)
            sb.Append(raw[MixinKeyEncTab[i]]);
        return sb.ToString();
    }

    public static string SignQuery(
        IReadOnlyDictionary<string, string> parameters,
        string mixinKey,
        long? unixTimestampSeconds = null)
    {
        long wts = unixTimestampSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in parameters)
        {
            if (k is "w_rid" or "wts") continue;
            sorted[k] = StripFilteredChars(v ?? "");
        }
        sorted["wts"] = wts.ToString(CultureInfo.InvariantCulture);

        var sb = new StringBuilder();
        foreach (var (k, v) in sorted)
        {
            if (sb.Length > 0) sb.Append('&');
            sb.Append(EncodeWbiValue(k)).Append('=').Append(EncodeWbiValue(v));
        }

        string query = sb.ToString();
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(query + mixinKey));
        string wrid = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{query}&w_rid={wrid}";
    }

    private static string StripFilteredChars(string value)
    {
        if (value.IndexOfAny(FilteredChars) < 0) return value;
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c is not ('!' or '\'' or '(' or ')' or '*'))
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static string EncodeWbiValue(string value)
    {
        // RFC 3986 uppercase percent-encoding matching Bilibili's WBI encoder (space -> %20)
        return Uri.EscapeDataString(value);
    }
}

/// <summary>
/// Gentle, official-QR-only Bilibili Web API client with Windows DPAPI session storage,
/// 200 ms request pacing, WBI signing, bounded cover downloads, and explicit-confirm cleanup endpoints.
/// </summary>
internal sealed class BilibiliApiClient : IBilibiliApiClient, IDisposable
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string RefererUrl = "https://www.bilibili.com/";
    private const int MaxCoverBytes = 4 * 1024 * 1024; // 4 MB safety cap (prevents LOH bloat / DoS)
    private const int MaxApiJsonBytes = 4 * 1024 * 1024; // 4 MB safety cap on JSON API responses

    private readonly BilibiliSessionStore _sessionStore;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly TimeSpan _minRequestInterval;
    private readonly TimeSpan _replyRequestInterval;
    private readonly SemaphoreSlim _pacingGate = new(1, 1);
    private readonly SemaphoreSlim _replyPacingGate = new(1, 1);
    private readonly SemaphoreSlim _wbiGate = new(1, 1);
    private long _lastRequestTickMs = -1;
    private long _lastReplyRequestTickMs = -1;
    private long _replyRateLimitedUntilTickMs;
    private volatile BilibiliSessionData? _session;
    private string? _wbiMixinKey;
    private long _wbiFetchedTickMs = -1;
    private int _disposed;

    public BilibiliApiClient(
        string? profileDirectory = null,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? minRequestInterval = null)
    {
        _sessionStore = new BilibiliSessionStore(profileDirectory);
        _session = _sessionStore.Load();
        _minRequestInterval = minRequestInterval ?? TimeSpan.FromMilliseconds(120);
        _replyRequestInterval = minRequestInterval ?? TimeSpan.FromMilliseconds(150);

        if (messageHandler is not null)
        {
            _http = new HttpClient(messageHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            _ownsHttpClient = true;
        }
        else
        {
            var handler = CreateBoundedHttpHandler();
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(20),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            _ownsHttpClient = true;
        }
    }

    internal static SocketsHttpHandler CreateBoundedHttpHandler() =>
        new()
        {
            UseCookies = false, // We explicitly attach cookies ONLY to *.bilibili.com endpoints
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            MaxConnectionsPerServer = 8,
            EnableMultipleHttp2Connections = false
        };

    private static readonly TimeSpan DefaultReplyRateLimitCooldown = TimeSpan.FromSeconds(180);

    public bool HasSavedSession => _session is { IsValid: true } || _sessionStore.HasSavedSession;
    public bool IsLoggedIn => _session is { IsValid: true };
    public bool IsReplyRateLimited => Volatile.Read(ref _replyRateLimitedUntilTickMs) > Environment.TickCount64;
    internal TimeSpan ReplyRateLimitCooldown { get; set; } = DefaultReplyRateLimitCooldown;

    internal void ResetReplyRateLimitForTesting() =>
        Interlocked.Exchange(ref _replyRateLimitedUntilTickMs, 0L);

    private void TripReplyRateLimitCooldown()
    {
        long cooldownMs = Math.Max(1L, (long)ReplyRateLimitCooldown.TotalMilliseconds);
        Interlocked.Exchange(ref _replyRateLimitedUntilTickMs, Environment.TickCount64 + cooldownMs);
    }

    public void Logout()
    {
        _session = null;
        _wbiMixinKey = null;
        _wbiFetchedTickMs = -1;
        _sessionStore.Delete();
    }

    public async Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct)
    {
        using var resp = await SendBiliRequestAsync(
            HttpMethod.Get,
            "https://passport.bilibili.com/x/passport-login/web/qrcode/generate",
            attachSessionCookies: false,
            formContent: null,
            ct);

        if (!resp.IsSuccessStatusCode)
        {
            int statusCode = (int)resp.StatusCode;
            throw new HttpRequestException(UiText.Format($"获取 B 站登录二维码失败（HTTP {statusCode}）。"));
        }

        using var doc = await TryReadJsonDocumentAsync(resp, ct);
        if (doc is null)
        {
            int failCode = -1;
            string apiMsg = DescribeUnexpectedBody(resp);
            throw new InvalidOperationException(UiText.Format($"获取 B 站登录二维码失败（code={failCode}）：{apiMsg}"));
        }
        var root = doc.RootElement;
        int code = ReadInt(root, "code", -1);
        if (code != 0 || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            string apiMsg = ReadString(root, "message");
            throw new InvalidOperationException(UiText.Format($"获取 B 站登录二维码失败（code={code}）：{apiMsg}"));
        }

        string qrKey = ReadString(data, "qrcode_key");
        string url = ReadString(data, "url");
        if (string.IsNullOrWhiteSpace(qrKey) || string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException(UiText.Get("B 站二维码接口返回缺少 qrcode_key 或 url。"));

        var matrix = QrCodeEncoder.Encode(url);
        return new BilibiliQrGenerateResult(qrKey, url, matrix);
    }

    public async Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(qrcodeKey))
            return new BilibiliQrPollResult(BilibiliQrPollState.Error, -1, UiText.Get("二维码凭证为空。"));

        string endpoint = $"https://passport.bilibili.com/x/passport-login/web/qrcode/poll?qrcode_key={Uri.EscapeDataString(qrcodeKey.Trim())}";
        using var resp = await SendBiliRequestAsync(
            HttpMethod.Get,
            endpoint,
            attachSessionCookies: false,
            formContent: null,
            ct);

        if (!resp.IsSuccessStatusCode)
            return new BilibiliQrPollResult(BilibiliQrPollState.Error, (int)resp.StatusCode, $"HTTP {(int)resp.StatusCode}");

        using var doc = await TryReadJsonDocumentAsync(resp, ct);
        if (doc is null)
            return new BilibiliQrPollResult(BilibiliQrPollState.Error, -1, UiText.Get("轮询二维码状态失败"));
        var root = doc.RootElement;
        int topCode = ReadInt(root, "code", -1);
        if (topCode != 0 || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return new BilibiliQrPollResult(BilibiliQrPollState.Error, topCode, ReadString(root, "message", UiText.Get("轮询二维码状态失败")));

        int pollCode = ReadInt(data, "code", -1);
        string message = ReadString(data, "message");

        switch (pollCode)
        {
            case 86101:
                return new BilibiliQrPollResult(BilibiliQrPollState.Waiting, pollCode, string.IsNullOrWhiteSpace(message) ? UiText.Get("等待扫码") : message);
            case 86090:
                return new BilibiliQrPollResult(BilibiliQrPollState.Scanned, pollCode, string.IsNullOrWhiteSpace(message) ? UiText.Get("已扫码，请在手机端确认登录") : message);
            case 86038:
                return new BilibiliQrPollResult(BilibiliQrPollState.Expired, pollCode, string.IsNullOrWhiteSpace(message) ? UiText.Get("二维码已过期，请刷新") : message);
            case 0:
            {
                var cookies = ExtractCookiesFromPollResponse(resp, ReadString(data, "url"));
                if (!cookies.IsValid)
                    return new BilibiliQrPollResult(BilibiliQrPollState.Error, -2, UiText.Get("登录响应缺少必要的会话凭证（SESSDATA / bili_jct / DedeUserID）。"));

                _session = cookies;
                _sessionStore.Save(cookies);
                return new BilibiliQrPollResult(BilibiliQrPollState.Success, 0, UiText.Get("登录成功"), cookies);
            }
            default:
                return new BilibiliQrPollResult(BilibiliQrPollState.Error, pollCode, string.IsNullOrWhiteSpace(message) ? UiText.Format($"未知状态（code={pollCode}）") : message);
        }
    }

    public async Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct)
    {
        var session = EnsureSessionLoaded();
        if (session is null)
            return new BilibiliAccountInfo(0, "", "", IsLoggedIn: false);

        using var resp = await SendBiliRequestAsync(
            HttpMethod.Get,
            "https://api.bilibili.com/x/web-interface/nav",
            attachSessionCookies: true,
            formContent: null,
            ct,
            sessionOverride: session);

        if (!resp.IsSuccessStatusCode)
        {
            int statusCode = (int)resp.StatusCode;
            throw new HttpRequestException(UiText.Format($"验证 B 站登录态失败（HTTP {statusCode}）。"));
        }

        using var doc = await TryReadJsonDocumentAsync(resp, ct);
        if (doc is null)
        {
            int statusCode = (int)resp.StatusCode;
            throw new HttpRequestException(UiText.Format($"验证 B 站登录态失败（HTTP {statusCode}）。"));
        }
        var root = doc.RootElement;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return new BilibiliAccountInfo(0, "", "", IsLoggedIn: false);

        TryUpdateWbiFromNavData(data);

        bool isLogin = data.TryGetProperty("isLogin", out var loginEl) && loginEl.ValueKind == JsonValueKind.True;
        if (!isLogin)
            return new BilibiliAccountInfo(0, "", "", IsLoggedIn: false);

        long mid = ReadLong(data, "mid");
        string uname = ReadString(data, "uname");
        string face = NormalizeHttpsImageUrl(ReadString(data, "face"));
        return new BilibiliAccountInfo(mid, uname, face, IsLoggedIn: true);
    }

    public async Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct)
    {
        var session = RequireSession();
        using var resp = await SendBiliRequestAsync(
            HttpMethod.Get,
            "https://api.bilibili.com/x/v2/history/toview/web",
            attachSessionCookies: true,
            formContent: null,
            ct,
            sessionOverride: session);

        if (!resp.IsSuccessStatusCode)
        {
            int statusCode = (int)resp.StatusCode;
            throw new HttpRequestException(UiText.Format($"读取稍后再看列表失败（HTTP {statusCode}）。"));
        }

        using var doc = await TryReadJsonDocumentAsync(resp, ct);
        if (doc is null)
        {
            int failCode = -1;
            string apiMsg = DescribeUnexpectedBody(resp);
            throw new InvalidOperationException(UiText.Format($"读取稍后再看列表失败（code={failCode}）：{apiMsg}"));
        }
        var root = doc.RootElement;
        int code = ReadInt(root, "code", -1);
        if (code != 0)
        {
            string apiMsg = ReadString(root, "message");
            throw new InvalidOperationException(UiText.Format($"读取稍后再看列表失败（code={code}）：{apiMsg}"));
        }

        var list = new List<BilibiliVideoItem>();
        if (root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("list", out var itemsEl)
            && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                long aid = ReadLong(item, "aid");
                string bvid = ReadString(item, "bvid");
                string title = ReadString(item, "title");
                if (aid <= 0 && string.IsNullOrWhiteSpace(bvid)) continue;

                string cover = NormalizeHttpsImageUrl(ReadString(item, "pic"));
                string desc = ReadString(item, "desc");
                string tname = ReadString(item, "tname");
                int duration = ReadInt(item, "duration");
                string ownerName = "";
                long ownerMid = 0;
                if (item.TryGetProperty("owner", out var ownerEl) && ownerEl.ValueKind == JsonValueKind.Object)
                {
                    ownerName = ReadString(ownerEl, "name");
                    ownerMid = ReadLong(ownerEl, "mid");
                }

                list.Add(new BilibiliVideoItem(
                    Aid: aid,
                    Bvid: bvid,
                    Title: title,
                    CoverUrl: cover,
                    Description: desc,
                    PinnedComment: null,
                    Tags: [],
                    CategoryName: tname,
                    OwnerName: ownerName,
                    OwnerMid: ownerMid,
                    DurationSeconds: duration,
                    SourceKind: BilibiliSourceKind.WatchLater,
                    SourceName: UiText.Get("稍后再看"),
                    FavoriteMediaId: null));
            }
        }

        return list;
    }

    public async Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct)
    {
        var session = RequireSession();
        if (mid <= 0) return [];

        using var resp = await SendBiliRequestAsync(
            HttpMethod.Get,
            $"https://api.bilibili.com/x/v3/fav/folder/created/list-all?up_mid={mid}",
            attachSessionCookies: true,
            formContent: null,
            ct,
            sessionOverride: session);

        if (!resp.IsSuccessStatusCode)
        {
            int statusCode = (int)resp.StatusCode;
            throw new HttpRequestException(UiText.Format($"读取收藏夹列表失败（HTTP {statusCode}）。"));
        }

        using var doc = await TryReadJsonDocumentAsync(resp, ct);
        if (doc is null)
        {
            int failCode = -1;
            string apiMsg = DescribeUnexpectedBody(resp);
            throw new InvalidOperationException(UiText.Format($"读取收藏夹列表失败（code={failCode}）：{apiMsg}"));
        }
        var root = doc.RootElement;
        int code = ReadInt(root, "code", -1);
        if (code != 0)
        {
            string apiMsg = ReadString(root, "message");
            throw new InvalidOperationException(UiText.Format($"读取收藏夹列表失败（code={code}）：{apiMsg}"));
        }

        var folders = new List<BilibiliFavoriteFolder>();
        if (root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("list", out var listEl)
            && listEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in listEl.EnumerateArray())
            {
                long id = ReadLong(f, "id");
                string title = ReadString(f, "title");
                int count = ReadInt(f, "media_count");
                int attr = ReadInt(f, "attr");
                if (id > 0)
                    folders.Add(new BilibiliFavoriteFolder(id, title, count, attr));
            }
        }

        return folders;
    }

    public async Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(
        long mediaId,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        var session = RequireSession();
        int safePage = Math.Max(1, page);
        int safeSize = Math.Clamp(pageSize, 1, 20);
        string url = $"https://api.bilibili.com/x/v3/fav/resource/list?media_id={mediaId}&pn={safePage}&ps={safeSize}&platform=web";

        using var resp = await SendBiliRequestAsync(
            HttpMethod.Get,
            url,
            attachSessionCookies: true,
            formContent: null,
            ct,
            sessionOverride: session);

        if (!resp.IsSuccessStatusCode)
        {
            int statusCode = (int)resp.StatusCode;
            throw new HttpRequestException(UiText.Format($"读取收藏夹内容失败（HTTP {statusCode}）。"));
        }

        using var doc = await TryReadJsonDocumentAsync(resp, ct);
        if (doc is null)
        {
            int failCode = -1;
            string apiMsg = DescribeUnexpectedBody(resp);
            throw new InvalidOperationException(UiText.Format($"读取收藏夹内容失败（code={failCode}）：{apiMsg}"));
        }
        var root = doc.RootElement;
        int code = ReadInt(root, "code", -1);
        if (code != 0)
        {
            string apiMsg = ReadString(root, "message");
            throw new InvalidOperationException(UiText.Format($"读取收藏夹内容失败（code={code}）：{apiMsg}"));
        }

        var items = new List<BilibiliVideoItem>();
        bool hasMore = false;
        int totalCount = 0;
        int rawCount = 0;
        string folderName = UiText.Format($"收藏夹 {mediaId}");

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            hasMore = data.TryGetProperty("has_more", out var hm) && hm.ValueKind == JsonValueKind.True;
            if (data.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                totalCount = ReadInt(info, "media_count");
                string t = ReadString(info, "title");
                if (!string.IsNullOrWhiteSpace(t)) folderName = t;
            }

            if (data.TryGetProperty("medias", out var medias) && medias.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in medias.EnumerateArray())
                {
                    rawCount++;
                    int type = ReadInt(m, "type", 2);
                    if (type != 2) continue; // Only standard videos (type == 2)
                    int attr = ReadInt(m, "attr", 0);
                    if ((attr & 1) != 0) continue; // Invalid/deleted video

                    long aid = ReadLong(m, "id");
                    string bvid = ReadString(m, "bvid");
                    string title = ReadString(m, "title");
                    if (string.Equals(title, "已失效视频", StringComparison.Ordinal)) continue;

                    string cover = NormalizeHttpsImageUrl(ReadString(m, "cover"));
                    string intro = ReadString(m, "intro");
                    int duration = ReadInt(m, "duration");
                    string ownerName = "";
                    long ownerMid = 0;
                    if (m.TryGetProperty("upper", out var upper) && upper.ValueKind == JsonValueKind.Object)
                    {
                        ownerName = ReadString(upper, "name");
                        ownerMid = ReadLong(upper, "mid");
                    }

                    items.Add(new BilibiliVideoItem(
                        Aid: aid,
                        Bvid: bvid,
                        Title: title,
                        CoverUrl: cover,
                        Description: intro,
                        PinnedComment: null,
                        Tags: [],
                        CategoryName: "",
                        OwnerName: ownerName,
                        OwnerMid: ownerMid,
                        DurationSeconds: duration,
                        SourceKind: BilibiliSourceKind.FavoriteFolder,
                        SourceName: folderName,
                        FavoriteMediaId: mediaId));
                }
            }
        }

        return new BilibiliFavoritePage(items, hasMore, totalCount, rawCount);
    }

    private long _detailCooldownUntilTickMs;

    public async Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(bvid)) return null;
        if (Environment.TickCount64 < Volatile.Read(ref _detailCooldownUntilTickMs))
            return null;
        EnsureSessionLoaded();

        string url = $"https://api.bilibili.com/x/web-interface/view/detail?bvid={Uri.EscapeDataString(bvid.Trim())}";
        using var resp = await SendBiliRequestAsync(
            HttpMethod.Get,
            url,
            attachSessionCookies: _session is { IsValid: true },
            formContent: null,
            ct);

        int statusCode = (int)resp.StatusCode;
        if (statusCode is 412 or 429)
        {
            Volatile.Write(ref _detailCooldownUntilTickMs, Environment.TickCount64 + 60_000);
            return null;
        }
        if (!resp.IsSuccessStatusCode)
            return null;

        using var doc = await TryReadJsonDocumentAsync(resp, ct);
        if (doc is null)
            return null;
        var root = doc.RootElement;
        int code = ReadInt(root, "code", -1);
        if (code is -412 or -352)
        {
            Volatile.Write(ref _detailCooldownUntilTickMs, Environment.TickCount64 + 60_000);
            return null;
        }
        if (code != 0 || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        // Supports both /view/detail (data.View + data.Tags) and /view (data directly)
        var viewEl = data.TryGetProperty("View", out var nestedView) && nestedView.ValueKind == JsonValueKind.Object
            ? nestedView
            : data;

        long aid = ReadLong(viewEl, "aid");
        string parsedBvid = ReadString(viewEl, "bvid", bvid.Trim());
        string title = ReadString(viewEl, "title");
        string desc = ReadString(viewEl, "desc");
        string pic = NormalizeHttpsImageUrl(ReadString(viewEl, "pic"));
        string tname = ReadString(viewEl, "tname");
        int duration = ReadInt(viewEl, "duration");
        string ownerName = "";
        long ownerMid = 0;
        if (viewEl.TryGetProperty("owner", out var ownerEl) && ownerEl.ValueKind == JsonValueKind.Object)
        {
            ownerName = ReadString(ownerEl, "name");
            ownerMid = ReadLong(ownerEl, "mid");
        }

        var tags = new List<string>();
        if (data.TryGetProperty("Tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tagObj in tagsEl.EnumerateArray())
            {
                string tagName = ReadString(tagObj, "tag_name");
                if (!string.IsNullOrWhiteSpace(tagName) && !tags.Contains(tagName, StringComparer.OrdinalIgnoreCase))
                    tags.Add(tagName);
            }
        }

        return new BilibiliVideoDetail(aid, parsedBvid, title, desc, pic, tname, ownerName, ownerMid, duration, tags.ToArray());
    }

    public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) =>
        GetPinnedCommentTextAsync(aid, ownerMid: 0, ct);

    public async Task<string?> GetPinnedCommentTextAsync(long aid, long ownerMid, CancellationToken ct)
    {
        if (aid <= 0 || IsReplyRateLimited)
            return null;
        EnsureSessionLoaded();

        // Best-effort WBI-signed /x/v2/reply/wbi/main; gracefully returns null on rate-limit, risk control, or closed comments.
        // Serializes reply calls under _replyPacingGate so the FIRST HTTP 412 / -412 / -352 trips cooldown before any queued
        // worker sends a duplicate request or sleeps. NEVER attempts any anti-bot/captcha bypass.
        bool replyGateAcquired = false;
        try
        {
            string? mixinKey = await EnsureWbiMixinKeyAsync(ct);
            if (IsReplyRateLimited || Volatile.Read(ref _disposed) != 0)
                return null;

            string endpoint;
            if (!string.IsNullOrEmpty(mixinKey))
            {
                string signed = BilibiliWbiSigner.SignQuery(new Dictionary<string, string>
                {
                    ["type"] = "1",
                    ["oid"] = aid.ToString(CultureInfo.InvariantCulture),
                    ["mode"] = "3",
                    ["plat"] = "1",
                    ["seek_rpid"] = "",
                    ["web_location"] = "1315875"
                }, mixinKey);
                endpoint = $"https://api.bilibili.com/x/v2/reply/wbi/main?{signed}";
            }
            else
            {
                endpoint = $"https://api.bilibili.com/x/v2/reply?type=1&oid={aid}&sort=2&pn=1&ps=20";
            }

            try
            {
                await _replyPacingGate.WaitAsync(ct);
                replyGateAcquired = true;
            }
            catch (ObjectDisposedException)
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }

            // Re-check AFTER acquiring gate: if an earlier request tripped 412 while we waited, fail-fast in 0ms!
            if (IsReplyRateLimited)
                return null;

            if (_replyRequestInterval > TimeSpan.Zero && _lastReplyRequestTickMs >= 0)
            {
                long elapsedMs = Math.Max(0L, Environment.TickCount64 - _lastReplyRequestTickMs);
                long minIntervalMs = (long)_replyRequestInterval.TotalMilliseconds;
                if (elapsedMs < minIntervalMs)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(minIntervalMs - elapsedMs), ct);
                    if (IsReplyRateLimited)
                        return null;
                }
            }
            _lastReplyRequestTickMs = Environment.TickCount64;

            using var resp = await SendBiliRequestCoreAsync(
                HttpMethod.Get,
                endpoint,
                attachSessionCookies: _session is { IsValid: true },
                formContent: null,
                ct,
                sessionOverride: null);

            if ((int)resp.StatusCode == 412)
            {
                TripReplyRateLimitCooldown();
                Debug.WriteLine($"Bilibili reply API returned HTTP 412; failing fast for {ReplyRateLimitCooldown.TotalSeconds:F0}s.");
                return null;
            }
            if (!resp.IsSuccessStatusCode)
                return null;

            using var doc = await TryReadJsonDocumentAsync(resp, ct);
            if (doc is null)
                return null;
            var root = doc.RootElement;
            int code = ReadInt(root, "code", -1);
            if (code is -412 or -352)
            {
                TripReplyRateLimitCooldown();
                Debug.WriteLine($"Bilibili reply API returned code={code}; failing fast for {ReplyRateLimitCooldown.TotalSeconds:F0}s.");
                return null;
            }
            if (code != 0 || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return null;

            return ExtractPinnedCommentMessage(data, ownerMid);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            Debug.WriteLine($"Best-effort pinned comment fetch degraded cleanly for aid={aid}: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            if (replyGateAcquired)
            {
                try { _replyPacingGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) =>
        DownloadCoverBytesAsync(coverUrl, ct, compact: true);

    internal Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct, int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0)
            return DownloadCoverBytesAsync(coverUrl, ct, compact: false);
        return DownloadCoverBytesCoreAsync(coverUrl, ct, compact: targetWidth <= 320 && targetHeight <= 180, targetWidth, targetHeight);
    }

    internal Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct, bool compact) =>
        DownloadCoverBytesCoreAsync(coverUrl, ct, compact, compact ? 320 : 0, compact ? 180 : 0);

    internal static string StripStandardBiliCdnSuffix(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (!uri.Host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("hdslb.com", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        int qIdx = url.IndexOf('?');
        string beforeQuery = qIdx >= 0 ? url[..qIdx] : url;
        string queryPart = qIdx >= 0 ? url[qIdx..] : "";
        int atIdx = beforeQuery.LastIndexOf('@');
        if (atIdx < 0) return url;

        string suffix = beforeQuery[(atIdx + 1)..];
        // Strip standard Bilibili CDN transform suffixes (e.g. @320w_180h.webp, @640w_360h_1c.jpg, @100q.avif)
        // while preserving any query signature parameters!
        if (BiliCdnSuffixPattern.IsMatch(suffix))
        {
            return beforeQuery[..atIdx] + queryPart;
        }
        return url;
    }

    private static readonly System.Text.RegularExpressions.Regex BiliCdnSuffixPattern = new(
        @"^[\dA-Za-z_.\-]+(?:\.(?:webp|jpe?g|png|avif))$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private async Task<byte[]?> DownloadCoverBytesCoreAsync(string coverUrl, CancellationToken ct, bool compact, int targetWidth, int targetHeight)
    {
        string normalized = NormalizeHttpsImageUrl(coverUrl);
        if (string.IsNullOrWhiteSpace(normalized)) return null;
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
            return null;

        // When requesting original full-res (compact: false && targetWidth == 0), strip standard Bili CDN
        // resize suffixes (like @320w_180h.webp) so Inspector gets the true high-res original!
        string strippedOriginal = StripStandardBiliCdnSuffix(normalized);
        bool isFullOriginal = !compact && (targetWidth <= 0 || targetHeight <= 0);
        int maxBytes = isFullOriginal ? BilibiliImagePipeline.MaxInspectorBytes : MaxCoverBytes;
        TimeSpan perRequestTimeout = isFullOriginal
            ? BilibiliImagePipeline.InspectorTotalTimeout
            : (compact ? BilibiliImagePipeline.ThumbnailTotalTimeout : BilibiliImagePipeline.CardTotalTimeout);

        var fetchUrls = new List<string>(3);
        if (isFullOriginal)
        {
            fetchUrls.Add(strippedOriginal);
            if (!string.Equals(strippedOriginal, normalized, StringComparison.Ordinal))
                fetchUrls.Add(normalized);
        }
        else
        {
            string baseForResize = strippedOriginal;
            Uri baseUri = Uri.TryCreate(baseForResize, UriKind.Absolute, out var bu) ? bu : uri;
            string primaryUrl = compact
                ? BuildCompactBiliCoverUrl(baseForResize, baseUri)
                : BuildDisplayBiliCoverUrl(baseForResize, baseUri, targetWidth, targetHeight);
            fetchUrls.Add(primaryUrl);
            string suffixWebp = $"@{targetWidth}w_{targetHeight}h.webp";
            if (targetWidth > 0 && targetHeight > 0 && primaryUrl.EndsWith(suffixWebp, StringComparison.OrdinalIgnoreCase))
                fetchUrls.Add(baseForResize + $"@{targetWidth}w_{targetHeight}h.jpg");
            if (!fetchUrls.Any(u => string.Equals(u, strippedOriginal, StringComparison.Ordinal)))
                fetchUrls.Add(strippedOriginal);
        }

        foreach (string fetchUrl in fetchUrls)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, fetchUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            req.Headers.TryAddWithoutValidation("Referer", RefererUrl);
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(perRequestTimeout);

            try
            {
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                if (resp.Content.Headers.ContentLength is { } len && len > maxBytes)
                    continue;

                byte[]? body = await BilibiliImagePipeline.ReadBodyWithStallTimeoutAsync(
                    resp.Content, maxBytes, BilibiliImagePipeline.BodyStallTimeout, reqCts.Token).ConfigureAwait(false);
                if (BilibiliImagePipeline.IsValidImageHeader(body))
                    return body;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                Debug.WriteLine($"Bilibili cover download failed: {ex.GetType().Name}");
            }
        }
        return null;
    }

    public async Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct)
    {
        var session = RequireSession();
        if (aid <= 0)
            return new BilibiliCleanupResult(false, -400, UiText.Get("无效的视频 AID。"));

        var form = new Dictionary<string, string>
        {
            ["aid"] = aid.ToString(CultureInfo.InvariantCulture),
            ["csrf"] = session.BiliJct
        };

        using var resp = await SendBiliRequestAsync(
            HttpMethod.Post,
            "https://api.bilibili.com/x/v2/history/toview/del",
            attachSessionCookies: true,
            formContent: form,
            ct,
            sessionOverride: session);

        return await ParseCleanupResponseAsync(resp, ct);
    }

    public async Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct)
    {
        var session = RequireSession();
        if (aid <= 0 || mediaId <= 0)
            return new BilibiliCleanupResult(false, -400, UiText.Get("无效的视频 AID 或收藏夹 ID。"));

        var form = new Dictionary<string, string>
        {
            ["resources"] = $"{aid}:2",
            ["media_id"] = mediaId.ToString(CultureInfo.InvariantCulture),
            ["platform"] = "web",
            ["csrf"] = session.BiliJct
        };

        using var resp = await SendBiliRequestAsync(
            HttpMethod.Post,
            "https://api.bilibili.com/x/v3/fav/resource/batch-del",
            attachSessionCookies: true,
            formContent: form,
            ct,
            sessionOverride: session);

        return await ParseCleanupResponseAsync(resp, ct);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_ownsHttpClient) _http.Dispose();
        _pacingGate.Dispose();
        _replyPacingGate.Dispose();
        _wbiGate.Dispose();
    }

    private async Task<HttpResponseMessage> SendBiliRequestAsync(
        HttpMethod method,
        string url,
        bool attachSessionCookies,
        IReadOnlyDictionary<string, string>? formContent,
        CancellationToken ct,
        BilibiliSessionData? sessionOverride = null,
        bool useReplyPacing = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException(UiText.Get("只允许访问受信任的 HTTPS 接口。"));

        if (useReplyPacing)
            await PaceGateAsync(_replyPacingGate, _replyRequestInterval, isReply: true, ct);
        else
            await PaceGateAsync(_pacingGate, _minRequestInterval, isReply: false, ct);

        return await SendBiliRequestCoreAsync(method, url, attachSessionCookies, formContent, ct, sessionOverride);
    }

    private async Task<HttpResponseMessage> SendBiliRequestCoreAsync(
        HttpMethod method,
        string url,
        bool attachSessionCookies,
        IReadOnlyDictionary<string, string>? formContent,
        CancellationToken ct,
        BilibiliSessionData? sessionOverride)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException(UiText.Get("只允许访问受信任的 HTTPS 接口。"));

        using var req = new HttpRequestMessage(method, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", RefererUrl);
        req.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");

        var activeSession = sessionOverride ?? _session;
        if (attachSessionCookies && activeSession is { IsValid: true } s && IsBilibiliHost(uri.Host))
        {
            string cookieHeader = $"SESSDATA={s.SessData}; bili_jct={s.BiliJct}; DedeUserID={s.DedeUserId}";
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }

        if (formContent is not null)
            req.Content = new FormUrlEncodedContent(formContent);

        return await _http.SendAsync(req, ct);
    }

    private async Task PaceGateAsync(SemaphoreSlim gate, TimeSpan minInterval, bool isReply, CancellationToken ct)
    {
        if (minInterval <= TimeSpan.Zero || Volatile.Read(ref _disposed) != 0) return;
        bool acquired = false;
        try
        {
            await gate.WaitAsync(ct);
            acquired = true;
        }
        catch (ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            return;
        }
        try
        {
            long nowMs = Environment.TickCount64;
            long minIntervalMs = (long)minInterval.TotalMilliseconds;
            long lastTick = isReply ? _lastReplyRequestTickMs : _lastRequestTickMs;
            if (lastTick >= 0)
            {
                long elapsedMs = Math.Max(0L, nowMs - lastTick);
                if (elapsedMs < minIntervalMs)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(minIntervalMs - elapsedMs), ct);
                }
            }
            if (isReply) _lastReplyRequestTickMs = Environment.TickCount64;
            else _lastRequestTickMs = Environment.TickCount64;
        }
        finally
        {
            if (acquired)
            {
                try { gate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<string?> EnsureWbiMixinKeyAsync(CancellationToken ct)
    {
        const long wbiTtlMs = 10L * 60 * 1000;
        if (!string.IsNullOrEmpty(_wbiMixinKey) && _wbiFetchedTickMs >= 0 && Environment.TickCount64 - _wbiFetchedTickMs < wbiTtlMs)
            return _wbiMixinKey;
        if (Volatile.Read(ref _disposed) != 0)
            return _wbiMixinKey;

        bool acquired = false;
        try
        {
            await _wbiGate.WaitAsync(ct);
            acquired = true;
        }
        catch (ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            return _wbiMixinKey;
        }
        try
        {
            if (!string.IsNullOrEmpty(_wbiMixinKey) && _wbiFetchedTickMs >= 0 && Environment.TickCount64 - _wbiFetchedTickMs < wbiTtlMs)
                return _wbiMixinKey;

            using var resp = await SendBiliRequestAsync(
                HttpMethod.Get,
                "https://api.bilibili.com/x/web-interface/nav",
                attachSessionCookies: _session is { IsValid: true },
                formContent: null,
                ct);
            if (!resp.IsSuccessStatusCode) return _wbiMixinKey;

            using var doc = await TryReadJsonDocumentAsync(resp, ct);
            if (doc is not null && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                TryUpdateWbiFromNavData(data);

            return _wbiMixinKey;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"WBI mixin key refresh skipped: {ex.GetType().Name}");
            return _wbiMixinKey;
        }
        finally
        {
            if (acquired)
            {
                try { _wbiGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void TryUpdateWbiFromNavData(JsonElement navData)
    {
        if (navData.ValueKind != JsonValueKind.Object
            || !navData.TryGetProperty("wbi_img", out var wbi)
            || wbi.ValueKind != JsonValueKind.Object)
            return;
        string imgKey = BilibiliWbiSigner.ExtractKeyFromUrl(ReadString(wbi, "img_url"));
        string subKey = BilibiliWbiSigner.ExtractKeyFromUrl(ReadString(wbi, "sub_url"));
        string mixin = BilibiliWbiSigner.ComputeMixinKey(imgKey, subKey);
        if (mixin.Length == 32)
        {
            _wbiMixinKey = mixin;
            _wbiFetchedTickMs = Environment.TickCount64;
        }
    }

    private BilibiliSessionData? EnsureSessionLoaded()
    {
        var current = _session;
        if (current is { IsValid: true }) return current;
        var loaded = _sessionStore.Load();
        if (loaded is { IsValid: true })
        {
            _session = loaded;
            return loaded;
        }
        return _session;
    }

    private BilibiliSessionData RequireSession()
    {
        var session = EnsureSessionLoaded();
        if (session is not { IsValid: true })
            throw new InvalidOperationException(UiText.Get("尚未登录 B 站账号，请先扫码登录。"));
        return session;
    }

    private static BilibiliSessionData ExtractCookiesFromPollResponse(HttpResponseMessage resp, string? redirectUrl)
    {
        string sessData = "";
        string biliJct = "";
        string dedeUserId = "";

        if (resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (string raw in setCookies)
            {
                int semi = raw.IndexOf(';');
                string pair = semi >= 0 ? raw[..semi] : raw;
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string name = pair[..eq].Trim();
                string value = pair[(eq + 1)..].Trim();
                if (name.Equals("SESSDATA", StringComparison.OrdinalIgnoreCase)) sessData = value;
                else if (name.Equals("bili_jct", StringComparison.OrdinalIgnoreCase)) biliJct = value;
                else if (name.Equals("DedeUserID", StringComparison.OrdinalIgnoreCase)) dedeUserId = value;
            }
        }

        // Fallback: official QR poll data.url also includes SESSDATA, bili_jct, DedeUserID query params
        if ((string.IsNullOrEmpty(sessData) || string.IsNullOrEmpty(biliJct) || string.IsNullOrEmpty(dedeUserId))
            && !string.IsNullOrWhiteSpace(redirectUrl)
            && Uri.TryCreate(redirectUrl, UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.Query))
        {
            foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string key = Uri.UnescapeDataString(part[..eq]);
                string val = Uri.UnescapeDataString(part[(eq + 1)..]);
                if (string.IsNullOrEmpty(sessData) && key.Equals("SESSDATA", StringComparison.OrdinalIgnoreCase)) sessData = val;
                else if (string.IsNullOrEmpty(biliJct) && key.Equals("bili_jct", StringComparison.OrdinalIgnoreCase)) biliJct = val;
                else if (string.IsNullOrEmpty(dedeUserId) && key.Equals("DedeUserID", StringComparison.OrdinalIgnoreCase)) dedeUserId = val;
            }
        }

        return new BilibiliSessionData(sessData, biliJct, dedeUserId, DateTimeOffset.UtcNow);
    }

    internal static string? ExtractPinnedCommentMessage(JsonElement data, long ownerMid = 0)
    {
        var messages = new List<string>();
        const int maxUpSelfReplies = 8;

        static void TryAddReplyMessage(JsonElement replyEl, List<string> target)
        {
            if (replyEl.ValueKind != JsonValueKind.Object) return;
            if (replyEl.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object)
            {
                string msg = ReadString(content, "message").Trim();
                if (msg.Length > 0 && !target.Contains(msg, StringComparer.Ordinal))
                    target.Add(msg);
            }
        }

        static long ReadReplyAuthorMid(JsonElement replyEl)
        {
            if (replyEl.ValueKind != JsonValueKind.Object) return 0;
            long mid = ReadLong(replyEl, "mid");
            if (mid > 0) return mid;
            if (replyEl.TryGetProperty("member", out var member) && member.ValueKind == JsonValueKind.Object)
                return ReadLong(member, "mid");
            return 0;
        }

        long effectiveOwnerMid = ownerMid;

        if (data.TryGetProperty("top", out var top) && top.ValueKind == JsonValueKind.Object)
        {
            if (top.TryGetProperty("upper", out var upperTop))
            {
                TryAddReplyMessage(upperTop, messages);
                if (effectiveOwnerMid <= 0)
                    effectiveOwnerMid = ReadReplyAuthorMid(upperTop);
            }
        }

        if (data.TryGetProperty("upper", out var upperObj) && upperObj.ValueKind == JsonValueKind.Object)
        {
            if (effectiveOwnerMid <= 0)
                effectiveOwnerMid = ReadLong(upperObj, "mid");
            if (upperObj.TryGetProperty("top", out var upperPinned))
                TryAddReplyMessage(upperPinned, messages);
        }

        if (data.TryGetProperty("top_replies", out var topReplies) && topReplies.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in topReplies.EnumerateArray())
                TryAddReplyMessage(r, messages);
        }

        // V2: Also extract non-pinned UP self-replies (and sub-replies where member.mid == ownerMid), bounded to 8.
        if (effectiveOwnerMid > 0
            && data.TryGetProperty("replies", out var replies)
            && replies.ValueKind == JsonValueKind.Array)
        {
            int selfReplyCount = 0;
            foreach (var r in replies.EnumerateArray())
            {
                if (selfReplyCount >= maxUpSelfReplies) break;
                if (ReadReplyAuthorMid(r) == effectiveOwnerMid)
                {
                    int before = messages.Count;
                    TryAddReplyMessage(r, messages);
                    if (messages.Count > before) selfReplyCount++;
                }

                if (selfReplyCount < maxUpSelfReplies
                    && r.TryGetProperty("replies", out var subReplies)
                    && subReplies.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sub in subReplies.EnumerateArray())
                    {
                        if (selfReplyCount >= maxUpSelfReplies) break;
                        if (ReadReplyAuthorMid(sub) == effectiveOwnerMid)
                        {
                            int before = messages.Count;
                            TryAddReplyMessage(sub, messages);
                            if (messages.Count > before) selfReplyCount++;
                        }
                    }
                }
            }
        }

        return messages.Count > 0 ? string.Join("\n", messages) : null;
    }

    private static async Task<BilibiliCleanupResult> ParseCleanupResponseAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        using var doc = await TryReadJsonDocumentAsync(resp, ct);
        if (doc is null)
            return new BilibiliCleanupResult(false, (int)resp.StatusCode, $"HTTP {(int)resp.StatusCode}");

        var root = doc.RootElement;
        int code = ReadInt(root, "code", -1);
        string msg = ReadString(root, "message");
        return new BilibiliCleanupResult(code == 0, code, code == 0 ? UiText.Get("已移除") : (string.IsNullOrWhiteSpace(msg) ? UiText.Format($"操作失败（code={code}）") : msg));
    }

    private static string DescribeUnexpectedBody(HttpResponseMessage resp)
    {
        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        return string.IsNullOrWhiteSpace(mediaType)
            ? $"HTTP {(int)resp.StatusCode} non-JSON"
            : $"HTTP {(int)resp.StatusCode} {mediaType}";
    }

    private static async Task<string?> ReadBoundedBodyAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > maxBytes) return null;
                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<JsonDocument?> TryReadJsonDocumentAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        string? body = await ReadBoundedBodyAsync(resp.Content, MaxApiJsonBytes, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                return null;
            }
            return doc;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string NormalizeHttpsImageUrl(string? url)
    {
        string trimmed = (url ?? "").Trim();
        if (trimmed.Length == 0) return "";
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
            return "https:" + trimmed;
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "https://" + trimmed["http://".Length..];
        return trimmed;
    }

    internal static string BuildCompactBiliCoverUrl(string normalizedUrl, Uri uri) =>
        BuildDisplayBiliCoverUrl(normalizedUrl, uri, 320, 180);

    internal static string BuildDisplayBiliCoverUrl(string normalizedUrl, Uri uri, int width, int height)
    {
        if (width > 0 && height > 0
            && (uri.Host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("hdslb.com", StringComparison.OrdinalIgnoreCase))
            && !normalizedUrl.Contains('@', StringComparison.Ordinal)
            && !normalizedUrl.Contains('?', StringComparison.Ordinal))
        {
            return $"{normalizedUrl}@{width}w_{height}h.webp";
        }
        return normalizedUrl;
    }

    private static bool IsBilibiliHost(string host) =>
        host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase);

    private static string ReadString(JsonElement obj, string prop, string fallback = "") =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? fallback)
            : fallback;

    private static int ReadInt(JsonElement obj, string prop, int fallback = 0)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sv)) return sv;
        return fallback;
    }

    private static long ReadLong(JsonElement obj, string prop, long fallback = 0)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sv)) return sv;
        return fallback;
    }
}
