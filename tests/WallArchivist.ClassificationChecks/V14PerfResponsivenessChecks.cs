using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class V14PerfResponsivenessChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckMemoryTrimForegroundProtection(check);
        CheckGalleryCollectionSyncBehavior(check);
        CheckBilibiliImagePipelinePooledStreaming(check);
        CheckUiBatchCoalescers(check);
        CheckSourceGuards(check);
        Console.WriteLine("V14 perf & responsiveness checks passed.");
    }

    private static void CheckMemoryTrimForegroundProtection(Action<bool, string> check)
    {
        // Active foreground user (<15s since activity) must NOT get OS working-set paged out.
        check(!MemoryTrimHelper.ShouldTrimWorkingSet(
                isBackgroundIdle: false,
                lowMemoryMode: false,
                allowForegroundIdleTrim: false,
                nowTickMs: 100_000,
                lastForegroundActivityTickMs: 99_500),
            "V14.1 MemoryTrim: Skips OS working-set trim during active foreground stages");

        check(!MemoryTrimHelper.ShouldTrimWorkingSet(
                isBackgroundIdle: false,
                lowMemoryMode: false,
                allowForegroundIdleTrim: true,
                nowTickMs: 100_000,
                lastForegroundActivityTickMs: 90_000),
            "V14.1 MemoryTrim: Respects 15s foreground grace before Stage 3 idle working-set trim");

        // Genuine idle (>=15s since last foreground activity) or background hidden or LowMemory trims cleanly.
        check(MemoryTrimHelper.ShouldTrimWorkingSet(
                isBackgroundIdle: false,
                lowMemoryMode: false,
                allowForegroundIdleTrim: true,
                nowTickMs: 115_000,
                lastForegroundActivityTickMs: 100_000),
            "V14.1 MemoryTrim: Allows idle working-set trim once foreground grace elapses");

        check(MemoryTrimHelper.ShouldTrimWorkingSet(
                isBackgroundIdle: true,
                lowMemoryMode: false,
                allowForegroundIdleTrim: false,
                nowTickMs: 100_000,
                lastForegroundActivityTickMs: 100_000),
            "V14.1 MemoryTrim: Trims working set when main window is background-idle");

        check(MemoryTrimHelper.ShouldTrimWorkingSet(
                isBackgroundIdle: false,
                lowMemoryMode: true,
                allowForegroundIdleTrim: false,
                nowTickMs: 100_000,
                lastForegroundActivityTickMs: 100_000),
            "V14.1 MemoryTrim: LowMemory mode permits working-set trim promptly");

        // Interactive reclaim cooldown prevents rapid dialog/resize Gen2 thrashing.
        check(!MemoryTrimHelper.ShouldSkipInteractiveReclaim(nowTickMs: 50_000, lastReclaimTickMs: 0),
            "V14.1 MemoryTrim: First interactive reclaim is never skipped");
        check(MemoryTrimHelper.ShouldSkipInteractiveReclaim(nowTickMs: 55_000, lastReclaimTickMs: 50_000),
            "V14.1 MemoryTrim: Coalesces rapid interactive reclaims within 15s cooldown");
        check(!MemoryTrimHelper.ShouldSkipInteractiveReclaim(nowTickMs: 65_000, lastReclaimTickMs: 50_000),
            "V14.1 MemoryTrim: Permits interactive reclaim after 15s cooldown");

        // Background-idle state toggle updates cleanly.
        MemoryTrimHelper.SetMainWindowBackgroundIdle(true);
        check(MemoryTrimHelper.IsMainWindowBackgroundIdle,
            "V14.1 MemoryTrim: SetMainWindowBackgroundIdle(true) marks background idle");
        MemoryTrimHelper.SetMainWindowBackgroundIdle(false);
        check(!MemoryTrimHelper.IsMainWindowBackgroundIdle,
            "V14.1 MemoryTrim: SetMainWindowBackgroundIdle(false) restores foreground state");
    }

    private sealed record DummyEntry(string Id, string Title, string Badge, bool Pinned = false);

    private static void CheckGalleryCollectionSyncBehavior(Action<bool, string> check)
    {
        var initial = Enumerable.Range(1, 200)
            .Select(i => new DummyEntry($"w{i}", $"Title {i}", $"{i} MB"))
            .ToList();
        var collection = new ObservableCollection<DummyEntry>(initial);
        var stamps = initial.Select(e => (e.Title, e.Badge, e.Pinned)).ToList();

        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => events.Add(e.Action);

        // 1. Identical refresh -> 0 CollectionChanged events!
        var sameCopy = initial.Select(e => e with { }).ToArray();
        var noop = GalleryCollectionSync.Sync(
            collection, stamps, sameCopy, e => e.Id, e => (e.Title, e.Badge, e.Pinned));
        check(!noop.RequiresReset && !noop.HasAnyChange && events.Count == 0,
            "V14.2 GallerySync: Identical refresh fires zero CollectionChanged events");

        // 2. Metadata-only refresh (3 items updated out of 200) -> exactly 3 Replace events, zero Reset!
        var metaUpdated = initial.Select(e => e with { }).ToArray();
        metaUpdated[5] = metaUpdated[5] with { Badge = "99 MB" };
        metaUpdated[42] = metaUpdated[42] with { Title = "Renamed 43" };
        metaUpdated[199] = metaUpdated[199] with { Pinned = true };
        var metaRes = GalleryCollectionSync.Sync(
            collection, stamps, metaUpdated, e => e.Id, e => (e.Title, e.Badge, e.Pinned));
        check(!metaRes.RequiresReset
            && metaRes.Replaced == 3
            && metaRes.Removed == 0 && metaRes.Inserted == 0 && metaRes.Moved == 0
            && events.Count == 3 && events.All(a => a == NotifyCollectionChangedAction.Replace)
            && collection[42].Title == "Renamed 43" && collection[199].Pinned,
            "V14.2 GallerySync: Metadata-only update replaces only changed indices in place");

        // 3. Pin-to-top move + metadata stamp change -> 1 Move + 1 Replace, zero Reset!
        events.Clear();
        var pinnedList = metaUpdated.ToList();
        var movedItem = pinnedList[50] with { Pinned = true };
        pinnedList.RemoveAt(50);
        pinnedList.Insert(0, movedItem);
        var moveRes = GalleryCollectionSync.Sync(
            collection, stamps, pinnedList, e => e.Id, e => (e.Title, e.Badge, e.Pinned));
        check(!moveRes.RequiresReset
            && moveRes.Moved == 1 && moveRes.Replaced == 1
            && moveRes.Removed == 0 && moveRes.Inserted == 0
            && events.Contains(NotifyCollectionChangedAction.Move)
            && !events.Contains(NotifyCollectionChangedAction.Reset)
            && collection[0].Id == movedItem.Id && collection[0].Pinned
            && collection.Count == pinnedList.Count,
            "V14.2 GallerySync: Pin-to-top uses Move + Replace without resetting GridView");

        // 4. Small filter delta (remove 5, insert 2) -> incremental Remove + Add, zero Reset!
        events.Clear();
        var filtered = pinnedList.ToList();
        filtered.RemoveRange(10, 5);
        filtered.Insert(3, new DummyEntry("new-a", "New A", "1 MB"));
        filtered.Add(new DummyEntry("new-b", "New B", "2 MB"));
        var deltaRes = GalleryCollectionSync.Sync(
            collection, stamps, filtered, e => e.Id, e => (e.Title, e.Badge, e.Pinned));
        check(!deltaRes.RequiresReset
            && deltaRes.Removed == 5 && deltaRes.Inserted == 2
            && !events.Contains(NotifyCollectionChangedAction.Reset)
            && collection.Select(e => e.Id).SequenceEqual(filtered.Select(e => e.Id)),
            "V14.2 GallerySync: Small add/remove delta mutates incrementally and preserves exact order");

        // 5. Disjoint set -> falls back cleanly to RequiresReset without mutating target!
        events.Clear();
        var disjoint = Enumerable.Range(1, 30).Select(i => new DummyEntry($"folder-{i}", $"Folder {i}", "")).ToArray();
        var disjointRes = GalleryCollectionSync.Sync(
            collection, stamps, disjoint, e => e.Id, e => (e.Title, e.Badge, e.Pinned));
        check(disjointRes.RequiresReset && events.Count == 0,
            "V14.2 GallerySync: Disjoint folder switch cleanly requests single bulk reset");

        // 6. Full reverse of 200 items (massive move churn > budget) -> falls back to RequiresReset!
        events.Clear();
        var reversed = collection.Reverse().ToArray();
        var reverseRes = GalleryCollectionSync.Sync(
            collection, stamps, reversed, e => e.Id, e => (e.Title, e.Badge, e.Pinned));
        check(reverseRes.RequiresReset && events.Count == 0,
            "V14.2 GallerySync: Full 200-item sort reversal falls back to bulk reset instead of 199 Move events");

        // 7. Duplicate keys -> defensive fallback to RequiresReset!
        var dupes = new[] { new DummyEntry("dup", "A", ""), new DummyEntry("dup", "B", "") };
        var dupeRes = GalleryCollectionSync.Sync(
            collection, stamps, dupes, e => e.Id, e => (e.Title, e.Badge, e.Pinned));
        check(dupeRes.RequiresReset,
            "V14.2 GallerySync: Duplicate keys fall back safely to bulk reset");
    }

    private static void CheckBilibiliImagePipelinePooledStreaming(Action<bool, string> check)
    {
        // 1. Known Content-Length fast path (> 85 KiB LOH payload delivered in small TCP chunks).
        byte[] knownPng = MakePayloadWithPngHeader(140_000, seed: 11);
        using (var content = new StreamContent(new ChunkedMemoryStream(knownPng, chunkSize: 7000)))
        {
            content.Headers.ContentLength = knownPng.Length;
            var (bytes, invalid) = BilibiliImagePipeline.ReadBodyCoreAsync(
                content, maxBytes: 512_000, stallTimeout: TimeSpan.FromSeconds(5), CancellationToken.None, validateImageHeaderEarly: true)
                .GetAwaiter().GetResult();
            check(!invalid && bytes is not null && bytes.AsSpan().SequenceEqual(knownPng),
                "V14.3 Pipeline: Known Content-Length fast path returns exact bytes across chunked reads");
        }

        // 2. Unknown Content-Length (> 200 KiB spanning multiple 64 KiB SOH ArrayPool chunks).
        byte[] chunkedPng = MakePayloadWithPngHeader(210_321, seed: 29);
        using (var content = new StreamContent(new ChunkedMemoryStream(chunkedPng, chunkSize: 5113)))
        {
            var (bytes, invalid) = BilibiliImagePipeline.ReadBodyCoreAsync(
                content, maxBytes: 512_000, stallTimeout: TimeSpan.FromSeconds(5), CancellationToken.None, validateImageHeaderEarly: true)
                .GetAwaiter().GetResult();
            check(!invalid && bytes is not null && bytes.AsSpan().SequenceEqual(chunkedPng),
                "V14.3 Pipeline: Unknown Content-Length accumulates across pooled 64 KiB SOH chunks accurately");
        }

        // 3. Early 12-byte magic-header rejection aborts immediately before reading rest of HTML body.
        byte[] htmlError = Encoding.UTF8.GetBytes("<html><body>502 Bad Gateway" + new string('x', 200_000) + "</body></html>");
        var trackingStream = new ChunkedMemoryStream(htmlError, chunkSize: 4096);
        using (var content = new StreamContent(trackingStream))
        {
            var (bytes, invalid) = BilibiliImagePipeline.ReadBodyCoreAsync(
                content, maxBytes: 512_000, stallTimeout: TimeSpan.FromSeconds(5), CancellationToken.None, validateImageHeaderEarly: true)
                .GetAwaiter().GetResult();
            check(bytes is null && invalid && trackingStream.BytesRead <= 4096,
                $"V14.3 Pipeline: Invalid HTML payload rejected on first chunk ({trackingStream.BytesRead}B read, zero LOH alloc)");
        }

        // 4. Oversize rejection (streaming without Content-Length).
        byte[] oversizePng = MakePayloadWithPngHeader(120_000, seed: 7);
        using (var content = new StreamContent(new ChunkedMemoryStream(oversizePng, chunkSize: 16_384)))
        {
            var (bytes, invalid) = BilibiliImagePipeline.ReadBodyCoreAsync(
                content, maxBytes: 64_000, stallTimeout: TimeSpan.FromSeconds(5), CancellationToken.None, validateImageHeaderEarly: true)
                .GetAwaiter().GetResult();
            check(bytes is null && !invalid,
                "V14.3 Pipeline: Oversize streaming payload rejected cleanly without invalidHeader false positive");
        }

        // 5. Reused stall CTS fires cleanly on stalled body stream.
        using (var content = new StreamContent(new NeverEndingStallStream()))
        {
            bool timedOut = false;
            try
            {
                _ = BilibiliImagePipeline.ReadBodyCoreAsync(
                    content, maxBytes: 64_000, stallTimeout: TimeSpan.FromMilliseconds(120), CancellationToken.None, validateImageHeaderEarly: false)
                    .GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
            }
            check(timedOut, "V14.3 Pipeline: Reused stall CTS cancels hung body streams promptly");
        }
    }

    private static void CheckUiBatchCoalescers(Action<bool, string> check)
    {
        // 1. KeyedLatestBatchQueue coalesces bursts to 1 schedule and keeps highest quality tier.
        var keyed = new KeyedLatestBatchQueue<string, (string Id, int Tier)>(StringComparer.Ordinal);
        bool s1 = keyed.Enqueue("a", ("a", 1), static (old, next) => next.Tier >= old.Tier);
        bool s2 = keyed.Enqueue("a", ("a", 3), static (old, next) => next.Tier >= old.Tier);
        bool s3 = keyed.Enqueue("a", ("a", 2), static (old, next) => next.Tier >= old.Tier); // lower tier must NOT downgrade
        bool s4 = keyed.Enqueue("b", ("b", 1), static (old, next) => next.Tier >= old.Tier);
        check(s1 && !s2 && !s3 && !s4,
            "V14.3 Coalescer: KeyedLatestBatchQueue schedules exactly once across a burst");

        var drained = new List<(string Id, int Tier)>();
        int count = keyed.DrainInto(drained);
        var map = drained.ToDictionary(x => x.Id, x => x.Tier);
        check(count == 2 && map["a"] == 3 && map["b"] == 1,
            "V14.3 Coalescer: KeyedLatestBatchQueue retains highest tier and deduplicates burst");

        // After drain, next enqueue schedules again cleanly.
        bool s5 = keyed.Enqueue("c", ("c", 2));
        check(s5, "V14.3 Coalescer: KeyedLatestBatchQueue re-arms schedule cleanly after drain");

        // 2. BoundedWorkCoalescer drains in bounded per-frame chunks and tracks hasMore accurately.
        var work = new BoundedWorkCoalescer<int>();
        bool w1 = work.Enqueue(1);
        bool w2 = work.Enqueue(2);
        bool w3 = work.Enqueue(3);
        bool w4 = work.Enqueue(4);
        bool w5 = work.Enqueue(5);
        check(w1 && !w2 && !w3 && !w4 && !w5,
            "V14.3 Coalescer: BoundedWorkCoalescer coalesces 5 worker completions into 1 UI trigger");

        var batch = new List<int>();
        bool hasMore1 = work.DrainBatch(batch, maxBatchSize: 3);
        check(hasMore1 && batch.SequenceEqual([1, 2, 3]),
            "V14.3 Coalescer: BoundedWorkCoalescer drains first 3 items and reports hasMore=true");

        // Concurrent enqueue while hasMore=true must NOT double-schedule.
        bool w6 = work.Enqueue(6);
        check(!w6, "V14.3 Coalescer: Enqueue while follow-up pump is pending does not double-schedule");

        bool hasMore2 = work.DrainBatch(batch, maxBatchSize: 3);
        check(!hasMore2 && batch.SequenceEqual([4, 5, 6]),
            "V14.3 Coalescer: Second turn drains remaining 3 items and clears scheduled flag");

        bool w7 = work.Enqueue(7);
        check(w7, "V14.3 Coalescer: Re-arms schedule cleanly once drained empty");
    }

    private static void CheckSourceGuards(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string appCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "App.xaml.cs"));
        string mainPageCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.xaml.cs"));
        string biliCacheCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "BilibiliHarvestWindow.ImageCache.cs"));
        string biliBindCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "BilibiliHarvestWindow.ImageBinding.cs"));
        string wsCoverCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WorkshopBrowserWindow.CoverLoader.cs"));

        check(appCs.Contains("TryClaimInteractiveReclaimSlot()", StringComparison.Ordinal)
            && appCs.Contains("_dockIdleReleaseCts", StringComparison.Ordinal)
            && appCs.Contains("MemoryTrimHelper.SetMainWindowBackgroundIdle(paused)", StringComparison.Ordinal),
            "V14 Guard: App.xaml.cs uses non-blocking interactive reclaim and cancelable two-stage Dock idle trim");

        check(mainPageCs.Contains("GalleryCollectionSync.Sync(", StringComparison.Ordinal)
            && mainPageCs.Contains("ObservableCollection<WallpaperGalleryEntry>", StringComparison.Ordinal),
            "V14 Guard: MainPage.UpdateUI uses incremental GalleryCollectionSync on ObservableCollection");

        check(biliCacheCs.Contains("CopyToBuffer(bmp.PixelBuffer)", StringComparison.Ordinal)
            && biliCacheCs.Contains("GetSoftwareBitmapAsync(", StringComparison.Ordinal)
            && biliBindCs.Contains("_pendingAssetReady", StringComparison.Ordinal),
            "V14 Guard: BilibiliHarvestWindow eliminates DetachPixelData LOH copy and coalesces AssetReady dispatches");

        check(wsCoverCs.Contains("_pendingSurfaceBinds", StringComparison.Ordinal)
            && wsCoverCs.Contains("_pendingDisposeEntries", StringComparison.Ordinal),
            "V14 Guard: WorkshopBrowserWindow.CoverLoader coalesces eviction disposes and static surface UI binds");
    }

    private static byte[] MakePayloadWithPngHeader(int length, int seed)
    {
        byte[] data = new byte[length];
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        pngSig.CopyTo(data, 0);
        for (int i = pngSig.Length; i < length; i++)
            data[i] = (byte)((i * 31 + seed) & 0xFF);
        return data;
    }

    private sealed class ChunkedMemoryStream(byte[] data, int chunkSize) : Stream
    {
        private int _pos;
        public int BytesRead => _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, chunkSize), data.Length - _pos);
            if (take <= 0) return 0;
            Buffer.BlockCopy(data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int take = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _pos);
            if (take <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_pos, take).CopyTo(buffer.Span);
            _pos += take;
            return ValueTask.FromResult(take);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NeverEndingStallStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
