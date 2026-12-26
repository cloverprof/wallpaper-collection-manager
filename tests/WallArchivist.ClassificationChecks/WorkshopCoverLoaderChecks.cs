using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WorkshopCoverLoaderChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestRetryPolicyRulesAndUrlLadder(check);
        TestMagicByteValidation(check);
        TestDownloaderStallTimeoutAndSlotRelease(check).GetAwaiter().GetResult();
        TestDownloaderHtmlFallbackOversizeLadderAndRetries(check).GetAwaiter().GetResult();
        TestDownloaderCancelAbortsBackoffImmediately(check).GetAwaiter().GetResult();
        TestPinnedRealizedCardsProtectedFromLruEviction(check);
        TestCancelInFlightExceptUnblocksFreshSearch(check).GetAwaiter().GetResult();
        TestStaticMemoryAndChromeGuards(check);
        Console.WriteLine("v1.3 Workshop cover retry policy, stall timeout, magic-byte, LRU pin & chrome guards passed.");
    }

    private static void TestRetryPolicyRulesAndUrlLadder(Action<bool, string> check)
    {
        check(WorkshopCoverRetryPolicy.MaxTransientRetries == 2,
            "v1.3 CoverRetryPolicy: MaxTransientRetries is strictly bounded to 2");

        // Transient transport/timeout (null status) and 5xx retry up to 2 times, then stop.
        check(WorkshopCoverRetryPolicy.ShouldRetryTransient(null, false, false, 0)
            && WorkshopCoverRetryPolicy.ShouldRetryTransient(null, false, false, 1)
            && !WorkshopCoverRetryPolicy.ShouldRetryTransient(null, false, false, 2),
            "v1.3 CoverRetryPolicy: Transport/timeout retries strictly <= 2 attempts");

        check(WorkshopCoverRetryPolicy.ShouldRetryTransient(HttpStatusCode.BadGateway, false, false, 0)
            && WorkshopCoverRetryPolicy.ShouldRetryTransient(HttpStatusCode.ServiceUnavailable, false, false, 1)
            && !WorkshopCoverRetryPolicy.ShouldRetryTransient(HttpStatusCode.ServiceUnavailable, false, false, 2),
            "v1.3 CoverRetryPolicy: HTTP 5xx retries strictly <= 2 attempts");

        // Never retry 400/403/404/410/429, oversize, or invalid image header on same URL.
        HttpStatusCode[] nonRetryCodes =
        [
            HttpStatusCode.BadRequest,
            HttpStatusCode.Forbidden,
            HttpStatusCode.NotFound,
            HttpStatusCode.Gone,
            HttpStatusCode.TooManyRequests
        ];
        foreach (var code in nonRetryCodes)
        {
            check(!WorkshopCoverRetryPolicy.ShouldRetryTransient(code, false, false, 0),
                $"v1.3 CoverRetryPolicy: Never retries HTTP {(int)code}");
        }

        check(!WorkshopCoverRetryPolicy.ShouldRetryTransient(null, rejectedOversize: true, invalidImageHeader: false, 0)
            && !WorkshopCoverRetryPolicy.ShouldRetryTransient(HttpStatusCode.OK, rejectedOversize: false, invalidImageHeader: true, 0),
            "v1.3 CoverRetryPolicy: Never retries RejectedOversize or InvalidImageHeader on same URL");

        // URL fallback ladder.
        const string rawSteamUrl = "https://images.steamusercontent.com/ugc/999999/ABCDEF/";
        string primary512 = WorkshopPreviewFormatHelper.BuildCardPreviewUrl(rawSteamUrl, 512);

        var oversizeFallback = WorkshopCoverRetryPolicy.BuildNextFallbackUrl(
            rawSteamUrl, primary512, WorkshopCoverUrlTier.Primary512,
            rejectedOversize: true, statusCode: HttpStatusCode.OK, invalidImageHeader: false, decodeFailed: false);
        check(oversizeFallback is { Tier: WorkshopCoverUrlTier.Rasterized256Letterbox }
            && oversizeFallback.Value.Url.Contains("imw=256", StringComparison.Ordinal)
            && oversizeFallback.Value.Url.Contains("impolicy=Letterbox", StringComparison.OrdinalIgnoreCase),
            "v1.3 CoverRetryPolicy: RejectedOversize on 512px steps to 256px Letterbox rasterized fallback");

        // Must never step to Original after oversize on 256px.
        var afterOversize256 = WorkshopCoverRetryPolicy.BuildNextFallbackUrl(
            rawSteamUrl, oversizeFallback!.Value.Url, WorkshopCoverUrlTier.Rasterized256Letterbox,
            rejectedOversize: true, statusCode: HttpStatusCode.OK, invalidImageHeader: false, decodeFailed: false);
        check(afterOversize256 is null,
            "v1.3 CoverRetryPolicy: Oversize on 256px never falls back to larger Original URL");

        // 404 / invalid magic bytes / WIC decode failure steps from 512px -> Original.
        var notFoundFallback = WorkshopCoverRetryPolicy.BuildNextFallbackUrl(
            rawSteamUrl, primary512, WorkshopCoverUrlTier.Primary512,
            rejectedOversize: false, statusCode: HttpStatusCode.NotFound, invalidImageHeader: false, decodeFailed: false);
        var corruptFallback = WorkshopCoverRetryPolicy.BuildNextFallbackUrl(
            rawSteamUrl, primary512, WorkshopCoverUrlTier.Primary512,
            rejectedOversize: false, statusCode: HttpStatusCode.OK, invalidImageHeader: true, decodeFailed: false);
        var decodeFallback = WorkshopCoverRetryPolicy.BuildNextFallbackUrl(
            rawSteamUrl, primary512, WorkshopCoverUrlTier.Primary512,
            rejectedOversize: false, statusCode: HttpStatusCode.OK, invalidImageHeader: false, decodeFailed: true);

        check(notFoundFallback is { Tier: WorkshopCoverUrlTier.Original, Url: rawSteamUrl }
            && corruptFallback is { Tier: WorkshopCoverUrlTier.Original, Url: rawSteamUrl }
            && decodeFallback is { Tier: WorkshopCoverUrlTier.Original, Url: rawSteamUrl },
            "v1.3 CoverRetryPolicy: 404, InvalidImageHeader, and WIC decode failure step from 512px to Original URL");

        // Backoff delay bounds & 429 cooldown clamp.
        var d0 = WorkshopCoverRetryPolicy.ComputeRetryDelay(0, jitterUnit: 0.0);
        var d1 = WorkshopCoverRetryPolicy.ComputeRetryDelay(1, jitterUnit: 0.99);
        check(d0 >= TimeSpan.FromMilliseconds(350) && d0 <= TimeSpan.FromMilliseconds(600)
            && d1 >= TimeSpan.FromMilliseconds(1100) && d1 <= TimeSpan.FromMilliseconds(1400),
            "v1.3 CoverRetryPolicy: Backoff delays stay within expected 350ms -> 1100ms + jitter bounds");

        using var resp429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        resp429.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
        var parsedCooldown = WorkshopCoverRetryPolicy.ParseRateLimitCooldown(resp429);
        check(parsedCooldown == WorkshopCoverRetryPolicy.MaxRateLimitCooldown,
            "v1.3 CoverRetryPolicy: HTTP 429 Retry-After is clamped strictly to <= 15s");

        var tracker = new WorkshopCdnCooldown();
        long now = DateTimeOffset.UtcNow.UtcTicks;
        tracker.RecordCooldown(now, TimeSpan.FromSeconds(60));
        check(tracker.GetRemaining(now) == WorkshopCoverRetryPolicy.MaxRateLimitCooldown
            && tracker.GetRemaining(now + TimeSpan.FromSeconds(20).Ticks) == TimeSpan.Zero,
            "v1.3 CoverRetryPolicy: Lock-free single-long WorkshopCdnCooldown clamps and expires cleanly");
    }

    private static void TestMagicByteValidation(Action<bool, string> check)
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
        byte[] gif = Encoding.ASCII.GetBytes("GIF89a000000");
        byte[] webp = Encoding.ASCII.GetBytes("RIFF0000WEBP");
        byte[] bmp = [(byte)'B', (byte)'M', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] avif = [0, 0, 0, 0x1C, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'f'];
        byte[] html = Encoding.ASCII.GetBytes("<!DOCTYPE html><html>error</html>");
        byte[] json = Encoding.ASCII.GetBytes("{\"error\":\"rate_limited\"}");
        byte[] shortBuf = [0xFF, 0xD8, 0xFF];

        check(WorkshopPreviewFormatHelper.IsValidImageHeader(jpeg)
            && WorkshopPreviewFormatHelper.IsValidImageHeader(png)
            && WorkshopPreviewFormatHelper.IsValidImageHeader(gif)
            && WorkshopPreviewFormatHelper.IsValidImageHeader(webp)
            && WorkshopPreviewFormatHelper.IsValidImageHeader(bmp)
            && WorkshopPreviewFormatHelper.IsValidImageHeader(avif),
            "v1.3 MagicBytes: Accepts JPEG, PNG, GIF, WebP, BMP, and AVIF/HEIF headers");

        check(!WorkshopPreviewFormatHelper.IsValidImageHeader(html)
            && !WorkshopPreviewFormatHelper.IsValidImageHeader(json)
            && !WorkshopPreviewFormatHelper.IsValidImageHeader(shortBuf)
            && !WorkshopPreviewFormatHelper.IsValidImageHeader(ReadOnlySpan<byte>.Empty),
            "v1.3 MagicBytes: Rejects HTML, JSON, truncated, and empty payloads");
    }

    private static async Task TestDownloaderStallTimeoutAndSlotRelease(Action<bool, string> check)
    {
        int requests = 0;
        var handler = new DelegateHttpHandler((req, ct) =>
        {
            int n = Interlocked.Increment(ref requests);
            if (req.RequestUri!.AbsoluteUri.Contains("stall", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new StallingStream())
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return Task.FromResult(resp);
            }
            return Task.FromResult(MakePngResponse(2048));
        });

        using var client = new HttpClient(handler);
        using var downloader = new WorkshopPreviewStreamDownloader(
            client,
            fallbackClient: null,
            bodyStallTimeout: TimeSpan.FromMilliseconds(120),
            cardTotalTimeout: TimeSpan.FromSeconds(5),
            retryDelayFactory: _ => TimeSpan.Zero);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var stalled = await downloader.DownloadBoundedAsync("https://cdn.example/stall-cover");
        sw.Stop();

        check(stalled.Bytes is null && !stalled.RejectedOversize && sw.ElapsedMilliseconds < 2000,
            $"v1.3 Downloader: Stalled body stream aborts deterministically within stall timeout ({sw.ElapsedMilliseconds}ms)");

        // Verify all 6 concurrency slots are released (run 8 concurrent valid downloads after 6 stalls).
        var stallTasks = Enumerable.Range(0, 6)
            .Select(i => downloader.DownloadBoundedAsync($"https://cdn.example/stall-{i}"))
            .ToArray();
        await Task.WhenAll(stallTasks);

        var okTasks = Enumerable.Range(0, 8)
            .Select(i => downloader.DownloadBoundedAsync($"https://cdn.example/healthy-{i}"))
            .ToArray();
        var okResults = await Task.WhenAll(okTasks);
        check(okResults.All(r => r.Bytes is { Length: 2048 }),
            "v1.3 Downloader: SemaphoreSlim(6) releases cleanly after body stalls with zero slot leaks");
    }

    private static async Task TestDownloaderHtmlFallbackOversizeLadderAndRetries(Action<bool, string> check)
    {
        // 1. HTTP 200 HTML on 512px -> rejected by magic-byte check -> falls back to Original URL!
        var seenUrls = new List<string>();
        var htmlHandler = new DelegateHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            lock (seenUrls) seenUrls.Add(url);
            if (url.Contains("imw=512", StringComparison.Ordinal))
            {
                var htmlResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("<html><body>502 Bad Gateway</body></html>"))
                };
                htmlResp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
                return Task.FromResult(htmlResp);
            }
            return Task.FromResult(MakePngResponse(4096));
        });

        using (var client = new HttpClient(htmlHandler))
        using (var dl = new WorkshopPreviewStreamDownloader(client, retryDelayFactory: _ => TimeSpan.Zero))
        {
            const string raw = "https://images.steamusercontent.com/ugc/111/HTMLFALLBACK/";
            var res = await dl.DownloadCardPreviewAsync(raw);
            check(res.Bytes is { Length: 4096 }
                && seenUrls.Count == 2
                && seenUrls[0].Contains("imw=512", StringComparison.Ordinal)
                && seenUrls[1] == raw,
                "v1.3 Downloader: HTTP 200 HTML response fails magic-byte check fast and falls back to Original URL");
        }

        // 2. Oversize GIF (>4MB) on 512px -> automatically steps to 256px Letterbox!
        var oversizeUrls = new List<string>();
        var oversizeHandler = new DelegateHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            lock (oversizeUrls) oversizeUrls.Add(url);
            if (url.Contains("imw=512", StringComparison.Ordinal))
            {
                var bigResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(MakeGifBytes(4 * 1024 * 1024 + 1024))
                };
                bigResp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/gif");
                return Task.FromResult(bigResp);
            }
            return Task.FromResult(MakePngResponse(3072));
        });

        using (var client = new HttpClient(oversizeHandler))
        using (var dl = new WorkshopPreviewStreamDownloader(client, retryDelayFactory: _ => TimeSpan.Zero))
        {
            const string raw = "https://images.steamusercontent.com/ugc/222/BIGGIF/";
            var res = await dl.DownloadCardPreviewAsync(raw);
            check(res.Bytes is { Length: 3072 }
                && oversizeUrls.Count == 2
                && oversizeUrls[0].Contains("imw=512", StringComparison.Ordinal)
                && oversizeUrls[1].Contains("imw=256", StringComparison.Ordinal)
                && oversizeUrls[1].Contains("impolicy=Letterbox", StringComparison.OrdinalIgnoreCase),
                "v1.3 Downloader: Oversize 512px GIF steps automatically to 256px Letterbox rasterized fallback");
        }

        // 3b. Chunked (no Content-Length) >85 KB PNG downloads cleanly via SOH pooled chunks (zero MemoryStream LOH doubling).
        byte[] chunkedPng = new byte[220 * 1024];
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        pngSig.CopyTo(chunkedPng, 0);
        for (int i = 16; i < chunkedPng.Length; i++) chunkedPng[i] = (byte)(i & 0xFF);
        var chunkedHandler = new DelegateHttpHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChunkedReadOnlyStream(chunkedPng, chunkSize: 13 * 1024))
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(resp);
        });
        using (var client = new HttpClient(chunkedHandler))
        using (var dl = new WorkshopPreviewStreamDownloader(client, retryDelayFactory: _ => TimeSpan.Zero))
        {
            var res = await dl.DownloadBoundedAsync("https://cdn.example/chunked-220k.png");
            check(res.Bytes is { Length: 220 * 1024 }
                && res.Bytes[0] == 0x89 && res.Bytes[^1] == chunkedPng[^1],
                "v1.3 Downloader: Chunked >85 KB download assembles exact payload via SOH ArrayPool chunks");
        }

        // 3. Transient 503 retries up to 2 times (succeeds on 3rd attempt), and persistent 503 caps at 3 total calls; 429 never retries.
        int transientHits = 0;
        int persistentHits = 0;
        int rateLimitHits = 0;
        var retryHandler = new DelegateHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("transient", StringComparison.Ordinal))
            {
                int hit = Interlocked.Increment(ref transientHits);
                return Task.FromResult(hit <= 2
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : MakePngResponse(1536));
            }
            if (url.Contains("persistent", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref persistentHits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            }
            if (url.Contains("ratelimit", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref rateLimitHits);
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(10));
                return Task.FromResult(r);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using (var client = new HttpClient(retryHandler))
        using (var dl = new WorkshopPreviewStreamDownloader(client, retryDelayFactory: _ => TimeSpan.Zero))
        {
            var recovered = await dl.DownloadCardPreviewAsync("https://cdn.example/transient.png");
            var failed = await dl.DownloadCardPreviewAsync("https://cdn.example/persistent.png");
            var limited = await dl.DownloadCardPreviewAsync("https://cdn.example/ratelimit.png");

            check(recovered.Bytes is { Length: 1536 } && transientHits == 3,
                "v1.3 Downloader: Transient 503 recovers cleanly within <= 2 retries");
            check(failed.Bytes is null && persistentHits == 3,
                $"v1.3 Downloader: Persistent 502 stops strictly at 1 initial + 2 retries = 3 calls (got {persistentHits})");
            check(limited.Bytes is null && limited.StatusCode == HttpStatusCode.TooManyRequests && rateLimitHits == 1,
                $"v1.3 Downloader: HTTP 429 never retries (got {rateLimitHits} call)");
        }
    }

    private static async Task TestDownloaderCancelAbortsBackoffImmediately(Action<bool, string> check)
    {
        var firstHit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHttpHandler((_, _) =>
        {
            firstHit.TrySetResult(true);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        using var client = new HttpClient(handler);
        using var dl = new WorkshopPreviewStreamDownloader(
            client,
            retryDelayFactory: _ => TimeSpan.FromSeconds(10));
        using var cts = new CancellationTokenSource();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var task = dl.DownloadCardPreviewAsync("https://cdn.example/cancel-backoff.png", cts.Token);
        await firstHit.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(25);
        cts.Cancel();
        var result = await task;
        sw.Stop();

        check(result.Bytes is null && sw.ElapsedMilliseconds < 1500,
            $"v1.3 Downloader: Cancelling CT during retry backoff aborts immediately ({sw.ElapsedMilliseconds}ms)");
    }

    private static void TestPinnedRealizedCardsProtectedFromLruEviction(Action<bool, string> check)
    {
        const long cardBytes = 320L * 320L * 4L; // 409,600 B (~400 KB) per decoded static card
        var evictedIds = new HashSet<ulong>();
        var pressure = new WorkshopPreviewMemoryPressure();

        // Low-memory budget = 24 MiB, MaxStaticEntries = 48.
        // Admit 30 unpinned previous-page cards (IDs 1..30), then 30 realized pinned current-page cards (IDs 101..130).
        // Total = 60 entries (> 48 cap): LRU MUST evict ONLY unpinned previous-page entries (1..30) and NEVER evict realized pinned cards (101..130)!
        var limits = new WorkshopPreviewCacheLimits().ForLowMemory();
        using (var cache = new WorkshopPreviewCache<DummyCardSurface>(
            limits,
            disposeResource: r =>
            {
                evictedIds.Add(r.Id);
                r.Disposed = true;
            },
            memoryPressure: pressure))
        {
            for (ulong id = 1; id <= 30; id++)
                check(cache.TryPut(id, new DummyCardSurface(id), cardBytes, isGif: false), $"Admit prev-page card {id}");

            for (ulong id = 101; id <= 130; id++)
            {
                check(cache.TryPut(id, new DummyCardSurface(id), cardBytes, isGif: false), $"Admit realized card {id}");
                cache.SetPinned(id, true);
            }

            // Now push 18 more unpinned prefetch cards so total static entries pressure the 48-entry cap hard.
            for (ulong id = 201; id <= 218; id++)
                cache.TryPut(id, new DummyCardSurface(id), cardBytes, isGif: false);

            bool allRealizedIntact = true;
            for (ulong id = 101; id <= 130; id++)
            {
                if (evictedIds.Contains(id) || !cache.TryGet(id, out var surface) || surface.Disposed)
                {
                    allRealizedIntact = false;
                    break;
                }
            }

            var snap = cache.GetSnapshot();
            check(allRealizedIntact
                && evictedIds.Any(id => id <= 30)
                && snap.TotalBytes <= limits.MaxTotalBytes
                && snap.TrackedPressureBytes == snap.TotalBytes,
                "v1.3 PreviewCache: Pinned realized static cards (30 x ~400 KB) are never evicted while unpinned previous-page entries are reclaimed first");

            cache.Clear();
            check(pressure.TrackedBytes == 0 && cache.GetSnapshot().TotalBytes == 0,
                "v1.3 PreviewCache: Clear() zeroes TrackedPressureBytes and TotalBytes deterministically");
        }

        check(pressure.TrackedBytes == 0,
            "v1.3 PreviewCache: Dispose() leaves TrackedPressureBytes == 0");
    }

    private static async Task TestCancelInFlightExceptUnblocksFreshSearch(Action<bool, string> check)
    {
        var pressure = new WorkshopPreviewMemoryPressure();
        using var cache = new WorkshopPreviewCache<DummyCardSurface>(memoryPressure: pressure);

        var cached = new DummyCardSurface(1);
        check(cache.TryPut(1, cached, 1024, isGif: false), "v1.3 CancelInFlightExcept: Seed cached item 1");

        var staleStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keepStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keepGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keepCanceled = false;

        var staleTask = cache.GetOrLoadAsync(
            10,
            async token =>
            {
                staleStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new WorkshopPreviewLoadResult<DummyCardSurface>(new DummyCardSurface(10), 1024, false);
                }
                catch (OperationCanceledException)
                {
                    staleCanceled.TrySetResult(true);
                    throw;
                }
            },
            CancellationToken.None);

        var keepTask = cache.GetOrLoadAsync(
            20,
            async token =>
            {
                keepStarted.TrySetResult(true);
                try
                {
                    await keepGate.Task.WaitAsync(token);
                    return new WorkshopPreviewLoadResult<DummyCardSurface>(new DummyCardSurface(20), 1024, false);
                }
                catch (OperationCanceledException)
                {
                    keepCanceled = true;
                    throw;
                }
            },
            CancellationToken.None);

        await Task.WhenAll(
            staleStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)),
            keepStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)));

        int canceledCount = cache.CancelInFlightExcept(new HashSet<ulong> { 20 });
        check(canceledCount == 1, $"v1.3 CancelInFlightExcept: Cancelled only off-page in-flight item (count={canceledCount})");
        check(await staleCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2)),
            "v1.3 CancelInFlightExcept: Off-page in-flight loader observes cancellation immediately");
        check(await staleTask is null,
            "v1.3 CancelInFlightExcept: Cancelled off-page loader resolves cleanly to null");
        check(cache.TryGet(1, out var stillCached) && ReferenceEquals(stillCached, cached),
            "v1.3 CancelInFlightExcept: Preserves already-cached entries for Back navigation");

        keepGate.TrySetResult(true);
        var keptResult = await keepTask.WaitAsync(TimeSpan.FromSeconds(2));
        check(!keepCanceled && keptResult is { Id: 20 },
            "v1.3 CancelInFlightExcept: Keeps retained in-flight item running to completion");

        // Reloading previously cancelled item 10 starts cleanly without waiting on dead task.
        var reloaded = await cache.GetOrLoadAsync(
            10,
            token => Task.FromResult<WorkshopPreviewLoadResult<DummyCardSurface>?>(
                token.IsCancellationRequested ? null : new(new DummyCardSurface(10), 1024, false)),
            CancellationToken.None);
        check(reloaded is { Id: 10 },
            "v1.3 CancelInFlightExcept: Previously cancelled item reloads cleanly with fresh CTS");

        cache.Clear();
        check(pressure.TrackedBytes == 0 && cache.GetSnapshot().TotalBytes == 0,
            "v1.3 CancelInFlightExcept: Clear() leaves TrackedPressureBytes == 0");
    }

    private static void TestStaticMemoryAndChromeGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "v1.3 StaticGuard: Located WallArchivist repo root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string servicesDir = Path.Combine(repoRoot, "WallArchivist", "Services");

        string cardsPath = Path.Combine(viewsDir, "WorkshopBrowserWindow.Cards.cs");
        string coverLoaderPath = Path.Combine(viewsDir, "WorkshopBrowserWindow.CoverLoader.cs");
        string cardModelsPath = Path.Combine(viewsDir, "WorkshopBrowserWindow.CardModels.cs");
        string xamlPath = Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml");
        string retryPolicyPath = Path.Combine(servicesDir, "WorkshopCoverRetryPolicy.cs");
        string downloaderPath = Path.Combine(servicesDir, "WorkshopPreviewStreamDownloader.cs");

        int cardsLineCount = File.ReadAllLines(cardsPath).Length;
        check(cardsLineCount < 1000,
            $"v1.3 FileCeiling: WorkshopBrowserWindow.Cards.cs shrunk below 1,000 lines ({cardsLineCount} lines)");

        string cardsSrc = File.ReadAllText(cardsPath);
        string coverLoaderSrc = File.ReadAllText(coverLoaderPath);
        string cardModelsSrc = File.ReadAllText(cardModelsPath);
        string xamlSrc = File.ReadAllText(xamlPath);
        string retryPolicySrc = File.ReadAllText(retryPolicyPath);
        string downloaderSrc = File.ReadAllText(downloaderPath);

        // 1. Every `new BitmapImage` in WorkshopBrowserWindow.Cards*.cs / CoverLoader.cs must enforce DecodePixel* + Physical.
        string combinedCards = cardsSrc + "\n" + coverLoaderSrc;
        var bmpMatches = Regex.Matches(combinedCards, @"new\s+BitmapImage\s*\{[^}]*\}", RegexOptions.Singleline);
        bool allBitmapsBounded = bmpMatches.Count > 0 && bmpMatches.All(m =>
            (m.Value.Contains("DecodePixelHeight", StringComparison.Ordinal) || m.Value.Contains("DecodePixelWidth", StringComparison.Ordinal))
            && m.Value.Contains("DecodePixelType.Physical", StringComparison.Ordinal));
        check(allBitmapsBounded,
            $"v1.3 MemoryGate §5.3: All {bmpMatches.Count} BitmapImage sites in Cards/CoverLoader enforce DecodePixel* + DecodePixelType.Physical");

        // 2. Zero DispatcherQueueTimer or System.Threading.Timer in cover retry/downloader/CoverLoader.
        check(!retryPolicySrc.Contains("Timer", StringComparison.Ordinal)
            && !downloaderSrc.Contains("DispatcherQueueTimer", StringComparison.Ordinal)
            && !downloaderSrc.Contains("System.Threading.Timer", StringComparison.Ordinal)
            && !coverLoaderSrc.Contains("DispatcherQueueTimer", StringComparison.Ordinal),
            "v1.3 MemoryGate §4B: Zero retry timers in WorkshopCoverRetryPolicy, Downloader, and CoverLoader");

        // 3. Static cover pipeline uses off-thread BitmapDecoder + IsGifFrameNearlyBlankAsync -> SoftwareBitmapSource + PinPreview + CTS disposal.
        check(coverLoaderSrc.Contains("BitmapDecoder.CreateAsync", StringComparison.Ordinal)
            && coverLoaderSrc.Contains("IsGifFrameNearlyBlankAsync", StringComparison.Ordinal)
            && coverLoaderSrc.Contains("new SoftwareBitmapSource()", StringComparison.Ordinal)
            && coverLoaderSrc.Contains("PinPreview(", StringComparison.Ordinal)
            && coverLoaderSrc.Contains("UnpinPreview(", StringComparison.Ordinal)
            && coverLoaderSrc.Contains("SetCardCoverState(", StringComparison.Ordinal)
            && coverLoaderSrc.Contains("if (ReferenceEquals(holder.LoadCts, loadCts))", StringComparison.Ordinal)
            && coverLoaderSrc.Contains("if (_isClosed || _isHidden || !holder.Root.IsLoaded", StringComparison.Ordinal)
            && cardModelsSrc.Contains("SoftwareBitmapSource? _staticSurface", StringComparison.Ordinal),
            "v1.3 CoverLoader: Off-thread BitmapDecoder + GIF blank-frame picker -> SoftwareBitmapSource + realized pinning + hidden/CTS disposal guards wired");

        // 3b. Stream downloader reuses a single stall CTS per fetch (zero per-chunk CTS churn) and pooled SOH chunks.
        check(!downloaderSrc.Contains("ReadChunkWithStallTimeoutAsync", StringComparison.Ordinal)
            && downloaderSrc.Contains("PooledChunkSize", StringComparison.Ordinal)
            && downloaderSrc.Contains("stallCts.CancelAfter(_bodyStallTimeout)", StringComparison.Ordinal),
            "v1.3 Downloader: Single reused stall CTS + SOH ArrayPool chunk accumulation (zero per-chunk CTS or MemoryStream LOH churn)");

        // 4. Zero per-item AcrylicBrush / ThemeShadow / DropShadow in CardsRepeater & card factory.
        int repeaterStart = xamlSrc.IndexOf("x:Name=\"CardsRepeater\"", StringComparison.Ordinal);
        int repeaterEnd = repeaterStart >= 0 ? xamlSrc.IndexOf("</ItemsRepeater>", repeaterStart, StringComparison.Ordinal) : -1;
        string repeaterBlock = repeaterStart >= 0 && repeaterEnd > repeaterStart ? xamlSrc[repeaterStart..repeaterEnd] : "";
        check(repeaterBlock.Length > 0
            && !repeaterBlock.Contains("AcrylicBrush", StringComparison.Ordinal)
            && !repeaterBlock.Contains("ThemeShadow", StringComparison.Ordinal)
            && !repeaterBlock.Contains("DropShadow", StringComparison.Ordinal)
            && !cardsSrc.Contains("AcrylicBrush", StringComparison.Ordinal)
            && !cardsSrc.Contains("ThemeShadow", StringComparison.Ordinal)
            && !cardsSrc.Contains("DropShadow", StringComparison.Ordinal)
            && !coverLoaderSrc.Contains("AcrylicBrush", StringComparison.Ordinal)
            && !coverLoaderSrc.Contains("ThemeShadow", StringComparison.Ordinal),
            "v1.3 MemoryGate §4C: Zero per-item AcrylicBrush / ThemeShadow / DropShadow in CardsRepeater and card factory");

        // 5. Chrome polish checks in WorkshopBrowserWindow.xaml.
        check(xamlSrc.Contains("x:Key=\"WsCompactPagerTextBoxStyle\"", StringComparison.Ordinal)
            && xamlSrc.Contains("x:Key=\"WsSearchSubmitButtonStyle\"", StringComparison.Ordinal)
            && xamlSrc.Contains("Style=\"{StaticResource WsSearchSubmitButtonStyle}\"", StringComparison.Ordinal)
            && xamlSrc.Contains("x:Name=\"HideInstalledLabel\"", StringComparison.Ordinal)
            && xamlSrc.Contains("x:Name=\"PrivacyBlurLabel\"", StringComparison.Ordinal)
            && xamlSrc.Contains("PageJumpInput\" Width=\"54\" Height=\"28\"", StringComparison.Ordinal),
            "v1.3 ChromePolish: Pill toggles, compact centered PageJumpInput, and translucent glass-accent SearchSubmitButton wired");

        // 6. Wave 5 post-search cover starvation & handle-churn guards.
        string desktopGlassSrc = File.ReadAllText(Path.Combine(servicesDir, "DesktopGlass.cs"));
        string materialHelperSrc = File.ReadAllText(Path.Combine(viewsDir, "WindowMaterialHelper.cs"));
        int detachBackdropIdx = materialHelperSrc.IndexOf("window.SystemBackdrop = null;", materialHelperSrc.IndexOf("internal static void Detach(", StringComparison.Ordinal), StringComparison.Ordinal);
        int detachStopIdx = materialHelperSrc.IndexOf("glass.Stop();", materialHelperSrc.IndexOf("internal static void Detach(", StringComparison.Ordinal), StringComparison.Ordinal);
        check(xamlSrc.Contains("VerticalCacheLength=\"0.5\"", StringComparison.Ordinal)
            && cardsSrc.Contains("CancelInFlightExcept(", StringComparison.Ordinal)
            && coverLoaderSrc.Contains("Task.Run(", StringComparison.Ordinal)
            && desktopGlassSrc.Contains("[ThreadStatic]", StringComparison.Ordinal)
            && desktopGlassSrc.Contains("_brush?.Dispose();", StringComparison.Ordinal)
            && detachBackdropIdx > 0 && detachStopIdx > detachBackdropIdx,
            "v1.3 W5 PerfCovers: Cancels stale in-flight fetches on search, lowers VerticalCacheLength, offloads disk cache read, shares GlassUnderlay Compositor & detaches SystemBackdrop before glass.Stop()");
    }

    private static HttpResponseMessage MakePngResponse(int length)
    {
        byte[] data = new byte[length];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(data, 0);
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return resp;
    }

    private static byte[] MakeGifBytes(int length)
    {
        byte[] data = new byte[length];
        Encoding.ASCII.GetBytes("GIF89a").CopyTo(data, 0);
        return data;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class DummyCardSurface(ulong id)
    {
        public ulong Id { get; } = id;
        public bool Disposed { get; set; }
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class ChunkedReadOnlyStream(byte[] payload, int chunkSize) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, chunkSize), payload.Length - _pos);
            if (take <= 0) return 0;
            Buffer.BlockCopy(payload, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int take = Math.Min(Math.Min(buffer.Length, chunkSize), payload.Length - _pos);
            if (take <= 0) return ValueTask.FromResult(0);
            payload.AsSpan(_pos, take).CopyTo(buffer.Span);
            _pos += take;
            return ValueTask.FromResult(take);
        }
    }
}
