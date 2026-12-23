using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal static class WorkshopErrorCodes
{
    // Steam client / native Steamworks
    public const string SteamNotRunning = "WA-STM-001";
    public const string SteamNotLoggedIn = "WA-STM-002";
    public const string SteamInitFailed = "WA-STM-003";
    public const string SteamDownloadStalled = "WA-STM-004";

    // Wallpaper Engine
    public const string WeNotInstalled = "WA-WE-001";
    public const string WeNotRunningOrLaunchFailed = "WA-WE-002";
    public const string WeIpcTimeout = "WA-WE-003";

    // Workshop HTTP / network / parsing
    public const string WorkshopTimeout = "WA-WS-TIMEOUT";
    public const string WorkshopDns = "WA-WS-DNS";
    public const string WorkshopTls = "WA-WS-TLS";
    public const string WorkshopNetwork = "WA-WS-NET";
    public const string WorkshopRateLimited = "WA-WS-429";
    public const string WorkshopForbidden = "WA-WS-403";
    public const string WorkshopUnauthorized = "WA-WS-401";
    public const string WorkshopNotFound = "WA-WS-404";
    public const string WorkshopServerError = "WA-WS-5XX";
    public const string WorkshopParse = "WA-WS-PARSE";
    public const string WorkshopUnknown = "WA-WS-ERR";

    // Steam image CDN & local disk / IO
    public const string CdnUnavailable = "WA-CDN-001";
    public const string DiskFull = "WA-DISK-001";
    public const string LocalIo = "WA-IO-001";
}

internal enum WorkshopDiagnosticAction
{
    None,
    Retry,
    LaunchSteam,
    LaunchWallpaperEngine,
    OpenBrowser,
    RetryWebOnly
}

