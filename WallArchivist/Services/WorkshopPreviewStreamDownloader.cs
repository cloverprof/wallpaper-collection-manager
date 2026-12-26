using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;

namespace WallArchivist.Services;

/// <summary>
/// Hard memory/count/download budgets for <see cref="WorkshopPreviewCachePolicy"/> and
/// <see cref="WorkshopPreviewStreamDownloader"/>.
/// </summary>
internal sealed record WorkshopPreviewCacheLimits
{
    public const long DefaultMaxTotalBytes = 48L * 1024 * 1024;
    public const int DefaultMaxStaticEntries = 96;
    public const int DefaultMaxActiveGifStreams = 10;
    public const int DefaultMaxStaticDownloadBytes = 2 * 1024 * 1024;
    public const int DefaultMaxGifDownloadBytes = 4 * 1024 * 1024;
    public const int DefaultCardPreviewDimension = 512;
    public const int DefaultDetailPreviewDimension = 1280;
    public const int DefaultNormalDecodeHeight = 240;
    public const int DefaultLowMemoryDecodeHeight = 160;

    public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;
    public int MaxStaticEntries { get; init; } = DefaultMaxStaticEntries;
    public int MaxActiveGifStreams { get; init; } = DefaultMaxActiveGifStreams;
    public int MaxStaticDownloadBytes { get; init; } = DefaultMaxStaticDownloadBytes;
    public int MaxGifDownloadBytes { get; init; } = DefaultMaxGifDownloadBytes;
    public int CardPreviewDimension { get; init; } = DefaultCardPreviewDimension;
    public int DetailPreviewDimension { get; init; } = DefaultDetailPreviewDimension;
    public int NormalDecodeHeight { get; init; } = DefaultNormalDecodeHeight;
    public int LowMemoryDecodeHeight { get; init; } = DefaultLowMemoryDecodeHeight;

    public WorkshopPreviewCacheLimits ForLowMemory() => this with
    {
        MaxTotalBytes = Math.Max(1024, MaxTotalBytes / 2),
        MaxStaticEntries = Math.Max(1, MaxStaticEntries / 2),
        MaxActiveGifStreams = 0
    };
}

/// <summary>
/// Result of a bounded streaming preview download.
/// </summary>
internal sealed record WorkshopPreviewDownloadResult(
    byte[]? Bytes,
    bool IsGif,
    bool RejectedOversize,
    long? ContentLength,
    string? FailureReason,
    string ResolvedUrl,
    bool UsedFallbackChannel,
    HttpStatusCode? StatusCode = null)
{
    /// <summary>
    /// Only retry the alternate channel on transport/timeout or 5xx errors; never retry 4xx (400/403/404/410/429).
    /// </summary>
    internal bool CanFallbackRetry =>
        Bytes is null
        && !RejectedOversize
        && (StatusCode is null || (int)StatusCode.Value >= 500);
}

/// <summary>
/// URL normalization and image-format sniffing helpers shared across preview cache and downloader.
/// </summary>
internal static class WorkshopPreviewFormatHelper
{
    public static bool IsGifBytes(ReadOnlySpan<byte> data) =>
        data.Length >= 6
        && data[0] == (byte)'G'
        && data[1] == (byte)'I'
        && data[2] == (byte)'F'
        && data[3] == (byte)'8'
        && (data[4] == (byte)'7' || data[4] == (byte)'9')
        && data[5] == (byte)'a';

    public static bool IsGifContentType(string? mediaType) =>
        string.Equals(mediaType?.Trim(), "image/gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a letterbox-free card preview URL (default 512px) eliminating Steam black sidebars.
    /// </summary>
    public static string BuildCardPreviewUrl(string? rawPreviewUrl, int maxDimension = WorkshopPreviewCacheLimits.DefaultCardPreviewDimension) =>
        WorkshopSubscriptions.BuildCardPreviewUrl(rawPreviewUrl, maxDimension);

    /// <summary>
    /// Builds a letterbox-free on-demand detail hero URL (default 1280px).
    /// </summary>
    public static string BuildDetailPreviewUrl(string? rawPreviewUrl, int maxDimension = WorkshopPreviewCacheLimits.DefaultDetailPreviewDimension)
    {
        int dim = Math.Clamp(maxDimension, 512, 2048);
        return WorkshopSubscriptions.BuildResizedPreviewUrl(rawPreviewUrl, dim, dim, letterbox: false);
    }
}

/// <summary>
/// Bounded streaming HTTP preview downloader enforcing strict static (2 MB) and GIF (4 MB) byte caps
/// via <see cref="HttpCompletionOption.ResponseHeadersRead"/> (never calls unbounded <c>ReadAsByteArrayAsync</c>).
/// Remembers the recently healthy channel atomically (system proxy vs direct) and rewrites Steam CDN URLs without letterboxing.
/// </summary>
internal sealed class WorkshopPreviewStreamDownloader : IDisposable
{
    private const int ReadBufferSize = 8192;
    private static readonly TimeSpan ChannelPreferenceTtl = TimeSpan.FromMinutes(5);
    private static readonly Lazy<HttpClient> SharedProxyClient = new(() => CreateDefaultClient(useProxy: true));
    private static readonly Lazy<HttpClient> SharedDirectClient = new(() => CreateDefaultClient(useProxy: false));

