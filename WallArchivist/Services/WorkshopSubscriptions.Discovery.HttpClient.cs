using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace WallArchivist.Services;

internal static partial class WorkshopSubscriptions
{
    private const int HttpDetailsBatchSize = 75;
    private const int HttpMaxSearchConcurrency = 8;
    private const long HttpBrowseCircuitCooldownMs = 60_000;
    private const long HttpBrowseHealthyWindowMs = 300_000;
    private const long HttpChannelStickyWindowMs = 300_000;
    private static readonly Uri PublishedFileDetailsUri = new("https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/");
    private static readonly Uri CollectionDetailsUri = new("https://api.steampowered.com/ISteamRemoteStorage/GetCollectionDetails/v1/");
    private static readonly SemaphoreSlim HttpSearchGate = new(HttpMaxSearchConcurrency, HttpMaxSearchConcurrency);
    private static readonly Lazy<HttpClient> SystemWorkshopHttpClient = new(() => CreateWorkshopHttpClient(useProxy: true));
    private static readonly Lazy<HttpClient> DirectWorkshopHttpClient = new(() => CreateWorkshopHttpClient(useProxy: false));
    private static long _httpBrowseCircuitOpenUntilTickMs;
    private static long _httpBrowseHealthyUntilTickMs;
    private static long _httpBrowseRateLimitedUntilTickMs;
    private static int _httpBrowseConsecutiveFailures;
    // 0 = default (proxy first), 1 = prefer direct, 2 = prefer proxy.
    private static int _preferredHttpChannel;
    private static long _preferredHttpChannelUntilTickMs;

    internal static HttpMessageHandler? HttpTestHandlerOverride { get; set; }
    internal static Func<bool, HttpClient>? HttpClientFactoryOverrideForTesting { get; set; }
    internal static Func<bool>? ShouldAttemptDirectFallbackOverrideForTesting { get; set; }
    internal static Func<long>? ClockTickMsOverrideForTesting { get; set; }

    private static long CurrentTickMs() =>
        ClockTickMsOverrideForTesting?.Invoke() ?? Environment.TickCount64;

    internal static bool IsDirectChannelPreferred =>
        Volatile.Read(ref _preferredHttpChannel) == 1
        && Volatile.Read(ref _preferredHttpChannelUntilTickMs) > CurrentTickMs();

    internal static bool IsHttpRateLimited =>
        Volatile.Read(ref _httpBrowseRateLimitedUntilTickMs) > CurrentTickMs();

    internal static int HttpRateLimitRemainingSeconds
    {
        get
        {
            long remainingMs = Volatile.Read(ref _httpBrowseRateLimitedUntilTickMs) - CurrentTickMs();
            return remainingMs <= 0 ? 0 : (int)Math.Ceiling(remainingMs / 1000.0);
        }
    }

    internal static void ResetHttpBrowseCircuitForRetry()
    {
        // Always honor active HTTP 429 Retry-After backoff; only clear non-429 failure circuits on explicit user retry.
        if (IsHttpRateLimited) return;
        Interlocked.Exchange(ref _httpBrowseCircuitOpenUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseConsecutiveFailures, 0);
    }

    internal static long HttpBrowseCircuitRemainingMs =>
        Math.Max(0L, Volatile.Read(ref _httpBrowseCircuitOpenUntilTickMs) - CurrentTickMs());

    internal static bool IsHttpBrowseCircuitOpen =>
        Volatile.Read(ref _httpBrowseCircuitOpenUntilTickMs) > CurrentTickMs();

    private static bool IsHttpBrowseVerifiedHealthy =>
        Volatile.Read(ref _httpBrowseHealthyUntilTickMs) > CurrentTickMs();

    internal static void ResetHttpBrowseCircuitForTesting()
    {
        Interlocked.Exchange(ref _httpBrowseCircuitOpenUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseHealthyUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseRateLimitedUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseConsecutiveFailures, 0);
        Interlocked.Exchange(ref _preferredHttpChannel, 0);
        Interlocked.Exchange(ref _preferredHttpChannelUntilTickMs, 0);
    }

    private static void RecordHttpChannelSuccess(bool usedProxy)
    {
        Interlocked.Exchange(ref _preferredHttpChannel, usedProxy ? 2 : 1);
        Interlocked.Exchange(ref _preferredHttpChannelUntilTickMs, CurrentTickMs() + HttpChannelStickyWindowMs);
    }

    private static void RecordHttpBrowseSuccess()
    {
        Interlocked.Exchange(ref _httpBrowseConsecutiveFailures, 0);
        Interlocked.Exchange(ref _httpBrowseCircuitOpenUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseRateLimitedUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseHealthyUntilTickMs, CurrentTickMs() + HttpBrowseHealthyWindowMs);
    }

    private static void RecordHttpRateLimit(TimeSpan retryAfter)
    {
        long backoffMs = (long)Math.Clamp(Math.Ceiling(retryAfter.TotalMilliseconds), 1_000, WorkshopSsrParser.MaxRateLimitBackoff.TotalMilliseconds);
        long until = CurrentTickMs() + backoffMs;
        Interlocked.Increment(ref _httpBrowseConsecutiveFailures);
        Interlocked.Exchange(ref _httpBrowseHealthyUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseRateLimitedUntilTickMs, until);
        Interlocked.Exchange(ref _httpBrowseCircuitOpenUntilTickMs, until);
    }

