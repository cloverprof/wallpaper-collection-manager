using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using WallArchivist.Services;

internal static class WorkshopDiagnosticsChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestNetworkAndHttpClassification(check);
        TestSteamAndWallpaperEngineDiagnostics(check);
        TestDiskIoAndFallbackDiagnostics(check);
        TestPrivacyRedaction(check);
        TestSendWithFallbackPreservesStatusCodes(check).GetAwaiter().GetResult();
        TestBrowseDualFailurePreservesSecondaryCode(check).GetAwaiter().GetResult();
        TestControllerPopulatesLastDiagnostic(check).GetAwaiter().GetResult();
    }

    private static void TestNetworkAndHttpClassification(Action<bool, string> check)
    {
        var timeout = WorkshopDiagnostics.Classify(new TimeoutException("slow"));
        check(timeout.Code == WorkshopErrorCodes.WorkshopTimeout, "TimeoutException maps to WA-WS-TIMEOUT");

        var canceledAsTimeout = WorkshopDiagnostics.Classify(new TaskCanceledException("HttpClient timeout"), isUserCanceled: false);
        check(canceledAsTimeout.Code == WorkshopErrorCodes.WorkshopTimeout, "Non-user TaskCanceledException maps to WA-WS-TIMEOUT");

        var userCanceled = WorkshopDiagnostics.Classify(new OperationCanceledException(), isUserCanceled: true);
        check(userCanceled.TechnicalDetail == "UserCanceled", "User cancel is tagged distinctly from timeout");

        var sockTimeout = WorkshopDiagnostics.Classify(new HttpRequestException("net", new SocketException((int)SocketError.TimedOut)));
        check(sockTimeout.Code == WorkshopErrorCodes.WorkshopTimeout, "SocketError.TimedOut maps to WA-WS-TIMEOUT");

        var dns = WorkshopDiagnostics.Classify(new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound)));
        check(dns.Code == WorkshopErrorCodes.WorkshopDns, "SocketError.HostNotFound maps to WA-WS-DNS");

        var dnsEnum = WorkshopDiagnostics.Classify(new HttpRequestException(HttpRequestError.NameResolutionError, "dns"));
        check(dnsEnum.Code == WorkshopErrorCodes.WorkshopDns, "HttpRequestError.NameResolutionError maps to WA-WS-DNS");

        var tls = WorkshopDiagnostics.Classify(new HttpRequestException("tls", new AuthenticationException("cert")));
        check(tls.Code == WorkshopErrorCodes.WorkshopTls, "AuthenticationException maps to WA-WS-TLS");

        var tlsEnum = WorkshopDiagnostics.Classify(new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"));
        check(tlsEnum.Code == WorkshopErrorCodes.WorkshopTls, "HttpRequestError.SecureConnectionError maps to WA-WS-TLS");

        var reset = WorkshopDiagnostics.Classify(new HttpRequestException("reset", new SocketException((int)SocketError.ConnectionReset)));
        check(reset.Code == WorkshopErrorCodes.WorkshopNetwork, "SocketError.ConnectionReset maps to WA-WS-NET");

        var refused = WorkshopDiagnostics.Classify(new SocketException((int)SocketError.ConnectionRefused));
        check(refused.Code == WorkshopErrorCodes.WorkshopNetwork, "SocketError.ConnectionRefused maps to WA-WS-NET");

        var rateLimit = WorkshopDiagnostics.Classify(new WorkshopHttpRateLimitException(TimeSpan.FromSeconds(42)));
        check(rateLimit.Code == WorkshopErrorCodes.WorkshopRateLimited
            && rateLimit.RetryAfterSeconds == 42
            && rateLimit.Message.Contains("42", StringComparison.Ordinal),
            "WorkshopHttpRateLimitException maps to WA-WS-429 with remaining wait seconds");

        var http429 = WorkshopDiagnostics.Classify(new HttpRequestException("too many", null, HttpStatusCode.TooManyRequests));
        check(http429.Code == WorkshopErrorCodes.WorkshopRateLimited, "HTTP 429 maps to WA-WS-429");

        var challenge = WorkshopDiagnostics.Classify(new WorkshopHttpChallengeException());
        check(challenge.Code == WorkshopErrorCodes.WorkshopForbidden && challenge.HttpStatusCode == 403,
            "WorkshopHttpChallengeException maps to WA-WS-403");

        var http403NoKey = WorkshopDiagnostics.Classify(new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden), hasUserApiKey: false);
        var http403Key = WorkshopDiagnostics.Classify(new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden), hasUserApiKey: true);
        check(http403NoKey.Code == WorkshopErrorCodes.WorkshopForbidden
            && http403Key.Code == WorkshopErrorCodes.WorkshopForbidden
            && http403NoKey.Message != http403Key.Message,
            "HTTP 403 maps to WA-WS-403 and distinguishes API Key vs web block");

        var http401 = WorkshopDiagnostics.Classify(new HttpRequestException("unauth", null, HttpStatusCode.Unauthorized), hasUserApiKey: true);
        check(http401.Code == WorkshopErrorCodes.WorkshopUnauthorized && http401.HttpStatusCode == 401,
            "HTTP 401 maps to WA-WS-401");

        var http404 = WorkshopDiagnostics.Classify(new HttpRequestException("missing", null, HttpStatusCode.NotFound));
        var http410 = WorkshopDiagnostics.Classify(new HttpRequestException("gone", null, HttpStatusCode.Gone));
        check(http404.Code == WorkshopErrorCodes.WorkshopNotFound && http410.Code == WorkshopErrorCodes.WorkshopNotFound,
            "HTTP 404/410 map to WA-WS-404");

        var http502 = WorkshopDiagnostics.Classify(new HttpRequestException("gw", null, HttpStatusCode.BadGateway));
        var http503 = WorkshopDiagnostics.Classify(new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable));
        check(http502.Code == WorkshopErrorCodes.WorkshopServerError
            && http502.HttpStatusCode == 502
            && http503.Code == WorkshopErrorCodes.WorkshopServerError,
            "HTTP 5xx maps to WA-WS-5XX preserving status code");

        var parseEx = WorkshopDiagnostics.Classify(new WorkshopHttpParseException("bad html"));
        var jsonEx = WorkshopDiagnostics.Classify(new JsonException("bad json"));
        var legacyParse = WorkshopDiagnostics.Classify(new HttpRequestException("Unrecognized Steam Workshop browse HTML response."));
        check(parseEx.Code == WorkshopErrorCodes.WorkshopParse
            && jsonEx.Code == WorkshopErrorCodes.WorkshopParse
            && legacyParse.Code == WorkshopErrorCodes.WorkshopParse,
            "HTML/JSON parse failures map to WA-WS-PARSE");
    }

    private static void TestSteamAndWallpaperEngineDiagnostics(Action<bool, string> check)
    {
        var notRunning = WorkshopDiagnostics.TryClassifySteamInitError(isSteamRunning: false, "");
        check(notRunning.Code == WorkshopErrorCodes.SteamNotRunning
            && notRunning.PrimaryAction == WorkshopDiagnosticAction.LaunchSteam,
            "Steam not running classifies as WA-STM-001 with LaunchSteam action");

        var notLoggedIn = WorkshopDiagnostics.TryClassifySteamInitError(isSteamRunning: true, "User is not logged on");
        check(notLoggedIn.Code == WorkshopErrorCodes.SteamNotLoggedIn,
            "Steam logon error classifies as WA-STM-002");

        var initFail = WorkshopDiagnostics.TryClassifySteamInitError(isSteamRunning: true, "Cannot connect to app");
        check(initFail.Code == WorkshopErrorCodes.SteamInitFailed,
            "Other native Steam init error classifies as WA-STM-003");

        var dllFail = WorkshopDiagnostics.Classify(new DllNotFoundException("steam_api64.dll"));
        check(dllFail.Code == WorkshopErrorCodes.SteamInitFailed, "DllNotFoundException maps to WA-STM-003");

        var stalled = WorkshopDiagnostics.SteamDownloadStalled(3);
        check(stalled.Code == WorkshopErrorCodes.SteamDownloadStalled, "Download stall uses WA-STM-004");

        var weMissing = WorkshopDiagnostics.WeNotInstalled();
        check(weMissing.Code == WorkshopErrorCodes.WeNotInstalled, "Missing WE uses WA-WE-001");

        var weNotRunning = WorkshopDiagnostics.WeNotRunning();
        var weLaunchFail = WorkshopDiagnostics.WeLaunchFailed("AccessDenied");
        check(weNotRunning.Code == WorkshopErrorCodes.WeNotRunningOrLaunchFailed
            && weNotRunning.PrimaryAction == WorkshopDiagnosticAction.LaunchWallpaperEngine
            && weLaunchFail.Code == WorkshopErrorCodes.WeNotRunningOrLaunchFailed,
            "WE not running / launch failed use WA-WE-002");

        var weTimeout = WorkshopDiagnostics.WeIpcTimeout(exitCode: 7);
        check(weTimeout.Code == WorkshopErrorCodes.WeIpcTimeout
            && weTimeout.Message.Contains('7'),
            "WE IPC timeout / non-zero exit uses WA-WE-003");

        var cdn = WorkshopDiagnostics.CdnUnavailable(5, 6);
        check(cdn.Code == WorkshopErrorCodes.CdnUnavailable && cdn.Message.Contains("5/6", StringComparison.Ordinal),
            "Mass thumbnail failures use WA-CDN-001");
    }

    private static void TestDiskIoAndFallbackDiagnostics(Action<bool, string> check)
    {
        var diskFull112 = new IOException("full") { HResult = unchecked((int)0x80070070) };
        var diskFull39 = new IOException("handle full") { HResult = unchecked((int)0x80070027) };
        check(WorkshopDiagnostics.IsDiskFullException(diskFull112)
            && WorkshopDiagnostics.IsDiskFullException(diskFull39)
            && WorkshopDiagnostics.Classify(diskFull112).Code == WorkshopErrorCodes.DiskFull
            && WorkshopDiagnostics.Classify(diskFull39).Code == WorkshopErrorCodes.DiskFull,
            "ERROR_DISK_FULL (112) and ERROR_HANDLE_DISK_FULL (39) map to WA-DISK-001");

        var lowSpace = WorkshopDiagnostics.DiskSpaceLow(500L * 1024 * 1024, 120L * 1024 * 1024);
        check(lowSpace.Code == WorkshopErrorCodes.DiskFull && lowSpace.Message.Contains("MB", StringComparison.Ordinal),
            "DiskSpaceLow formats compact sizes with WA-DISK-001");

        var normalIo = WorkshopDiagnostics.Classify(new IOException("locked"));
        var unauth = WorkshopDiagnostics.Classify(new UnauthorizedAccessException("denied"));
        check(normalIo.Code == WorkshopErrorCodes.LocalIo && unauth.Code == WorkshopErrorCodes.LocalIo,
            "Ordinary IO and permission errors map to WA-IO-001");

        var unknown = WorkshopDiagnostics.Classify(new InvalidCastException("weird"));
        check(unknown.Code == WorkshopErrorCodes.WorkshopUnknown, "Unknown exception maps to WA-WS-ERR");

        var wrapped = new WorkshopDiagnosticException(WorkshopDiagnostics.WeNotInstalled());
        check(WorkshopDiagnostics.Classify(wrapped).Code == WorkshopErrorCodes.WeNotInstalled
            && wrapped.Message.Contains(WorkshopErrorCodes.WeNotInstalled, StringComparison.Ordinal),
            "WorkshopDiagnosticException preserves structured diagnostic and code in Message");
    }

    private static void TestPrivacyRedaction(Action<bool, string> check)
    {
        var diag = new WorkshopDiagnostic(
            Code: WorkshopErrorCodes.WorkshopNetwork,
            Title: "Network Error",
            Message: "Failed",
            TechnicalDetail: @"https://api.steampowered.com/?key=SECRET999999&appid=431960 C:\Users\Alice\AppData\foo deadbeef0123456789abcdef0123");
        var report = diag.FormatClipboardText(@"C:\Users\Alice\WallArchivist");
        check(!report.Contains("SECRET999999", StringComparison.Ordinal)
            && !report.Contains("Alice", StringComparison.Ordinal)
            && !report.Contains("deadbeef0123456789abcdef0123", StringComparison.Ordinal)
            && report.Contains("[REDACTED]", StringComparison.Ordinal)
            && report.Contains("%USERPROFILE%", StringComparison.Ordinal)
            && report.Contains(WorkshopDiagnostics.Steamcommunity302Url, StringComparison.Ordinal),
            "Clipboard diagnostic text redacts secrets/paths and includes Steamcommunity 302 link for network errors");

        string[] toolCodes =
        [
            WorkshopErrorCodes.WorkshopTimeout,
            WorkshopErrorCodes.WorkshopNetwork,
            WorkshopErrorCodes.WorkshopDns,
            WorkshopErrorCodes.WorkshopTls,
            WorkshopErrorCodes.CdnUnavailable
        ];
        string[] nonToolCodes =
        [
            WorkshopErrorCodes.WorkshopNotFound,
            WorkshopErrorCodes.SteamNotRunning,
            WorkshopErrorCodes.WeNotInstalled,
            WorkshopErrorCodes.DiskFull,
            WorkshopErrorCodes.WorkshopUnauthorized
        ];
        check(toolCodes.All(WorkshopDiagnostics.RecommendsSteamcommunity302)
            && nonToolCodes.All(c => !WorkshopDiagnostics.RecommendsSteamcommunity302(c)),
            "RecommendsSteamcommunity302 matches exactly the 5 network/CDN error codes");
        check(!WorkshopDiagnostics.SteamNotRunning().FormatClipboardText().Contains(WorkshopDiagnostics.Steamcommunity302Url, StringComparison.Ordinal),
            "Non-network diagnostics do not append Steamcommunity 302 link");
    }

    private static async Task TestSendWithFallbackPreservesStatusCodes(Action<bool, string> check)
    {
        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.BadGateway })
        {
            var handler = new StubHandler(status, "<html><body>plain error</body></html>");
            Exception? caught = null;
            try
            {
                await WorkshopSubscriptions.BrowseWorkshopHttpAsync(
                    new WorkshopSearchQuery { SearchText = "test" },
                    CancellationToken.None,
                    handler);
            }
            catch (Exception ex)
            {
                caught = ex;
            }
            check(caught is HttpRequestException hre && hre.StatusCode == status,
                $"BrowseWorkshopHttpAsync preserves HTTP {(int)status} status code");
        }

        // Unrecognized HTML body must throw WorkshopHttpParseException -> WA-WS-PARSE
        var badHtmlHandler = new StubHandler(HttpStatusCode.OK, "<html><body>not a steam workshop page</body></html>");
        Exception? parseCaught = null;
        try
        {
            await WorkshopSubscriptions.BrowseWorkshopHttpAsync(
                new WorkshopSearchQuery { SearchText = "test" },
                CancellationToken.None,
                badHtmlHandler);
        }
        catch (Exception ex)
        {
            parseCaught = ex;
        }
        check(parseCaught is WorkshopHttpParseException
            && WorkshopDiagnostics.Classify(parseCaught).Code == WorkshopErrorCodes.WorkshopParse,
            "Unrecognized HTML shell throws WorkshopHttpParseException mapped to WA-WS-PARSE");

        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
    }

    private static async Task TestBrowseDualFailurePreservesSecondaryCode(Action<bool, string> check)
    {
        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        var handler = new StubHandler(HttpStatusCode.BadGateway, "502");
        Exception? caught = null;
        try
        {
            await WorkshopSubscriptions.BrowseWorkshopAsync(
                executable: null,
                query: new WorkshopSearchQuery { SearchText = "test" },
                cancellation: CancellationToken.None,
                httpHandlerOverride: handler,
                nativeBrowseOverride: (_, _) => throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamNotRunning()));
        }
        catch (Exception ex)
        {
            caught = ex;
        }
        var diag = caught is not null ? WorkshopDiagnostics.Classify(caught) : null;
        check(diag is not null
            && diag.Code == WorkshopErrorCodes.SteamNotRunning
            && diag.SecondaryCode == WorkshopErrorCodes.WorkshopServerError
            && diag.CodeChipText == "WA-STM-001 · WA-WS-5XX",
            "BrowseWorkshopAsync preserves root HTTP failure code as SecondaryCode when native Steam fallback also fails");

        // Verify non-429 circuit clears on explicit Retry, while active 429 stays honored.
        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        var rateHandler = new StubHandler(HttpStatusCode.TooManyRequests, "429", retryAfterSeconds: 30);
        try
        {
            await WorkshopSubscriptions.BrowseWorkshopHttpAsync(new WorkshopSearchQuery(), CancellationToken.None, rateHandler);
        }
        catch (WorkshopHttpRateLimitException) { }
        WorkshopSubscriptions.ResetHttpBrowseCircuitForRetry();
        check(WorkshopSubscriptions.IsHttpRateLimited && WorkshopSubscriptions.HttpRateLimitRemainingSeconds > 0,
            "ResetHttpBrowseCircuitForRetry honors active HTTP 429 Retry-After backoff");

        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
    }

    private static async Task TestControllerPopulatesLastDiagnostic(Action<bool, string> check)
    {
        var mock = new ThrowingGateway(new HttpRequestException("bad", null, HttpStatusCode.ServiceUnavailable));
        using var controller = new WorkshopBrowseController(mock);
        await controller.ExecuteQueryAsync(new WorkshopSearchQuery { SearchText = "x" });
        var snap = controller.GetSnapshot();
        check(snap.LastDiagnostic is { Code: WorkshopErrorCodes.WorkshopServerError }
            && !snap.IsLoading
            && snap.ErrorMessage is not null
            && snap.ErrorMessage.Contains(WorkshopErrorCodes.WorkshopServerError, StringComparison.Ordinal),
            "WorkshopBrowseController populates LastDiagnostic, ErrorMessage with code, and clears IsLoading");
    }

    private sealed class StubHandler(HttpStatusCode status, string body, int? retryAfterSeconds = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html")
            };
            if (retryAfterSeconds is { } sec)
                resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(sec));
            return Task.FromResult(resp);
        }
    }

    private sealed class ThrowingGateway(Exception error) : IWorkshopBrowserGateway
    {
        public WorkshopGatewayCapabilities Capabilities => new();
        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(IReadOnlyList<string> queries, int maxPerQuery, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, IProgress<string>? progress, CancellationToken ct) => Task.FromException<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(error);
        public Task<WorkshopBrowsePage> BrowseAsync(WorkshopSearchQuery query, CancellationToken ct) => Task.FromException<WorkshopBrowsePage>(error);
        public Task<WorkshopBrowsePage> BrowseCollectionsAsync(WorkshopSearchQuery query, CancellationToken ct) => Task.FromException<WorkshopBrowsePage>(error);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<WorkshopBrowsePage> GetAuthorPublishedAsync(ulong authorSteamId, WorkshopSearchQuery query, CancellationToken ct) => Task.FromException<WorkshopBrowsePage>(error);
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
        public Task<WorkshopBrowsePage> GetCollectionChildrenAsync(ulong collectionId, uint page, WallpaperRatingFilter ratingFilter, CancellationToken ct) => Task.FromException<WorkshopBrowsePage>(error);
        public Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(IReadOnlyList<ulong> ids, CancellationToken ct) => Task.FromException<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>(error);
        public Task<WorkshopBrowseItem?> GetItemDetailAsync(ulong workshopId, bool includeAdditionalPreviews, bool includeLongDescription, bool includeChildren, CancellationToken ct) => Task.FromException<WorkshopBrowseItem?>(error);
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) => Task.FromException<WorkshopDetailsLookupResult>(error);
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) => Task.FromException<WorkshopSearchPage>(error);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) => Task.FromException<WorkshopSubscribeResult>(error);
        public Task<WorkshopSubscribeResult> SubscribeChunkedAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, int chunkSize, IProgress<int>? progress, CancellationToken ct) => Task.FromException<WorkshopSubscribeResult>(error);
        public Task<WorkshopUnsubscribeResult> UnsubscribeAsync(IReadOnlyList<ulong> ids, IProgress<int>? progress, CancellationToken ct) => Task.FromException<WorkshopUnsubscribeResult>(error);
    }
}