    private readonly HttpClient _primaryClient;
    private readonly HttpClient? _fallbackClient;
    private readonly bool _ownsClients;
    private readonly TimeProvider _timeProvider;
    private readonly WorkshopPreviewCacheLimits _limits;
    private readonly SemaphoreSlim _concurrencyGate = new(6);

    // 0 = prefer primary; > nowUtcTicks = prefer fallback until that UTC tick timestamp.
    private long _fallbackPreferredUntilUtcTicks;
    private long _rejectedOversizeCount;
    private volatile bool _disposed;

    public WorkshopPreviewStreamDownloader(
        WorkshopPreviewCacheLimits? limits = null,
        TimeProvider? timeProvider = null)
    {
        _limits = limits ?? new WorkshopPreviewCacheLimits();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _primaryClient = SharedProxyClient.Value;
        _fallbackClient = SharedDirectClient.Value;
        _ownsClients = false;
    }

    internal WorkshopPreviewStreamDownloader(
        HttpClient primaryClient,
        HttpClient? fallbackClient = null,
        WorkshopPreviewCacheLimits? limits = null,
        TimeProvider? timeProvider = null,
        bool ownsClients = false)
    {
        ArgumentNullException.ThrowIfNull(primaryClient);
        _primaryClient = primaryClient;
        _fallbackClient = fallbackClient;
        _limits = limits ?? new WorkshopPreviewCacheLimits();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsClients = ownsClients;
    }

    public long RejectedOversizeCount => Interlocked.Read(ref _rejectedOversizeCount);

    public async Task<WorkshopPreviewDownloadResult> DownloadCardPreviewAsync(string? rawPreviewUrl, CancellationToken ct = default)
    {
        string url = WorkshopPreviewFormatHelper.BuildCardPreviewUrl(rawPreviewUrl, _limits.CardPreviewDimension);
        return await DownloadBoundedAsync(url, ct).ConfigureAwait(false);
    }

    public async Task<WorkshopPreviewDownloadResult> DownloadDetailPreviewAsync(string? rawPreviewUrl, CancellationToken ct = default)
    {
        string url = WorkshopPreviewFormatHelper.BuildDetailPreviewUrl(rawPreviewUrl, _limits.DetailPreviewDimension);
        return await DownloadBoundedAsync(url, ct).ConfigureAwait(false);
    }

    public async Task<WorkshopPreviewDownloadResult> DownloadBoundedAsync(string url, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url))
            return new(null, false, false, null, "Empty or disposed URL.", url ?? "", false);