    private static void RecordHttpBrowseFailure(bool tripImmediately)
    {
        int failures = Interlocked.Increment(ref _httpBrowseConsecutiveFailures);
        if (tripImmediately || failures >= 2)
        {
            long now = CurrentTickMs();
            Interlocked.Exchange(ref _httpBrowseHealthyUntilTickMs, 0);
            long target = now + HttpBrowseCircuitCooldownMs;
            // Preserve a longer active Retry-After backoff if one is already set.
            if (Volatile.Read(ref _httpBrowseCircuitOpenUntilTickMs) < target)
                Interlocked.Exchange(ref _httpBrowseCircuitOpenUntilTickMs, target);
        }
    }

    internal sealed record BrowseCardHint(
        ulong Id,
        string? Title,
        string? CreatorName,
        double? StarRating,
        string? PreviewUrl);

    internal sealed record BrowsePageParseResult(
        IReadOnlyList<BrowseCardHint> Cards,
        uint TotalMatching,
        IReadOnlyList<WorkshopRemoteItem>? HydratedItems = null,
        bool IsRecognizedSteamPage = true,
        bool IsChallengePage = false,
        string? EchoedBrowseSort = null,
        IReadOnlyList<WorkshopBrowseItem>? HydratedBrowseItems = null);

    internal static SocketsHttpHandler CreateWorkshopHttpHandlerForConfig(bool useProxy) =>
        new()
        {
            UseCookies = false,
            UseProxy = useProxy,
            Proxy = useProxy ? HttpClient.DefaultProxy : null,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
            ConnectTimeout = TimeSpan.FromSeconds(4),
            MaxConnectionsPerServer = HttpMaxSearchConcurrency,
            EnableMultipleHttp2Connections = false
        };

    private static HttpClient CreateWorkshopHttpClient(bool useProxy)
    {
        var handler = CreateWorkshopHttpHandlerForConfig(useProxy);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(8),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9,zh-CN;q=0.8");
        return client;
    }

    private static bool ShouldAttemptDirectFallback(Uri? targetUri)
    {
        if (ShouldAttemptDirectFallbackOverrideForTesting is { } overrideCheck)
            return overrideCheck();
        if (targetUri is null) return true;
        try
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy is null) return false;
            return !proxy.IsBypassed(targetUri);
        }
        catch
        {
            return true;
        }
    }

    private static async Task<HttpResponseMessage> SendWithFallbackAsync(
        Func<HttpClient, Task<HttpResponseMessage>> sendAsync,
        CancellationToken cancellation,
        Uri? targetUri = null,
        HttpMessageHandler? handlerOverride = null)
    {
        var effectiveHandler = handlerOverride ?? HttpTestHandlerOverride;
        if (effectiveHandler is not null && HttpClientFactoryOverrideForTesting is null)
        {
            using var testClient = new HttpClient(effectiveHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            var resp = await sendAsync(testClient).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = WorkshopSsrParser.ParseRetryAfter(resp);
                RecordHttpRateLimit(retryAfter);
                resp.Dispose();
                throw new WorkshopHttpRateLimitException(retryAfter);
            }
            if (resp.IsSuccessStatusCode || (int)resp.StatusCode < 500)
                return resp;
            int code = (int)resp.StatusCode;
            var status = resp.StatusCode;
            resp.Dispose();
            throw new HttpRequestException($"Steam HTTP returned {code}.", null, status);
        }

        bool canFallback = ShouldAttemptDirectFallback(targetUri);
        bool preferDirect = IsDirectChannelPreferred;
        bool[] channelOrder = canFallback
            ? (preferDirect ? [false, true] : [true, false])
            : [!preferDirect];

        Exception? lastError = null;
        foreach (bool useProxy in channelOrder)
        {
            HttpClient client = HttpClientFactoryOverrideForTesting is { } factory
                ? factory(useProxy)
                : (useProxy ? SystemWorkshopHttpClient.Value : DirectWorkshopHttpClient.Value);
            bool disposeClient = HttpClientFactoryOverrideForTesting is not null;
            try
            {
                var resp = await sendAsync(client).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retryAfter = WorkshopSsrParser.ParseRetryAfter(resp);
                    RecordHttpRateLimit(retryAfter);
                    resp.Dispose();
                    throw new WorkshopHttpRateLimitException(retryAfter);
                }
                if (resp.IsSuccessStatusCode || (int)resp.StatusCode < 500)
                {
                    RecordHttpChannelSuccess(useProxy);
                    return resp;
                }
                int code = (int)resp.StatusCode;
                var status = resp.StatusCode;
                resp.Dispose();
                lastError = new HttpRequestException($"Steam HTTP returned {code}.", null, status);
            }
            catch (WorkshopHttpRateLimitException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                lastError = ex;
            }
            finally
            {
                if (disposeClient)
                    client.Dispose();
            }
        }
        throw lastError ?? new HttpRequestException("Steam HTTP request failed.");
    }

    private static string ReadJsonString(JsonElement obj, string prop) =>
        WorkshopSsrParser.ReadJsonString(obj, prop);

    private static int ReadJsonInt32(JsonElement obj, string prop) =>
        WorkshopSsrParser.ReadJsonInt32(obj, prop);

    private static long ReadJsonInt64(JsonElement obj, string prop) =>
        WorkshopSsrParser.ReadJsonInt64(obj, prop);

    private static ulong ReadJsonUInt64(JsonElement obj, string prop) =>
        WorkshopSsrParser.ReadJsonUInt64(obj, prop);

    private static bool TryReadJsonUInt64(JsonElement obj, string prop, out ulong value) =>
        WorkshopSsrParser.TryReadJsonUInt64(obj, prop, out value);
}
