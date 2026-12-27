using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;

namespace WallArchivist.Services;

internal enum ImageDownloadChannel
{
    Bilibili = 0,
    Steam = 1
}

internal enum ImageFetchPriority
{
    P0 = 0, // Inspector current Bili original / current Workshop original / current video main cover
    P1 = 1, // Visible wheel covers + trusted direct-link + above-the-fold candidates
    P2 = 2, // Remaining sidebar prefetch + expanded low-score + SpaceDrawer
    P3 = 3  // Background scan matching / remote prefetch (capped at 2 normal slots)
}

internal enum ImageRequestProfile
{
    Thumbnail = 0,     // 6s total, 4 MiB max
    Card = 1,          // 8s total, 4 MiB max
    InspectorFull = 2  // 15s total, 12 MiB max
}

internal sealed record ImageAssetReadyEvent(
    bool IsBiliCover,
    string AssetIdentity,
    ulong UpdatedUnix,
    int QualityTier,
    byte[] VerifiedBytes,
    int PixelWidth,
    int PixelHeight);

/// <summary>
/// Dual-channel priority image download pipeline shared across Bilibili V3 UI and background scan:
/// - Two completely independent network channels: Bilibili (1P + 3N) and Steam (1P + 3N).
/// - Background scan (P3) is capped at 2 normal slots per channel so it never starves P0/P1 UI requests.
/// - Network slot is released IMMEDIATELY after HTTP body read completes (never held across decode or UI copy).
/// - SocketsHttpHandler + per-request total timeout (6s/8s/15s) + 3s body stall timeout (no ResponseHeadersRead hang).
/// - Steam 512/256 -> original PreviewUrl automatic fallback on HTTP error, timeout, or invalid image bytes.
/// - Transient retry (up to 2x with backoff 350ms / 1200ms + jitter); 429 honors Retry-After.
/// - Single-flight request deduplication with priority promotion + cross-view AssetReady notification.
/// </summary>
internal sealed class BilibiliImagePipeline : IDisposable
{
    public const int NormalSlotCountPerChannel = 3;
    public const int PrioritySlotCountPerChannel = 1;
    public const int BackgroundScanMaxSlotsPerChannel = 2;

    public const int MaxThumbnailBytes = 10 * 1024 * 1024;
    public const int MaxInspectorBytes = 12 * 1024 * 1024;

    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ThumbnailTotalTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CardTotalTimeout = TimeSpan.FromSeconds(14);
    public static readonly TimeSpan InspectorTotalTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan BodyStallTimeout = TimeSpan.FromSeconds(6);

    private static readonly TimeSpan[] RetryBackoffs = [TimeSpan.FromMilliseconds(350), TimeSpan.FromMilliseconds(1200)];
    private static readonly Lazy<HttpClient> SystemSteamClient = new(() => CreateSocketsHttpClient(useProxy: true));
    private static readonly Lazy<HttpClient> DirectSteamClient = new(() => CreateSocketsHttpClient(useProxy: false));
    private static int _preferredSteamChannel; // 0 = system first, 1 = direct first
    private static long _preferredSteamChannelUntilMs;

    private readonly PriorityChannelGate _biliGate = new(PrioritySlotCountPerChannel, NormalSlotCountPerChannel, BackgroundScanMaxSlotsPerChannel);
    private readonly PriorityChannelGate _steamGate = new(PrioritySlotCountPerChannel, NormalSlotCountPerChannel, BackgroundScanMaxSlotsPerChannel);
    private readonly AsyncLocal<int> _biliSlotDepth = new();
    private readonly AsyncLocal<int> _steamSlotDepth = new();
    private readonly ConcurrentDictionary<string, InFlightFetch> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _hostCooldownUntilMs = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<bool, HttpClient>? _steamClientFactoryOverride;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _bodyStallTimeout;
    private int _disposed;

    public event Action<ImageAssetReadyEvent>? AssetReady;

    public static BilibiliImagePipeline Shared { get; } = new();

    public BilibiliImagePipeline()
        : this(steamClientFactoryOverride: null, connectTimeout: ConnectTimeout, bodyStallTimeout: BodyStallTimeout)
    {
    }