/// <summary>
/// Pure, UI-agnostic diagnostic record for Workshop, Steam, Wallpaper Engine, CDN, and disk errors.
/// Contains no secrets, API keys, or local user paths.
/// </summary>
internal sealed record WorkshopDiagnostic(
    string Code,
    string Title,
    string Message,
    WorkshopDiagnosticAction PrimaryAction = WorkshopDiagnosticAction.Retry,
    WorkshopDiagnosticAction SecondaryAction = WorkshopDiagnosticAction.None,
    int? RetryAfterSeconds = null,
    int? HttpStatusCode = null,
    string? SecondaryCode = null,
    string? TechnicalDetail = null)
{
    public string CodeChipText =>
        string.IsNullOrWhiteSpace(SecondaryCode) ? Code : $"{Code} · {SecondaryCode}";

    public string FormatCompactLine() => $"[{CodeChipText}] {Message}";

    public string FormatClipboardText(string? context = null)
    {
        var sb = new StringBuilder(256);
        sb.Append("Code: ").AppendLine(CodeChipText);
        if (HttpStatusCode is { } status)
            sb.Append("HTTP: ").AppendLine(status.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (RetryAfterSeconds is { } wait)
            sb.Append("RetryAfter: ").Append(wait).AppendLine("s");
        if (!string.IsNullOrWhiteSpace(context))
            sb.Append("Context: ").AppendLine(WorkshopDiagnostics.RedactSensitive(context));
        sb.Append("Title: ").AppendLine(Title);
        sb.Append("Message: ").AppendLine(Message);
        if (!string.IsNullOrWhiteSpace(TechnicalDetail))
            sb.Append("Detail: ").AppendLine(WorkshopDiagnostics.RedactSensitive(TechnicalDetail));
        if (WorkshopDiagnostics.RecommendsSteamcommunity302(Code))
            sb.Append("Reference: Steamcommunity 302 - ").AppendLine(WorkshopDiagnostics.Steamcommunity302Url);
        sb.Append("TimeUtc: ").AppendLine(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Raised when an operation has already resolved a structured <see cref="WorkshopDiagnostic"/>
/// (e.g., Steam not running, WE not installed, disk full, or HTTP+native dual failure).
/// Inherits <see cref="InvalidOperationException"/> so existing callers keep working seamlessly.
/// </summary>
internal sealed class WorkshopDiagnosticException : InvalidOperationException
{
    public WorkshopDiagnosticException(WorkshopDiagnostic diagnostic, Exception? innerException = null)
        : base(diagnostic.FormatCompactLine(), innerException)
    {
        Diagnostic = diagnostic;
    }

    public WorkshopDiagnostic Diagnostic { get; }
}

/// <summary>
/// Raised when Steam returns HTTP 429 Too Many Requests so callers can honor <c>Retry-After</c>
/// backoff instead of retrying blindly.
/// </summary>
internal sealed class WorkshopHttpRateLimitException : HttpRequestException
{
    public WorkshopHttpRateLimitException(TimeSpan retryAfter, string? message = null)
        : base(message ?? $"Steam Workshop rate-limited (HTTP 429); backing off for {(int)Math.Ceiling(retryAfter.TotalSeconds)}s.",
            null, HttpStatusCode.TooManyRequests)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan RetryAfter { get; }
}

/// <summary>
/// Raised when Steam or an intermediary proxy returns an anti-bot / CAPTCHA challenge page.
/// WallArchivist never attempts to bypass challenges; callers trip the circuit and fall back to
/// native <c>ISteamUGC</c> or surface a browser-open action.
/// </summary>
internal sealed class WorkshopHttpChallengeException : HttpRequestException
{
    public WorkshopHttpChallengeException(string? message = null)
        : base(message ?? "Steam Workshop returned an anti-bot or CAPTCHA challenge page; tripping circuit breaker.")
    {
    }
}

/// <summary>
/// Raised when Steam returns an HTML shell that cannot be recognized as a Workshop browse page.
/// </summary>
internal sealed class WorkshopHttpParseException : FormatException
{
    public WorkshopHttpParseException(string? message = null, Exception? innerException = null)
        : base(message ?? "Unrecognized Steam Workshop response structure.", innerException)
    {
    }
}

internal static class WorkshopDiagnostics
{
    public const string Steamcommunity302Url = "https://www.dogfight360.com/blog/18682/";

    private const int Win32ErrorHandleDiskFull = 39;
    private const int Win32ErrorDiskFull = 112;

    public static bool RecommendsSteamcommunity302(string? code) => code is
        WorkshopErrorCodes.WorkshopTimeout
        or WorkshopErrorCodes.WorkshopNetwork
        or WorkshopErrorCodes.WorkshopDns
        or WorkshopErrorCodes.WorkshopTls
        or WorkshopErrorCodes.CdnUnavailable;

    private static readonly Regex ApiKeyQueryRegex = new(
        @"([?&](?:key|token|api_key|secret)=)[^&\s]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WindowsUserPathRegex = new(
        @"[A-Za-z]:\\Users\\[^\\/\s]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LongHexOrTokenRegex = new(
        @"\b[A-Fa-f0-9]{24,}\b",
        RegexOptions.Compiled);

    public static string RedactSensitive(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        string value = ApiKeyQueryRegex.Replace(input.Trim(), "$1[REDACTED]");
        value = WindowsUserPathRegex.Replace(value, @"%USERPROFILE%");
        value = LongHexOrTokenRegex.Replace(value, "[REDACTED]");
        return value.Length > 200 ? value[..197] + "…" : value;
    }

    public static bool IsDiskFullException(IOException ex)
    {
        int code = ex.HResult & 0xFFFF;
        return code is Win32ErrorDiskFull or Win32ErrorHandleDiskFull;
    }

    public static WorkshopDiagnostic SteamNotRunning(WorkshopDiagnostic? httpCause = null)
    {
        string msg = httpCause is null
            ? UiText.Get("未检测到运行中的 Steam 客户端。请先启动 Steam 后重试，或切换为仅用网页模式浏览。")
            : UiText.Format($"网页通道不可用（{httpCause.Code}），且未检测到运行中的 Steam 客户端。请启动 Steam 或稍后重试。");
        return new WorkshopDiagnostic(
            Code: WorkshopErrorCodes.SteamNotRunning,
            Title: UiText.Get("Steam 未启动"),
            Message: msg,
            PrimaryAction: WorkshopDiagnosticAction.LaunchSteam,
            SecondaryAction: httpCause is null ? WorkshopDiagnosticAction.RetryWebOnly : WorkshopDiagnosticAction.OpenBrowser,
            SecondaryCode: httpCause?.Code,
            TechnicalDetail: httpCause?.TechnicalDetail);
    }

    public static WorkshopDiagnostic SteamNotLoggedIn() => new(
        Code: WorkshopErrorCodes.SteamNotLoggedIn,
        Title: UiText.Get("Steam 未登录"),
        Message: UiText.Get("Steam 客户端已运行但尚未登录账号。请完成登录后重试。"),
        PrimaryAction: WorkshopDiagnosticAction.LaunchSteam,
        SecondaryAction: WorkshopDiagnosticAction.Retry);

    public static WorkshopDiagnostic SteamInitFailed(string? rawReason = null, WorkshopDiagnostic? httpCause = null)
    {
        string msg = httpCause is null
            ? UiText.Get("无法初始化 Steam 本地接口。请确认 Steam 已登录、当前账号拥有 Wallpaper Engine，且安装文件完整。")
            : UiText.Format($"网页通道不可用（{httpCause.Code}），且 Steam 本地接口初始化失败。请确认账号拥有 Wallpaper Engine 或验证文件完整性。");
        return new WorkshopDiagnostic(
            Code: WorkshopErrorCodes.SteamInitFailed,
            Title: UiText.Get("Steam 接口初始化失败"),
            Message: msg,
            PrimaryAction: WorkshopDiagnosticAction.LaunchSteam,
            SecondaryAction: httpCause is null ? WorkshopDiagnosticAction.Retry : WorkshopDiagnosticAction.OpenBrowser,
            SecondaryCode: httpCause?.Code,
            TechnicalDetail: RedactSensitive(rawReason ?? httpCause?.TechnicalDetail));
    }

    public static WorkshopDiagnostic SteamDownloadStalled(int stalledCount) => new(
        Code: WorkshopErrorCodes.SteamDownloadStalled,
        Title: UiText.Get("Steam 下载无进展"),
        Message: stalledCount > 1
            ? UiText.Format($"有 {stalledCount} 项下载长时间未收到 Steam 进度，请检查 Steam 下载队列或网络状态。")
            : UiText.Get("下载长时间未收到 Steam 进度，请检查 Steam 下载队列或网络状态。"),
        PrimaryAction: WorkshopDiagnosticAction.LaunchSteam,
        SecondaryAction: WorkshopDiagnosticAction.Retry);

    public static WorkshopDiagnostic WeNotInstalled() => new(
        Code: WorkshopErrorCodes.WeNotInstalled,
        Title: UiText.Get("未找到 Wallpaper Engine"),
        Message: UiText.Get("未能定位 Wallpaper Engine 安装路径。请确认已通过 Steam 安装并至少启动过一次。"),
        PrimaryAction: WorkshopDiagnosticAction.LaunchSteam,
        SecondaryAction: WorkshopDiagnosticAction.Retry);

    public static WorkshopDiagnostic WeNotRunning() => new(
        Code: WorkshopErrorCodes.WeNotRunningOrLaunchFailed,
        Title: UiText.Get("Wallpaper Engine 未运行"),
        Message: UiText.Get("Wallpaper Engine 尚未运行。请先启动后再应用或配置壁纸。"),
        PrimaryAction: WorkshopDiagnosticAction.LaunchWallpaperEngine,
        SecondaryAction: WorkshopDiagnosticAction.Retry);

    public static WorkshopDiagnostic WeLaunchFailed(string? rawReason = null) => new(
        Code: WorkshopErrorCodes.WeNotRunningOrLaunchFailed,
        Title: UiText.Get("Wallpaper Engine 启动失败"),
        Message: UiText.Get("无法启动 Wallpaper Engine 主程序。请确认安装目录完整且未被安全软件拦截。"),
        PrimaryAction: WorkshopDiagnosticAction.Retry,
        SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
        TechnicalDetail: RedactSensitive(rawReason));

    public static WorkshopDiagnostic WeIpcTimeout(int? exitCode = null) => new(
        Code: WorkshopErrorCodes.WeIpcTimeout,
        Title: UiText.Get("Wallpaper Engine 通信超时"),
        Message: exitCode is { } code && code != 0
            ? UiText.Format($"Wallpaper Engine 命令执行失败（退出码 {code}），请等主窗口就绪后再试。")
            : UiText.Get("Wallpaper Engine 暂未响应，请确认其主窗口已打开后再试。"),
        PrimaryAction: WorkshopDiagnosticAction.LaunchWallpaperEngine,
        SecondaryAction: WorkshopDiagnosticAction.Retry,
        TechnicalDetail: exitCode is { } ec ? $"ExitCode={ec}" : "IPC timeout");

    public static WorkshopDiagnostic NotFound(int unavailableCount = 1) => new(
        Code: WorkshopErrorCodes.WorkshopNotFound,
        Title: UiText.Get("工坊内容不存在"),
        Message: unavailableCount > 1
            ? UiText.Format($"请求的 {unavailableCount} 个工坊条目均不存在、已删除、设为私密或不属于 Wallpaper Engine。")
            : UiText.Get("该工坊条目或合集不存在、已删除、设为私密或不属于 Wallpaper Engine。"),
        PrimaryAction: WorkshopDiagnosticAction.OpenBrowser,
        SecondaryAction: WorkshopDiagnosticAction.Retry,
        HttpStatusCode: 404);

    public static WorkshopDiagnostic CdnUnavailable(int failedCount, int totalAttempted) => new(
        Code: WorkshopErrorCodes.CdnUnavailable,
        Title: UiText.Get("封面图片加载受阻"),
        Message: UiText.Format($"本页有 {failedCount}/{totalAttempted} 张封面加载失败，通常是 Steam 图片 CDN 连不上，并非程序卡死。可尝试 Steamcommunity 302（https://www.dogfight360.com/blog/18682/），若与代理同开请注意 hosts 冲突。"),
        PrimaryAction: WorkshopDiagnosticAction.Retry,
        SecondaryAction: WorkshopDiagnosticAction.None,
        TechnicalDetail: $"CoverFailures={failedCount}/{totalAttempted}");

    public static WorkshopDiagnostic DiskSpaceLow(long requiredBytes, long availableBytes) => new(
        Code: WorkshopErrorCodes.DiskFull,
        Title: UiText.Get("磁盘空间不足"),
        Message: requiredBytes > 0 && availableBytes >= 0
            ? UiText.Format($"下载目录剩余空间不足（可用 {FormatCompactBytes(availableBytes)}，预计需要 {FormatCompactBytes(requiredBytes)}）。请清理磁盘空间后重试。")
            : UiText.Get("目标磁盘空间不足，无法继续下载或写入文件。请清理磁盘空间后重试。"),
        PrimaryAction: WorkshopDiagnosticAction.Retry,
        SecondaryAction: WorkshopDiagnosticAction.None,
        TechnicalDetail: requiredBytes > 0 ? $"Required={requiredBytes}, Available={availableBytes}" : "ERROR_DISK_FULL");

    public static WorkshopDiagnostic TryClassifySteamInitError(bool isSteamRunning, string? nativeErrorText)
    {
        string text = (nativeErrorText ?? "").Trim();
        if (!isSteamRunning
            || text.Contains("not running", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no running steam", StringComparison.OrdinalIgnoreCase)
            || text.Contains("steam client is not", StringComparison.OrdinalIgnoreCase))
        {
            return SteamNotRunning() with { TechnicalDetail = RedactSensitive(text) };
        }

        if (text.Contains("not logged", StringComparison.OrdinalIgnoreCase)
            || text.Contains("logon", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no connection", StringComparison.OrdinalIgnoreCase)
            || text.Contains("offline", StringComparison.OrdinalIgnoreCase))
        {
            return SteamNotLoggedIn() with { TechnicalDetail = RedactSensitive(text) };
        }

        return SteamInitFailed(text);
    }

    public static WorkshopDiagnostic Classify(
        Exception ex,
        bool hasUserApiKey = false,
        bool isUserCanceled = false,
        string? contextHint = null)
    {
        ArgumentNullException.ThrowIfNull(ex);

        if (ex is WorkshopDiagnosticException diagEx)
            return diagEx.Diagnostic;

        if (ex is WorkshopHttpRateLimitException rateEx)
        {
            int waitSec = (int)Math.Clamp(Math.Ceiling(rateEx.RetryAfter.TotalSeconds), 1, 300);
            return new WorkshopDiagnostic(
                Code: WorkshopErrorCodes.WorkshopRateLimited,
                Title: UiText.Get("请求过于频繁"),
                Message: UiText.Format($"Steam 接口触发限流（HTTP 429），请在 {waitSec} 秒后重试，或启动 Steam 使用本地接口。"),
                PrimaryAction: WorkshopDiagnosticAction.Retry,
                SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
                RetryAfterSeconds: waitSec,
                HttpStatusCode: 429,
                TechnicalDetail: $"RetryAfter={waitSec}s");
        }

        if (ex is WorkshopHttpChallengeException)
        {
            return new WorkshopDiagnostic(
                Code: WorkshopErrorCodes.WorkshopForbidden,
                Title: UiText.Get("触发网页验证拦截"),
                Message: UiText.Get("Steam 网页或代理返回了安全验证页面，应用不会绕过验证。请改用浏览器打开，或启动 Steam 走本地接口。"),
                PrimaryAction: WorkshopDiagnosticAction.OpenBrowser,
                SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
                HttpStatusCode: 403,
                TechnicalDetail: "Anti-bot / challenge HTML");
        }

        if (ex is WorkshopHttpParseException or JsonException)
        {
            return new WorkshopDiagnostic(
                Code: WorkshopErrorCodes.WorkshopParse,
                Title: UiText.Get("返回数据格式异常"),
                Message: UiText.Get("创意工坊页面结构或返回数据格式异常，可能遇到临时维护或代理改写。请稍后重试或改用浏览器打开。"),
                PrimaryAction: WorkshopDiagnosticAction.Retry,
                SecondaryAction: WorkshopDiagnosticAction.OpenBrowser,
                TechnicalDetail: RedactSensitive(ex.GetType().Name));
        }

        if (ex is HttpRequestException httpEx)
            return ClassifyHttpRequestException(httpEx, hasUserApiKey);

        if (ex is SocketException sockEx)
            return ClassifySocketException(sockEx);

        if (ex is AuthenticationException)
            return BuildTlsDiagnostic(ex.GetType().Name);

        if (ex is TimeoutException)
            return BuildTimeoutDiagnostic(ex.GetType().Name);

        if (ex is OperationCanceledException)
        {
            if (isUserCanceled)
            {
                return new WorkshopDiagnostic(
                    Code: WorkshopErrorCodes.WorkshopUnknown,
                    Title: UiText.Get("操作已取消"),
                    Message: UiText.Get("已取消当前请求。"),
                    PrimaryAction: WorkshopDiagnosticAction.Retry,
                    TechnicalDetail: "UserCanceled");
            }
            return BuildTimeoutDiagnostic(ex.GetType().Name);
        }

        if (ex is IOException ioEx)
        {
            if (IsDiskFullException(ioEx))
                return DiskSpaceLow(requiredBytes: 0, availableBytes: -1);

            return new WorkshopDiagnostic(
                Code: WorkshopErrorCodes.LocalIo,
                Title: UiText.Get("本地文件读写失败"),
                Message: UiText.Get("读写本地缓存或配置失败，请检查文件权限与磁盘状态后重试。"),
                PrimaryAction: WorkshopDiagnosticAction.Retry,
                TechnicalDetail: RedactSensitive(ioEx.GetType().Name));
        }

        if (ex is UnauthorizedAccessException)
        {
            return new WorkshopDiagnostic(
                Code: WorkshopErrorCodes.LocalIo,
                Title: UiText.Get("本地访问权限不足"),
                Message: UiText.Get("没有权限访问所需文件或目录，请检查安全软件拦截或目录权限。"),
                PrimaryAction: WorkshopDiagnosticAction.Retry,
                TechnicalDetail: nameof(UnauthorizedAccessException));
        }

        if (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            return SteamInitFailed(ex.GetType().Name);

        if (ex is InvalidOperationException invEx)
        {
            string m = invEx.Message;
            if (m.Contains("未找到 Wallpaper Engine", StringComparison.OrdinalIgnoreCase)
                || m.Contains("Wallpaper Engine", StringComparison.OrdinalIgnoreCase) && m.Contains("not found", StringComparison.OrdinalIgnoreCase))
                return WeNotInstalled();
            if (m.Contains("未连接", StringComparison.OrdinalIgnoreCase) || m.Contains("无法连接 Steam", StringComparison.OrdinalIgnoreCase))
                return SteamNotRunning();
            if (m.Contains("登录 Steam", StringComparison.OrdinalIgnoreCase))
                return SteamNotLoggedIn();
        }

        return new WorkshopDiagnostic(
            Code: WorkshopErrorCodes.WorkshopUnknown,
            Title: UiText.Get("工坊操作失败"),
            Message: UiText.Get("发生未知异常，请稍后重试；若反复出现可复制诊断信息排查。"),
            PrimaryAction: WorkshopDiagnosticAction.Retry,
            SecondaryAction: WorkshopDiagnosticAction.OpenBrowser,
            TechnicalDetail: RedactSensitive(string.IsNullOrWhiteSpace(contextHint) ? ex.GetType().Name : $"{contextHint}: {ex.GetType().Name}"));
    }

    private static WorkshopDiagnostic ClassifyHttpRequestException(HttpRequestException httpEx, bool hasUserApiKey)
    {
        if (httpEx.StatusCode is { } status)
        {
            int code = (int)status;
            switch (status)
            {
                case HttpStatusCode.TooManyRequests:
                    return new WorkshopDiagnostic(
                        Code: WorkshopErrorCodes.WorkshopRateLimited,
                        Title: UiText.Get("请求过于频繁"),
                        Message: UiText.Get("Steam 接口触发限流（HTTP 429），请等待片刻后重试，或启动 Steam 使用本地接口。"),
                        PrimaryAction: WorkshopDiagnosticAction.Retry,
                        SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
                        HttpStatusCode: 429,
                        TechnicalDetail: "HTTP 429");

                case HttpStatusCode.Unauthorized:
                    return new WorkshopDiagnostic(
                        Code: WorkshopErrorCodes.WorkshopUnauthorized,
                        Title: UiText.Get("API Key 无效"),
                        Message: hasUserApiKey
                            ? UiText.Get("个人 Steam Web API Key 无效或已失效（HTTP 401）。请在右上角工坊设置中更新或清除密钥。")
                            : UiText.Get("接口拒绝未授权访问（HTTP 401），请检查个人 Steam Web API Key 设置。"),
                        PrimaryAction: WorkshopDiagnosticAction.Retry,
                        SecondaryAction: WorkshopDiagnosticAction.OpenBrowser,
                        HttpStatusCode: 401,
                        TechnicalDetail: "HTTP 401");

                case HttpStatusCode.Forbidden:
                    return new WorkshopDiagnostic(
                        Code: WorkshopErrorCodes.WorkshopForbidden,
                        Title: UiText.Get("访问被拒绝"),
                        Message: hasUserApiKey
                            ? UiText.Get("Steam 拒绝了本次请求（HTTP 403），可能是 API Key 权限受限或节点拦截。请检查密钥或改用浏览器打开。")
                            : UiText.Get("Steam 网页拒绝访问或触发风控拦截（HTTP 403）。请稍后重试、切换网络或启动 Steam 使用本地接口。"),
                        PrimaryAction: WorkshopDiagnosticAction.OpenBrowser,
                        SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
                        HttpStatusCode: 403,
                        TechnicalDetail: "HTTP 403");

                case HttpStatusCode.NotFound:
                case HttpStatusCode.Gone:
                    return new WorkshopDiagnostic(
                        Code: WorkshopErrorCodes.WorkshopNotFound,
                        Title: UiText.Get("工坊内容不存在"),
                        Message: UiText.Get("请求的工坊条目或合集不存在、已删除或设为私密。"),
                        PrimaryAction: WorkshopDiagnosticAction.OpenBrowser,
                        SecondaryAction: WorkshopDiagnosticAction.Retry,
                        HttpStatusCode: code,
                        TechnicalDetail: $"HTTP {code}");

                default:
                    if (code >= 500)
                    {
                        return new WorkshopDiagnostic(
                            Code: WorkshopErrorCodes.WorkshopServerError,
                            Title: UiText.Get("Steam 服务暂不可用"),
                            Message: UiText.Format($"Steam 创意工坊服务端异常（HTTP {code}），请稍后重试或启动 Steam 走本地接口。"),
                            PrimaryAction: WorkshopDiagnosticAction.Retry,
                            SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
                            HttpStatusCode: code,
                            TechnicalDetail: $"HTTP {code}");
                    }
                    break;
            }
        }

        // Walk inner exception chain for DNS / TLS / Socket root cause
        for (Exception? cur = httpEx.InnerException; cur is not null; cur = cur.InnerException)
        {
            if (cur is AuthenticationException)
                return BuildTlsDiagnostic($"HttpRequestException->{cur.GetType().Name}");
            if (cur is SocketException sock)
                return ClassifySocketException(sock);
        }

        // Inspect .NET HttpRequestError enum for transport-specific causes
        switch (httpEx.HttpRequestError)
        {
            case HttpRequestError.NameResolutionError:
                return BuildDnsDiagnostic("NameResolutionError");
            case HttpRequestError.SecureConnectionError:
                return BuildTlsDiagnostic("SecureConnectionError");
            case HttpRequestError.InvalidResponse:
                return new WorkshopDiagnostic(
                    Code: WorkshopErrorCodes.WorkshopParse,
                    Title: UiText.Get("返回数据格式异常"),
                    Message: UiText.Get("收到无法解析的 HTTP 响应，可能是代理改写或 Steam 临时异常。请重试或改用浏览器打开。"),
                    PrimaryAction: WorkshopDiagnosticAction.Retry,
                    SecondaryAction: WorkshopDiagnosticAction.OpenBrowser,
                    TechnicalDetail: "InvalidResponse");
            case HttpRequestError.ConnectionError:
            case HttpRequestError.ProxyTunnelError:
            case HttpRequestError.ResponseEnded:
                return BuildNetworkResetDiagnostic(httpEx.HttpRequestError.ToString());
        }

        string msg = httpEx.Message ?? "";
        if (msg.Contains("Unrecognized Steam Workshop", StringComparison.OrdinalIgnoreCase))
        {
            return new WorkshopDiagnostic(
                Code: WorkshopErrorCodes.WorkshopParse,
                Title: UiText.Get("返回数据格式异常"),
                Message: UiText.Get("创意工坊网页结构异常，无法识别结果列表。请稍后重试或改用浏览器打开。"),
                PrimaryAction: WorkshopDiagnosticAction.Retry,
                SecondaryAction: WorkshopDiagnosticAction.OpenBrowser,
                TechnicalDetail: "UnrecognizedHTML");
        }
        if (msg.Contains("429", StringComparison.Ordinal))
        {
            return new WorkshopDiagnostic(
                Code: WorkshopErrorCodes.WorkshopRateLimited,
                Title: UiText.Get("请求过于频繁"),
                Message: UiText.Get("Steam 接口触发限流（HTTP 429），请等待片刻后重试，或启动 Steam 使用本地接口。"),
                PrimaryAction: WorkshopDiagnosticAction.Retry,
                SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
                HttpStatusCode: 429,
                TechnicalDetail: "HTTP 429");
        }
        if (msg.Contains("SSL", StringComparison.OrdinalIgnoreCase) || msg.Contains("TLS", StringComparison.OrdinalIgnoreCase))
            return BuildTlsDiagnostic("TLS");

        return BuildNetworkResetDiagnostic(RedactSensitive(httpEx.GetType().Name));
    }

    private static WorkshopDiagnostic ClassifySocketException(SocketException sockEx) => sockEx.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NoRecovery =>
            BuildDnsDiagnostic($"SocketError.{sockEx.SocketErrorCode}"),
        SocketError.TimedOut =>
            BuildTimeoutDiagnostic($"SocketError.{sockEx.SocketErrorCode}"),
        _ =>
            BuildNetworkResetDiagnostic($"SocketError.{sockEx.SocketErrorCode}")
    };

    private static WorkshopDiagnostic BuildTimeoutDiagnostic(string detail) => new(
        Code: WorkshopErrorCodes.WorkshopTimeout,
        Title: UiText.Get("创意工坊请求超时"),
        Message: UiText.Get("连接 Steam 创意工坊超时，已自动停止等待。可尝试 Steamcommunity 302（https://www.dogfight360.com/blog/18682/）；若同时开启代理软件，请注意检查 hosts 冲突。"),
        PrimaryAction: WorkshopDiagnosticAction.Retry,
        SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
        TechnicalDetail: detail);

    private static WorkshopDiagnostic BuildDnsDiagnostic(string detail) => new(
        Code: WorkshopErrorCodes.WorkshopDns,
        Title: UiText.Get("DNS 解析失败"),
        Message: UiText.Get("无法解析 Steam 创意工坊域名。请检查 DNS 或 hosts；也可尝试 Steamcommunity 302（https://www.dogfight360.com/blog/18682/），若与代理同开请注意 hosts 冲突。"),
        PrimaryAction: WorkshopDiagnosticAction.Retry,
        SecondaryAction: WorkshopDiagnosticAction.OpenBrowser,
        TechnicalDetail: detail);

    private static WorkshopDiagnostic BuildTlsDiagnostic(string detail) => new(
        Code: WorkshopErrorCodes.WorkshopTls,
        Title: UiText.Get("TLS 证书校验异常"),
        Message: UiText.Get("与 Steam 建立加密连接失败。请检查系统时间或抓包工具；也可尝试 Steamcommunity 302（https://www.dogfight360.com/blog/18682/），若与代理同开请注意 hosts 冲突。"),
        PrimaryAction: WorkshopDiagnosticAction.Retry,
        SecondaryAction: WorkshopDiagnosticAction.OpenBrowser,
        TechnicalDetail: detail);

    private static WorkshopDiagnostic BuildNetworkResetDiagnostic(string detail) => new(
        Code: WorkshopErrorCodes.WorkshopNetwork,
        Title: UiText.Get("工坊网络连接中断"),
        Message: UiText.Get("连接 Steam 创意工坊被重置或拒绝。可尝试 Steamcommunity 302（https://www.dogfight360.com/blog/18682/），若与代理软件同开请注意 hosts 冲突。"),
        PrimaryAction: WorkshopDiagnosticAction.Retry,
        SecondaryAction: WorkshopDiagnosticAction.LaunchSteam,
        TechnicalDetail: detail);

    private static string FormatCompactBytes(long bytes)
    {
        if (bytes < 1024L * 1024L)
            return $"{Math.Max(0.1, bytes / 1024.0):0.#} KB";
        if (bytes < 1024L * 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0):0.#} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
    }

    /// <summary>
    /// Attempts to launch the Steam desktop client via known install path or <c>steam://open/main</c>.
    /// Returns true if a launch request was dispatched to Windows.
    /// </summary>
    public static bool TryLaunchSteam(string? steamDirectory = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(steamDirectory))
            {
                string exe = Path.Combine(steamDirectory.Trim(), "steam.exe");
                if (File.Exists(exe))
                {
                    using var p = Process.Start(new ProcessStartInfo
                    {
                        FileName = exe,
                        WorkingDirectory = steamDirectory.Trim(),
                        UseShellExecute = true
                    });
                    return true;
                }
            }

            using var proto = Process.Start(new ProcessStartInfo
            {
                FileName = "steam://open/main",
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"TryLaunchSteam failed: {ex.GetType().Name}");
            return false;
        }
    }
}