        bool acquired = false;
        try
        {
            await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            long nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            long preferredUntilTicks = Interlocked.Read(ref _fallbackPreferredUntilUtcTicks);
            bool tryFallbackFirst = _fallbackClient is not null && nowTicks < preferredUntilTicks;

            var firstClient = tryFallbackFirst ? _fallbackClient! : _primaryClient;
            var secondClient = tryFallbackFirst ? _primaryClient : _fallbackClient;

            var first = await FetchOnceAsync(firstClient, url, usedFallback: tryFallbackFirst, ct).ConfigureAwait(false);
            if (!first.CanFallbackRetry || ct.IsCancellationRequested || secondClient is null)
                return first;

            var second = await FetchOnceAsync(secondClient, url, usedFallback: !tryFallbackFirst, ct).ConfigureAwait(false);
            if (second.Bytes is not null)
            {
                long nextTicks = !tryFallbackFirst
                    ? (_timeProvider.GetUtcNow() + ChannelPreferenceTtl).UtcTicks
                    : 0L;
                Interlocked.Exchange(ref _fallbackPreferredUntilUtcTicks, nextTicks);
            }
            return second;
        }
        catch (OperationCanceledException)
        {
            return new(null, false, false, null, "Cancelled.", url, false);
        }
        catch (ObjectDisposedException)
        {
            return new(null, false, false, null, "Downloader disposed.", url, false);
        }
        finally
        {
            if (acquired)
            {
                try { _concurrencyGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<WorkshopPreviewDownloadResult> FetchOnceAsync(
        HttpClient client,
        string url,
        bool usedFallback,
        CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new(null, false, false, response.Content.Headers.ContentLength,
                    $"HTTP {(int)response.StatusCode}", url, usedFallback, response.StatusCode);
            }

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            bool headerIndicatesGif = WorkshopPreviewFormatHelper.IsGifContentType(mediaType);
            bool headerClearlyStatic = !string.IsNullOrWhiteSpace(mediaType)
                && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !headerIndicatesGif;

            long? contentLength = response.Content.Headers.ContentLength;
            int maxGif = Math.Max(64, _limits.MaxGifDownloadBytes);
            int maxStatic = Math.Max(64, _limits.MaxStaticDownloadBytes);
            int upfrontCap = headerClearlyStatic ? maxStatic : maxGif;

            if (contentLength is { } declared && declared > upfrontCap)
            {
                Interlocked.Increment(ref _rejectedOversizeCount);
                return new(null, headerIndicatesGif, true, declared,
                    $"Content-Length {declared} exceeds {upfrontCap} byte limit.", url, usedFallback, response.StatusCode);
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] rented = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
            int initialCapacity = contentLength is > 0 and <= int.MaxValue
                ? (int)Math.Min(contentLength.Value, upfrontCap)
                : 16 * 1024;
            using var ms = new MemoryStream(initialCapacity);
            bool sniffed = false;
            bool isGif = headerIndicatesGif;
            int activeCap = headerClearlyStatic ? maxStatic : maxGif;

            try
            {
                while (true)
                {
                    int read = await stream.ReadAsync(rented.AsMemory(0, ReadBufferSize), ct).ConfigureAwait(false);
                    if (read == 0) break;

                    if (ms.Length + read > activeCap)
                    {
                        Interlocked.Increment(ref _rejectedOversizeCount);
                        return new(null, isGif, true, contentLength,
                            $"Stream exceeded {activeCap} byte limit.", url, usedFallback, response.StatusCode);
                    }

                    ms.Write(rented, 0, read);

                    if (!sniffed && ms.Length >= 6)
                    {
                        sniffed = true;
                        var headerSpan = ms.GetBuffer().AsSpan(0, 6);
                        isGif = headerIndicatesGif || WorkshopPreviewFormatHelper.IsGifBytes(headerSpan);
                        activeCap = isGif ? maxGif : maxStatic;
                        if (ms.Length > activeCap)
                        {
                            Interlocked.Increment(ref _rejectedOversizeCount);
                            return new(null, isGif, true, contentLength,
                                $"Static preview exceeded {activeCap} byte limit.", url, usedFallback, response.StatusCode);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            if (ms.Length == 0)
                return new(null, isGif, false, 0, "Empty preview response.", url, usedFallback, response.StatusCode);

            byte[] resultBytes = ms.ToArray();
            if (!sniffed)
                isGif = headerIndicatesGif || WorkshopPreviewFormatHelper.IsGifBytes(resultBytes);

            int finalCap = isGif ? maxGif : maxStatic;
            if (resultBytes.Length > finalCap)
            {
                Interlocked.Increment(ref _rejectedOversizeCount);
                return new(null, isGif, true, contentLength,
                    $"Preview exceeded {finalCap} byte limit.", url, usedFallback, response.StatusCode);
            }

            return new(resultBytes, isGif, false, contentLength, null, url, usedFallback, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return new(null, false, false, null, ex.Message, url, usedFallback, ex.StatusCode);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(null, false, false, null, "Timeout.", url, usedFallback);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _concurrencyGate.Dispose(); }
        catch (ObjectDisposedException) { }
        if (_ownsClients)
        {
            _primaryClient.Dispose();
            _fallbackClient?.Dispose();
        }
    }

    private static HttpClient CreateDefaultClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = useProxy,
            Proxy = useProxy ? HttpClient.DefaultProxy : null,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }
}