    internal BilibiliImagePipeline(
        Func<bool, HttpClient>? steamClientFactoryOverride,
        TimeSpan? connectTimeout = null,
        TimeSpan? bodyStallTimeout = null)
    {
        _steamClientFactoryOverride = steamClientFactoryOverride;
        _connectTimeout = connectTimeout ?? ConnectTimeout;
        _bodyStallTimeout = bodyStallTimeout ?? BodyStallTimeout;
    }

    public void PublishAssetReady(ImageAssetReadyEvent evt)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        AssetReady?.Invoke(evt);
    }

    public static TimeSpan ResolveRequestTimeout(ImageRequestProfile profile) => profile switch
    {
        ImageRequestProfile.Thumbnail => ThumbnailTotalTimeout,
        ImageRequestProfile.Card => CardTotalTimeout,
        ImageRequestProfile.InspectorFull => InspectorTotalTimeout,
        _ => CardTotalTimeout
    };

    public static int ResolveMaxBytes(ImageRequestProfile profile) => profile switch
    {
        ImageRequestProfile.InspectorFull => MaxInspectorBytes,
        _ => MaxThumbnailBytes
    };

    /// <summary>
    /// Fast magic-byte validation rejecting HTML error pages, JSON payloads, or truncated blobs before decoding/caching.
    /// Supports JPEG, PNG, GIF, WebP, BMP, AVIF/HEIF (ftyp).
    /// </summary>
    public static bool IsValidImageHeader(byte[]? data) =>
        data is not null && IsValidImageHeader(data.AsSpan());

    public static bool IsValidImageHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return false;
        // JPEG: FF D8 FF
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A) return true;
        // GIF: GIF87a / GIF89a
        if (data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
            && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a') return true;
        // WebP: RIFF....WEBP
        if (data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P') return true;
        // BMP: BM
        if (data[0] == (byte)'B' && data[1] == (byte)'M') return true;
        // AVIF / HEIF / ISO BMFF: ....ftyp
        if (data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p') return true;
        return false;
    }

    /// <summary>
    /// Acquires a slot on the specified channel, executes <paramref name="networkWork"/>, and releases
    /// the slot IMMEDIATELY upon completion (never held across decode or UI thread copy).
    /// </summary>
    public async Task<T?> RunOnChannelAsync<T>(
        ImageDownloadChannel channel,
        ImageFetchPriority priority,
        Func<CancellationToken, Task<T?>> networkWork,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return default;
        var depth = channel == ImageDownloadChannel.Bilibili ? _biliSlotDepth : _steamSlotDepth;
        // Re-entrancy guard: if the caller's async flow already holds a slot on this channel
        // (e.g. coordinator P3 loop invoking FetchSteamPreviewAsync), run inline to prevent self-starvation.
        if (depth.Value > 0)
            return await networkWork(ct).ConfigureAwait(false);

        var gate = channel == ImageDownloadChannel.Bilibili ? _biliGate : _steamGate;
        using var lease = await gate.AcquireAsync(priority, ct).ConfigureAwait(false);
        depth.Value++;
        try
        {
            return await networkWork(ct).ConfigureAwait(false);
        }
        finally
        {
            depth.Value--;
        }
    }

    /// <summary>
    /// Downloads Steam Workshop preview bytes with single-flight dedup, priority scheduling,
    /// full body+stall timeout, auto-retry (up to 2x), and automatic resized -> original PreviewUrl fallback.
    /// </summary>
    public Task<byte[]?> FetchSteamPreviewAsync(
        string primaryUrl,
        string? originalPreviewUrl,
        ImageFetchPriority priority,
        ImageRequestProfile profile,
        CancellationToken ct,
        bool bypassInFlight = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Task.FromResult<byte[]?>(null);

        string normalizedPrimary = (primaryUrl ?? "").Trim();
        if (normalizedPrimary.Length == 0)
            normalizedPrimary = (originalPreviewUrl ?? "").Trim();
        if (normalizedPrimary.Length == 0)
            return Task.FromResult<byte[]?>(null);

        string fallback = !string.IsNullOrWhiteSpace(originalPreviewUrl)
            ? originalPreviewUrl.Trim()
            : WorkshopSubscriptions.StripResizeQueryParams(normalizedPrimary);
        if (string.Equals(fallback, normalizedPrimary, StringComparison.OrdinalIgnoreCase))
            fallback = "";

        string flightKey = $"steam:{(int)profile}:{normalizedPrimary}|{fallback}";
        return ExecuteSingleFlightAsync(
            flightKey,
            ImageDownloadChannel.Steam,
            priority,
            bypassInFlight,
            token => DownloadSteamWithFallbackCoreAsync(normalizedPrimary, fallback, priority, profile, token),
            ct);
    }

    /// <summary>
    /// Downloads Bilibili cover bytes through the dedicated Bilibili channel with single-flight dedup
    /// and immediate slot release after HTTP body completion.
    /// </summary>
    public Task<byte[]?> FetchBiliCoverAsync(
        string flightKey,
        ImageFetchPriority priority,
        Func<CancellationToken, Task<byte[]?>> fetchFromClient,
        CancellationToken ct,
        bool bypassInFlight = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Task.FromResult<byte[]?>(null);

        return ExecuteSingleFlightAsync(
            flightKey,
            ImageDownloadChannel.Bilibili,
            priority,
            bypassInFlight,
            async token =>
            {
                for (int attempt = 0; attempt <= RetryBackoffs.Length; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    byte[]? data = await RunOnChannelAsync(
                        ImageDownloadChannel.Bilibili,
                        priority,
                        fetchFromClient,
                        token).ConfigureAwait(false);
                    if (IsValidImageHeader(data))
                        return data;
                    if (attempt < RetryBackoffs.Length)
                        await DelayWithJitterAsync(RetryBackoffs[attempt], token).ConfigureAwait(false);
                }
                return null;
            },
            ct);
    }

    private async Task<byte[]?> ExecuteSingleFlightAsync(
        string flightKey,
        ImageDownloadChannel channel,
        ImageFetchPriority priority,
        bool bypassInFlight,
        Func<CancellationToken, Task<byte[]?>> worker,
        CancellationToken callerCt)
    {
        if (bypassInFlight)
            return await worker(callerCt).ConfigureAwait(false);

        InFlightFetch entry;
        while (true)
        {
            if (_inFlight.TryGetValue(flightKey, out var existing))
            {
                if (existing.TryAddWaiter(priority))
                {
                    entry = existing;
                    break;
                }
                _inFlight.TryRemove(new KeyValuePair<string, InFlightFetch>(flightKey, existing));
                continue;
            }

            var created = new InFlightFetch(priority);
            if (_inFlight.TryAdd(flightKey, created))
            {
                created.Start(worker, () => _inFlight.TryRemove(new KeyValuePair<string, InFlightFetch>(flightKey, created)));
                entry = created;
                break;
            }
        }

        try
        {
            return await entry.Task.WaitAsync(callerCt).ConfigureAwait(false);
        }
        finally
        {
            entry.ReleaseWaiter();
        }
    }

    private async Task<byte[]?> DownloadSteamWithFallbackCoreAsync(
        string primaryUrl,
        string fallbackUrl,
        ImageFetchPriority priority,
        ImageRequestProfile profile,
        CancellationToken ct)
    {
        TimeSpan perRequestTimeout = ResolveRequestTimeout(profile);
        int maxBytes = ResolveMaxBytes(profile);

        // Build ordered attempt list: primary URL first, then stripped original PreviewUrl on any failure/404/corrupt body.
        var urls = string.IsNullOrWhiteSpace(fallbackUrl)
            ? new[] { primaryUrl }
            : new[] { primaryUrl, fallbackUrl };

        for (int u = 0; u < urls.Length; u++)
        {
            string targetUrl = urls[u];
            if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            int maxAttempts = u == 0 && urls.Length > 1 ? 2 : 3; // Fail over quickly from resized 512 -> original!
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await RespectHostCooldownAsync(uri.Host, ct).ConfigureAwait(false);

                var outcome = await RunOnChannelAsync(
                    ImageDownloadChannel.Steam,
                    priority,
                    slotCt => SendSteamSingleAttemptAsync(uri, perRequestTimeout, maxBytes, slotCt),
                    ct).ConfigureAwait(false);

                if (outcome.Bytes is { Length: > 0 } && IsValidImageHeader(outcome.Bytes))
                    return outcome.Bytes;

                if (outcome.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
                {
                    long cooldownUntil = Environment.TickCount64 + (long)Math.Min(retryAfter.TotalMilliseconds, 15_000);
                    _hostCooldownUntilMs[uri.Host] = cooldownUntil;
                }

                // 404 / 403 / 410 / corrupt payload on resized URL -> immediately fall back to original PreviewUrl!
                if (outcome.IsPermanentForUrl)
                    break;

                if (attempt + 1 < maxAttempts)
                {
                    TimeSpan backoff = RetryBackoffs[Math.Min(attempt, RetryBackoffs.Length - 1)];
                    await DelayWithJitterAsync(backoff, ct).ConfigureAwait(false);
                }
            }
        }

        return null;
    }

    private readonly record struct HttpFetchOutcome(byte[]? Bytes, bool IsPermanentForUrl, TimeSpan? RetryAfter = null);

    private async Task<HttpFetchOutcome> SendSteamSingleAttemptAsync(
        Uri uri,
        TimeSpan totalTimeout,
        int maxBytes,
        CancellationToken ct)
    {
        bool preferDirect = _preferredSteamChannel == 1 && Environment.TickCount64 < Volatile.Read(ref _preferredSteamChannelUntilMs);
        bool[] proxyOrder = preferDirect ? [false, true] : [true, false];

        foreach (bool useProxy in proxyOrder)
        {
            HttpClient client = _steamClientFactoryOverride is not null
                ? _steamClientFactoryOverride(useProxy)
                : (useProxy ? SystemSteamClient.Value : DirectSteamClient.Value);

            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(totalTimeout);

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token).ConfigureAwait(false);

                int code = (int)resp.StatusCode;
                if (code == 429)
                {
                    TimeSpan? ra = resp.Headers.RetryAfter?.Delta;
                    if (ra is null && resp.Headers.RetryAfter?.Date is { } dt)
                        ra = dt - DateTimeOffset.UtcNow;
                    return new HttpFetchOutcome(null, IsPermanentForUrl: false, RetryAfter: ra ?? TimeSpan.FromSeconds(2));
                }

                if (code is 400 or 401 or 403 or 404 or 410 or 415 or 422)
                    return new HttpFetchOutcome(null, IsPermanentForUrl: true);

                if (!resp.IsSuccessStatusCode)
                    return new HttpFetchOutcome(null, IsPermanentForUrl: false);

                if (resp.Content.Headers.ContentLength is { } cl && cl > maxBytes)
                    return new HttpFetchOutcome(null, IsPermanentForUrl: true);

                var (body, invalidHeader) = await ReadBodyCoreAsync(
                    resp.Content, maxBytes, _bodyStallTimeout, reqCts.Token, validateImageHeaderEarly: true).ConfigureAwait(false);
                if (invalidHeader)
                    return new HttpFetchOutcome(null, IsPermanentForUrl: true);
                if (body is null)
                    return new HttpFetchOutcome(null, IsPermanentForUrl: false);

                if (!IsValidImageHeader(body))
                    return new HttpFetchOutcome(null, IsPermanentForUrl: true);

                if (!useProxy && !preferDirect)
                {
                    Volatile.Write(ref _preferredSteamChannel, 1);
                    Volatile.Write(ref _preferredSteamChannelUntilMs, Environment.TickCount64 + 180_000);
                }
                else if (useProxy && preferDirect)
                {
                    Volatile.Write(ref _preferredSteamChannel, 0);
                }

                return new HttpFetchOutcome(body, IsPermanentForUrl: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                // Transient transport/timeout error -> try alternate proxy/direct channel on first failure.
                if (_steamClientFactoryOverride is not null && useProxy == proxyOrder[^1])
                    return new HttpFetchOutcome(null, IsPermanentForUrl: false);
            }
        }

        return new HttpFetchOutcome(null, IsPermanentForUrl: false);
    }

    /// <summary>
    /// Reads an HTTP response body with BOTH total deadline (<paramref name="totalCt"/>) and
    /// per-read no-data stall timeout (<paramref name="stallTimeout"/>) using a single reused stall CTS,
    /// early 12-byte magic-header validation, single-allocation known-Content-Length fast path, and
    /// SOH <see cref="ArrayPool{T}"/> 64 KiB chunk accumulation (zero MemoryStream LOH doubling).
    /// </summary>
    internal static async Task<byte[]?> ReadBodyWithStallTimeoutAsync(
        HttpContent content,
        int maxBytes,
        TimeSpan stallTimeout,
        CancellationToken totalCt,
        bool validateImageHeaderEarly = false)
    {
        var (bytes, _) = await ReadBodyCoreAsync(content, maxBytes, stallTimeout, totalCt, validateImageHeaderEarly).ConfigureAwait(false);
        return bytes;
    }

    internal static async Task<(byte[]? Bytes, bool InvalidHeader)> ReadBodyCoreAsync(
        HttpContent content,
        int maxBytes,
        TimeSpan stallTimeout,
        CancellationToken totalCt,
        bool validateImageHeaderEarly = false)
    {
        const int readChunkSize = 16 * 1024;
        const int pooledChunkSize = 64 * 1024; // Strictly below 85,000 B LOH threshold.
        const int magicLength = 12;

        long declaredLength = content.Headers.ContentLength ?? -1;
        if (declaredLength > maxBytes)
            return (null, false);

        await using var stream = await content.ReadAsStreamAsync(totalCt).ConfigureAwait(false);
        using var stallCts = stallTimeout > TimeSpan.Zero
            ? CancellationTokenSource.CreateLinkedTokenSource(totalCt)
            : null;
        CancellationToken readToken = stallCts?.Token ?? totalCt;

        byte[] readBuf = ArrayPool<byte>.Shared.Rent(readChunkSize + magicLength);
        List<(byte[] Buffer, int Length)>? pooledChunks = null;
        byte[]? activeChunk = null;
        int activeChunkFilled = 0;
        int pooledTotal = 0;
        byte[]? exactBuffer = null;
        int exactOffset = 0;
        bool headerReady = !validateImageHeaderEarly;
        int headerFilled = 0;

        void AppendPooled(byte[] src, int offset, int count)
        {
            while (count > 0)
            {
                activeChunk ??= ArrayPool<byte>.Shared.Rent(pooledChunkSize);
                int space = pooledChunkSize - activeChunkFilled;
                int copy = Math.Min(space, count);
                Buffer.BlockCopy(src, offset, activeChunk, activeChunkFilled, copy);
                activeChunkFilled += copy;
                offset += copy;
                count -= copy;
                pooledTotal += copy;
                if (activeChunkFilled == pooledChunkSize)
                {
                    pooledChunks ??= [];
                    pooledChunks.Add((activeChunk, activeChunkFilled));
                    activeChunk = null;
                    activeChunkFilled = 0;
                }
            }
        }

        void AppendBytes(byte[] src, int offset, int count)
        {
            if (exactBuffer is not null)
            {
                if (exactOffset + count <= exactBuffer.Length)
                {
                    Buffer.BlockCopy(src, offset, exactBuffer, exactOffset, count);
                    exactOffset += count;
                    return;
                }
                AppendPooled(exactBuffer, 0, exactOffset);
                exactBuffer = null;
            }
            AppendPooled(src, offset, count);
        }

        try
        {
            if (headerReady && declaredLength > 0 && declaredLength <= maxBytes)
                exactBuffer = new byte[declaredLength];

            while (true)
            {
                stallCts?.CancelAfter(stallTimeout);
                int read = await stream.ReadAsync(readBuf.AsMemory(0, readChunkSize), readToken).ConfigureAwait(false);
                if (read <= 0) break;

                if (!headerReady)
                {
                    int take = Math.Min(magicLength - headerFilled, read);
                    Buffer.BlockCopy(readBuf, 0, readBuf, readChunkSize + headerFilled, take);
                    headerFilled += take;
                    if (headerFilled < magicLength)
                        continue;

                    if (!IsValidImageHeader(readBuf.AsSpan(readChunkSize, magicLength)))
                        return (null, true);

                    headerReady = true;
                    if (declaredLength >= magicLength && declaredLength <= maxBytes)
                        exactBuffer = new byte[declaredLength];

                    int initialTotal = headerFilled + (read - take);
                    if (initialTotal > maxBytes)
                        return (null, false);
                    AppendBytes(readBuf, readChunkSize, headerFilled);
                    if (read > take)
                        AppendBytes(readBuf, take, read - take);
                    continue;
                }

                int currentTotal = exactBuffer is not null ? exactOffset : pooledTotal;
                if (currentTotal + read > maxBytes)
                    return (null, false);
                AppendBytes(readBuf, 0, read);
            }

            if (!headerReady)
                return (null, headerFilled > 0);

            if (exactBuffer is not null)
            {
                if (exactOffset == 0) return (null, false);
                return (exactOffset == exactBuffer.Length
                    ? exactBuffer
                    : exactBuffer.AsSpan(0, exactOffset).ToArray(), false);
            }

            if (pooledTotal == 0) return (null, false);
            byte[] result = new byte[pooledTotal];
            int dst = 0;
            if (pooledChunks is not null)
            {
                for (int i = 0; i < pooledChunks.Count; i++)
                {
                    var (buf, len) = pooledChunks[i];
                    Buffer.BlockCopy(buf, 0, result, dst, len);
                    dst += len;
                }
            }
            if (activeChunk is not null && activeChunkFilled > 0)
                Buffer.BlockCopy(activeChunk, 0, result, dst, activeChunkFilled);
            return (result, false);
        }
        finally
        {
            if (activeChunk is not null)
                ArrayPool<byte>.Shared.Return(activeChunk);
            if (pooledChunks is not null)
            {
                for (int i = 0; i < pooledChunks.Count; i++)
                    ArrayPool<byte>.Shared.Return(pooledChunks[i].Buffer);
            }
            ArrayPool<byte>.Shared.Return(readBuf);
        }
    }

    private async Task RespectHostCooldownAsync(string host, CancellationToken ct)
    {
        if (_hostCooldownUntilMs.TryGetValue(host, out long until))
        {
            long remaining = until - Environment.TickCount64;
            if (remaining > 0)
                await Task.Delay((int)Math.Min(remaining, 10_000), ct).ConfigureAwait(false);
        }
    }

    private static Task DelayWithJitterAsync(TimeSpan baseDelay, CancellationToken ct)
    {
        int jitterMs = Random.Shared.Next(40, 180);
        return Task.Delay(baseDelay + TimeSpan.FromMilliseconds(jitterMs), ct);
    }

    private static HttpClient CreateSocketsHttpClient(bool useProxy) => new(new SocketsHttpHandler
    {
        ConnectTimeout = ConnectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 8,
        UseCookies = false,
        UseProxy = useProxy,
        Proxy = useProxy ? HttpClient.DefaultProxy : null,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    })
    {
        // Per-request CTS enforces exact 6s/8s/15s total deadlines + 3s body stall timeout!
        Timeout = Timeout.InfiniteTimeSpan
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var kv in _inFlight)
            kv.Value.CancelInternal();
        _inFlight.Clear();
        _biliGate.Dispose();
        _steamGate.Dispose();
    }

    /// <summary>
    /// Determines whether supplied cached/broadcast bytes satisfy a target quality tier without
    /// allowing low-resolution scan thumbnails (tier 0) to pollute higher-tier HD/Inspector caches.
    /// Higher-or-equal broadcast tiers (e.g. Inspector full-res tier 3 -> outer card tier 2/1) always qualify.
    /// </summary>
    internal static bool IsCachedBytesSufficientForTier(
        bool isBiliCover,
        int? knownBytesTier,
        bool isExactTierMatch,
        bool isFullResMatch,
        int targetTier)
    {
        if (knownBytesTier is { } kt)
            return kt >= targetTier;
        if (isBiliCover)
            return isExactTierMatch || isFullResMatch || targetTier == 0;
        return targetTier < 3 || isFullResMatch;
    }

    private sealed class InFlightFetch
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _cts = new();
        private int _waiters = 1;
        private bool _completed;
        private ImageFetchPriority _priority;
        public Task<byte[]?> Task { get; private set; } = System.Threading.Tasks.Task.FromResult<byte[]?>(null);

        public InFlightFetch(ImageFetchPriority priority) => _priority = priority;

        public void Start(Func<CancellationToken, Task<byte[]?>> worker, Action onCompleted)
        {
            Task = RunAsync(worker, onCompleted);
        }

        private async Task<byte[]?> RunAsync(Func<CancellationToken, Task<byte[]?>> worker, Action onCompleted)
        {
            try
            {
                return await worker(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            finally
            {
                lock (_sync) _completed = true;
                onCompleted();
                try { _cts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        public bool TryAddWaiter(ImageFetchPriority priority)
        {
            lock (_sync)
            {
                if (_completed || _waiters <= 0) return false;
                _waiters++;
                if (priority < _priority) _priority = priority;
                return true;
            }
        }

        public void ReleaseWaiter()
        {
            bool shouldCancel = false;
            lock (_sync)
            {
                _waiters--;
                if (_waiters <= 0 && !_completed)
                    shouldCancel = true;
            }
            if (shouldCancel)
                CancelInternal();
        }

        public void CancelInternal()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Strict priority channel gate:
    /// - Dedicated P0 priority slot(s) + shared normal slots (3 per channel).
    /// - Background P3 requests are capped at maxBackgroundSlots (2 per channel).
    /// - Higher priority waiters (P0 > P1 > P2 > P3) are ALWAYS dequeued first.
    /// </summary>
    internal sealed class PriorityChannelGate : IDisposable
    {
        private sealed class Waiter
        {
            public required ImageFetchPriority Priority { get; init; }
            public required long Seq { get; init; }
            public required TaskCompletionSource<Lease> Tcs { get; init; }
            public CancellationTokenRegistration Ctr;
            public bool Completed;
        }

        internal sealed class Lease : IDisposable
        {
            private PriorityChannelGate? _owner;
            private readonly bool _usedPrioritySlot;
            private readonly bool _usedBackgroundQuota;

            public Lease(PriorityChannelGate owner, bool usedPrioritySlot, bool usedBackgroundQuota)
            {
                _owner = owner;
                _usedPrioritySlot = usedPrioritySlot;
                _usedBackgroundQuota = usedBackgroundQuota;
            }

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                owner?.Release(_usedPrioritySlot, _usedBackgroundQuota);
            }
        }

        private readonly object _sync = new();
        private readonly List<Waiter> _waiters = [];
        private readonly int _priorityCapacity;
        private readonly int _normalCapacity;
        private readonly int _maxBackgroundNormal;
        private int _priorityInUse;
        private int _normalInUse;
        private int _backgroundInUse;
        private long _nextSeq;
        private bool _disposed;

        public PriorityChannelGate(int prioritySlots, int normalSlots, int maxBackgroundSlots)
        {
            _priorityCapacity = Math.Max(1, prioritySlots);
            _normalCapacity = Math.Max(1, normalSlots);
            _maxBackgroundNormal = Math.Clamp(maxBackgroundSlots, 1, _normalCapacity);
        }

        public Task<Lease> AcquireAsync(ImageFetchPriority priority, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(PriorityChannelGate));

                if (TryGrantImmediateLocked(priority, out var lease))
                    return Task.FromResult(lease);

                var waiter = new Waiter
                {
                    Priority = priority,
                    Seq = ++_nextSeq,
                    Tcs = new TaskCompletionSource<Lease>(TaskCreationOptions.RunContinuationsAsynchronously)
                };
                if (ct.CanBeCanceled)
                {
                    waiter.Ctr = ct.Register(static state =>
                    {
                        var (gate, w, token) = ((PriorityChannelGate, Waiter, CancellationToken))state!;
                        gate.CancelWaiter(w, token);
                    }, (this, waiter, ct));
                }
                _waiters.Add(waiter);
                return waiter.Tcs.Task;
            }
        }

        private bool TryGrantImmediateLocked(ImageFetchPriority priority, out Lease lease)
        {
            if (priority == ImageFetchPriority.P0)
            {
                if (_priorityInUse < _priorityCapacity)
                {
                    _priorityInUse++;
                    lease = new Lease(this, usedPrioritySlot: true, usedBackgroundQuota: false);
                    return true;
                }
                if (_normalInUse < _normalCapacity)
                {
                    _normalInUse++;
                    lease = new Lease(this, usedPrioritySlot: false, usedBackgroundQuota: false);
                    return true;
                }
            }
            else if (priority == ImageFetchPriority.P3)
            {
                if (_normalInUse < _normalCapacity && _backgroundInUse < _maxBackgroundNormal)
                {
                    _normalInUse++;
                    _backgroundInUse++;
                    lease = new Lease(this, usedPrioritySlot: false, usedBackgroundQuota: true);
                    return true;
                }
            }
            else
            {
                if (_normalInUse < _normalCapacity)
                {
                    _normalInUse++;
                    lease = new Lease(this, usedPrioritySlot: false, usedBackgroundQuota: false);
                    return true;
                }
            }
            lease = null!;
            return false;
        }

        private void Release(bool usedPrioritySlot, bool usedBackgroundQuota)
        {
            List<(Waiter W, Lease L)>? toResume = null;
            lock (_sync)
            {
                if (usedPrioritySlot) _priorityInUse = Math.Max(0, _priorityInUse - 1);
                else _normalInUse = Math.Max(0, _normalInUse - 1);
                if (usedBackgroundQuota) _backgroundInUse = Math.Max(0, _backgroundInUse - 1);

                if (_disposed || _waiters.Count == 0)
                    return;

                // Dequeue strictly by highest priority (lowest enum value), then FIFO seq.
                while (_waiters.Count > 0)
                {
                    int bestIdx = -1;
                    for (int i = 0; i < _waiters.Count; i++)
                    {
                        var w = _waiters[i];
                        if (w.Completed) continue;
                        if (!CanGrantLocked(w.Priority)) continue;
                        if (bestIdx < 0
                            || w.Priority < _waiters[bestIdx].Priority
                            || (w.Priority == _waiters[bestIdx].Priority && w.Seq < _waiters[bestIdx].Seq))
                        {
                            bestIdx = i;
                        }
                    }

                    if (bestIdx < 0)
                        break;

                    var chosen = _waiters[bestIdx];
                    _waiters.RemoveAt(bestIdx);
                    if (TryGrantImmediateLocked(chosen.Priority, out var lease))
                    {
                        chosen.Completed = true;
                        // Unregister() is non-blocking; NEVER call Ctr.Dispose() inside lock(_sync)
                        // because Dispose() waits for any running CancelWaiter callback (UI thread), causing AB-BA deadlock!
                        chosen.Ctr.Unregister();
                        toResume ??= [];
                        toResume.Add((chosen, lease));
                    }
                }
            }

            if (toResume is not null)
            {
                foreach (var (w, l) in toResume)
                {
                    w.Ctr.Dispose();
                    if (!w.Tcs.TrySetResult(l))
                        l.Dispose();
                }
            }
        }

        private bool CanGrantLocked(ImageFetchPriority priority) => priority switch
        {
            ImageFetchPriority.P0 => _priorityInUse < _priorityCapacity || _normalInUse < _normalCapacity,
            ImageFetchPriority.P3 => _normalInUse < _normalCapacity && _backgroundInUse < _maxBackgroundNormal,
            _ => _normalInUse < _normalCapacity
        };

        private void CancelWaiter(Waiter w, CancellationToken ct)
        {
            lock (_sync)
            {
                if (w.Completed) return;
                w.Completed = true;
                _waiters.Remove(w);
            }
            w.Ctr.Dispose();
            w.Tcs.TrySetCanceled(ct);
        }

        public void Dispose()
        {
            Waiter[] remaining;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                remaining = _waiters.ToArray();
                _waiters.Clear();
            }
            foreach (var w in remaining)
            {
                w.Completed = true;
                w.Ctr.Dispose();
                w.Tcs.TrySetException(new ObjectDisposedException(nameof(PriorityChannelGate)));
            }
        }
    }
}
