using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

/// <summary>
/// Wave S5 behavioral &amp; adversarial verification suite for core algorithms:
/// 1) PkgTexUnpacker &amp; TexImageDecoder (valid v1/v2 + multi-mip + adversarial/fuzz hardening)
/// 2) WorkshopPageLruCache, BoundedFifoCache, WorkshopPreviewCache, WorkshopThumbnailDiskCache
/// 3) ScreenshotTitleCleaner, OCR normalization &amp; ScreenshotVisualScorer
/// 4) SimilarWallpaperMatcher perceptual invariance &amp; degenerate flat-image checks
/// 5) WallpaperHdExporter, WallpaperFramingMath &amp; ThemeCropMath crop/aspect/clamp math
/// 6) SteamLibraryService OOBE registry (HKCU -&gt; WOW6432Node -&gt; HKLM -&gt; ProgramFiles -&gt; Custom) &amp; VDF parsing
/// </summary>
internal static class CoreAlgorithmVerificationChecks
{
    public static void Run(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-core-algo-");
        try
        {
            RunPkgTexAdversarialAndMipChecks(tempRoot.FullName, check);
            RunCacheEvictionAndConcurrencyChecks(tempRoot.FullName, check);
            RunScreenshotCleanerAndVisualScorerChecks(check);
            RunSimilarWallpaperInvarianceChecks(check);
            RunExporterFramingAndCropMathChecks(check);
            RunSteamOobeRegistryFallbackChecks(tempRoot.FullName, check);
            Console.WriteLine("Core algorithm verification checks passed.");
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 1. PkgTexUnpacker & TexImageDecoder (Valid + Adversarial + Fuzz)
    // =========================================================================

    private static void RunPkgTexAdversarialAndMipChecks(string root, Action<bool, string> check)
    {
        // 1A. Synthetic PKGV0001 & PKGV0002 with multi-mipmap TEXB0002 verifying preview mip selection
        byte[] mip0 = BuildSolidRgba(128, 128, r: 255, g: 0, b: 0, a: 255);   // Red mip 0 (128x128)
        byte[] mip1 = BuildSolidRgba(64, 64, r: 0, g: 220, b: 40, a: 255);    // Green mip 1 (64x64)
        byte[] mip2 = BuildSolidRgba(32, 32, r: 0, g: 0, b: 255, a: 255);     // Blue mip 2 (32x32)
        byte[] multiMipTex = BuildMultiMipTexV2(TexPixelFormat.Rgba8888, [(128, 128, mip0), (64, 64, mip1), (32, 32, mip2)]);

        string pkgV1 = Path.Combine(root, "multimip_v1.pkg");
        WritePkg(pkgV1, "PKGV0001", [("textures/hero.tex", multiMipTex), ("data/meta.json", Encoding.UTF8.GetBytes("{}"))]);
        var infoV1 = PkgTexUnpacker.InspectPackage(pkgV1);
        check(infoV1.VersionMagic == "PKGV0001"
            && infoV1.Entries.Count == 2
            && infoV1.Entries[0].TexInfo is { MipmapCount: 3, TextureWidth: 128, TextureHeight: 128, ContainerVersion: 2 },
            "S5 PKG/TEX: PKGV0001 + multi-mip TEXB0002 header parsed with exact mipmap count & dimensions");

        // DecodePreview with maxEdge=64 must pick mip1 (64x64 green) directly without decoding 128x128 mip0
        var preview64 = PkgTexUnpacker.DecodeEntryPreviewBgra(pkgV1, infoV1.Entries[0], maxEdge: 64);
        check(preview64 is { Width: 64, Height: 64 }
            && preview64.Pixels[0] == 40 && preview64.Pixels[1] == 220 && preview64.Pixels[2] == 0 && preview64.Pixels[3] == 255,
            "S5 PKG/TEX: DecodeEntryPreviewBgra selects smallest mip >= maxEdge (64x64 green mip1)");

        // Full Decode always decodes mip0 (128x128 red)
        var fullDecoded = TexImageDecoder.Decode(multiMipTex);
        check(fullDecoded.Width == 128 && fullDecoded.Height == 128
            && fullDecoded.BgraPixels is { Length: 128 * 128 * 4 }
            && fullDecoded.BgraPixels[0] == 0 && fullDecoded.BgraPixels[1] == 0 && fullDecoded.BgraPixels[2] == 255,
            "S5 PKG/TEX: TexImageDecoder.Decode returns full-resolution mip0 (128x128 red)");

        // PKGV0002 with TEXB0001 valid round-trip
        byte[] texV1 = BuildSingleMipTex(texbVersion: 1, TexPixelFormat.Rgba8888, 4, 4, BuildSolidRgba(4, 4, 15, 160, 240, 255));
        string pkgV2 = Path.Combine(root, "valid_v2.mpkg");
        WritePkg(pkgV2, "PKGV0002", [("tex/v1.tex", texV1)]);
        var infoV2 = PkgTexUnpacker.InspectPackage(pkgV2);
        check(infoV2.VersionMagic == "PKGV0002"
            && infoV2.Entries.Single().TexInfo is { ContainerVersion: 1, TextureWidth: 4, TextureHeight: 4 },
            "S5 PKG/TEX: PKGV0002 + TEXB0001 parsed cleanly");

        // 1B. Adversarial PKG inputs: truncated, negative/huge entry count, pathLen overflow, int overflow sizes, traversal
        check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackageStream(new MemoryStream([]))),
            "S5 PKG adversarial: empty stream rejected");
        check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackageStream(new MemoryStream(new byte[11]))),
            "S5 PKG adversarial: 11-byte truncated stream rejected");

        foreach (int badCount in new[] { -1, int.MinValue, PkgTexUnpacker.MaxEntryCount + 1, int.MaxValue })
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(8);
                bw.Write(Encoding.ASCII.GetBytes("PKGV0001"));
                bw.Write(badCount);
            }
            check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackageStream(ms)),
                $"S5 PKG adversarial: entryCount={badCount} rejected without OOM");
        }

        foreach (int badPathLen in new[] { -10, 0, PkgTexUnpacker.MaxEntryPathBytes + 1, int.MaxValue })
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(8);
                bw.Write(Encoding.ASCII.GetBytes("PKGV0001"));
                bw.Write(1);
                bw.Write(badPathLen);
                bw.Write(new byte[32]);
            }
            check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackageStream(ms)),
                $"S5 PKG adversarial: pathLen={badPathLen} rejected cleanly");
        }

        // Negative & integer-overflow offset/length combinations
        foreach (var (relOffset, entryLen) in new[] { (-1, 4), (0, -1), (int.MaxValue, int.MaxValue), (int.MaxValue, 16) })
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(8);
                bw.Write(Encoding.ASCII.GetBytes("PKGV0001"));
                bw.Write(1);
                byte[] name = Encoding.UTF8.GetBytes("a.bin");
                bw.Write(name.Length);
                bw.Write(name);
                bw.Write(relOffset);
                bw.Write(entryLen);
                bw.Write(new byte[16]);
            }
            check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackageStream(ms)),
                $"S5 PKG adversarial: offset={relOffset}, len={entryLen} rejected with InvalidDataException");
        }

        // Backslash/forward-slash path traversal, rooted paths, drive-relative, null byte & control chars
        string[] maliciousPaths =
        [
            @"..\escape.png",
            @"materials\..\..\escape.png",
            "materials/../escape.png",
            "/etc/passwd",
            @"\Windows\win.ini",
            @"D:relative.tex",
            "bad\0null.tex",
            "bad\u0007ctrl.tex",
            "   ",
            "././."
        ];
        foreach (string evil in maliciousPaths)
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(8);
                bw.Write(Encoding.ASCII.GetBytes("PKGV0001"));
                bw.Write(1);
                byte[] name = Encoding.UTF8.GetBytes(evil);
                bw.Write(name.Length);
                bw.Write(name);
                bw.Write(0);
                bw.Write(4);
                bw.Write(new byte[4]);
            }
            check(ThrowsInvalidData(() => PkgTexUnpacker.InspectPackageStream(ms)),
                $"S5 PKG security: malicious entry path rejected safely ({evil.Replace("\0", "\\0").Replace("\u0007", "\\u0007")})");
        }

        // Crafted PkgEntryInfo with long.MaxValue offset (overflow guard in ReadEntryBytes & TexImageDecoder stream APIs)
        var overflowEntry = new PkgEntryInfo("ok.tex", "ok.tex", ".tex", PkgEntryCategory.Texture, long.MaxValue, 64, 4, 4, null);
        check(ThrowsInvalidData(() => PkgTexUnpacker.ReadEntryBytes(pkgV1, overflowEntry)),
            "S5 PKG overflow guard: ReadEntryBytes rejects AbsoluteOffset=long.MaxValue without wraparound");
        using (var fs = File.OpenRead(pkgV1))
        {
            check(TexImageDecoder.TryPeekHeader(fs, long.MaxValue, 64) is null
                && TexImageDecoder.DecodePreviewFromStream(fs, long.MaxValue, 64, 64) is null
                && ThrowsInvalidData(() => TexImageDecoder.DecodeFromStream(fs, long.MaxValue, 64)),
                "S5 TEX overflow guard: stream slice helpers reject offset=long.MaxValue safely");
        }

        // 1C. Adversarial TEX OOM bomb (16384x16384 claimed with 1-byte payload -> MUST NOT allocate 1 GiB!)
        byte[] oomBombTex = BuildSingleMipTex(texbVersion: 3, TexPixelFormat.Rgba8888, 16384, 16384, [0x42]);
        long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        bool oomBombRejected = ThrowsInvalidData(() => TexImageDecoder.Decode(oomBombTex));
        var oomPreview = TexImageDecoder.DecodePreview(oomBombTex, maxEdge: 256);
        long deltaAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
        check(oomBombRejected && oomPreview is null && deltaAlloc < 2 * 1024 * 1024,
            $"S5 TEX OOM-bomb guard: 16384x16384 with 1B payload rejected without LOH spike (alloc={deltaAlloc}B)");

        // 1D. Adversarial malformed TEXB0001 mipmap headers (negative/huge dims, oversized byteCount)
        foreach (var (mw, mh, bc) in new[] { (-4, 4, 64), (4, -4, 64), (99999, 4, 64), (4, 4, -1), (4, 4, 999999) })
        {
            byte[] badV1Tex = BuildRawTexB1WithMipHeader(mw, mh, bc, [1, 2, 3, 4]);
            using var ms = new MemoryStream(badV1Tex);
            check(TexImageDecoder.TryPeekHeader(ms, 0, badV1Tex.Length) is null
                && ThrowsInvalidData(() => TexImageDecoder.Decode(badV1Tex)),
                $"S5 TEXB0001 guard: malformed mip header ({mw}x{mh}, len={bc}) rejected in both Peek & Decode");
        }

        // 1E. Deterministic PRNG fuzzing (200 mutated/random buffers) -> zero unexpected exceptions
        var rng = new Random(20260505);
        byte[] lz4Scratch = new byte[512];
        bool fuzzClean = true;
        string? fuzzFailure = null;
        for (int i = 0; i < 200; i++)
        {
            byte[] buf = i < 40
                ? MutateBytes(multiMipTex, rng, mutations: (i % 8) + 1)
                : RandomBytes(rng, length: rng.Next(0, 384));

            try
            {
                using var ms = new MemoryStream(buf);
                PkgTexUnpacker.InspectPackageStream(ms);
            }
            catch (InvalidDataException) { }
            catch (Exception ex) { fuzzClean = false; fuzzFailure = $"PKG fuzz #{i}: {ex.GetType().Name}: {ex.Message}"; break; }

            try
            {
                TexImageDecoder.Decode(buf);
            }
            catch (InvalidDataException) { }
            catch (NotSupportedException) { }
            catch (Exception ex) { fuzzClean = false; fuzzFailure = $"TEX Decode fuzz #{i}: {ex.GetType().Name}: {ex.Message}"; break; }

            try
            {
                _ = TexImageDecoder.DecodePreview(buf, maxEdge: 128);
            }
            catch (InvalidDataException) { }
            catch (NotSupportedException) { }
            catch (Exception ex) { fuzzClean = false; fuzzFailure = $"TEX Preview fuzz #{i}: {ex.GetType().Name}: {ex.Message}"; break; }

            try
            {
                TexImageDecoder.DecompressLz4Block(buf, lz4Scratch);
            }
            catch (InvalidDataException) { }
            catch (Exception ex) { fuzzClean = false; fuzzFailure = $"LZ4 fuzz #{i}: {ex.GetType().Name}: {ex.Message}"; break; }
        }
        check(fuzzClean, fuzzFailure ?? "S5 PKG/TEX/LZ4 fuzz: 200 random/mutated inputs produced zero crashes or OOM");
    }

    // =========================================================================
    // 2. Cache Eviction Math & Concurrent Stress Tests
    // =========================================================================

    private static void RunCacheEvictionAndConcurrencyChecks(string root, Action<bool, string> check)
    {
        // 2A. WorkshopPageLruCache: exact LRU promotion, eviction, duplicate overwrite, TTL, rating revocation, canonical key
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var pageCache = new WorkshopPageLruCache(capacity: 3, ttl: TimeSpan.FromSeconds(60), timeProvider: clock);

        static WorkshopSearchQuery MakeQuery(string text, WallpaperRatingFilter rating = WallpaperRatingFilter.Everyone) =>
            new() { SearchText = text, RatingFilter = rating, Page = 1 };

        static WorkshopRemoteItem MakeRemote(ulong id, string title, ulong subs = 100) =>
            new(id, title, "", 0, 0, 0, 1024, 0, 0, 0f, subs, 0, [], "", WallpaperContentRating.Everyone, "Scene", null, null, false, false);

        static WorkshopBrowsePage MakePage(ulong id) =>
            new(
                Items: [WorkshopBrowseItem.FromRemoteItem(MakeRemote(id, $"Item {id}"))],
                TotalMatching: 1,
                Page: 1,
                PageSize: 30,
                NextCursor: null,
                BackendSource: WorkshopSearchBackend.HttpSsr);

        var qA = MakeQuery("alpha");
        var qB = MakeQuery("beta", WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable);
        var qC = MakeQuery("gamma", WallpaperRatingFilter.All);
        var qD = MakeQuery("delta");

        pageCache.Put(qA, MakePage(1));
        pageCache.Put(qB, MakePage(2));
        pageCache.Put(qC, MakePage(3));
        check(pageCache.Count == 3 && pageCache.Capacity == 3,
            "S5 WorkshopPageLruCache: tracks exact count up to capacity");

        // Access A -> promotes A to MRU; LRU order is now [B (oldest), C, A (newest)]
        check(pageCache.TryGet(qA, out var hitA) && hitA.Items[0].Id == 1,
            "S5 WorkshopPageLruCache: TryGet returns cached page and promotes entry");

        // Insert D -> must evict B (oldest), keeping A, C, D
        pageCache.Put(qD, MakePage(4));
        check(pageCache.Count == 3
            && !pageCache.TryGet(qB, out _)
            && pageCache.TryGet(qA, out _)
            && pageCache.TryGet(qC, out _)
            && pageCache.TryGet(qD, out _),
            "S5 WorkshopPageLruCache: exact LRU eviction drops least-recently-used B after A promotion");

        // Duplicate key overwrite: updates value, promotes to MRU, preserves exact Count == 3
        pageCache.Put(qA, MakePage(101));
        check(pageCache.Count == 3 && pageCache.TryGet(qA, out var updatedA) && updatedA.Items[0].Id == 101,
            "S5 WorkshopPageLruCache: duplicate key overwrite replaces payload without leaking capacity");

        // TTL expiry + allowExpired offline/429 fallback
        clock.Advance(TimeSpan.FromSeconds(61));
        check(!pageCache.TryGet(qA, out _, allowExpired: false)
            && pageCache.TryGet(qA, out var staleA, allowExpired: true) && staleA.Items[0].Id == 101,
            "S5 WorkshopPageLruCache: TTL expires normal reads while preserving allowExpired fallback");

        // Rating revocation must purge Mature/All entry (qC) while retaining Everyone-only entries (qA, qD)
        int evictedRatings = pageCache.EvictDisallowedRatings(WallpaperRatingFilter.Everyone);
        check(evictedRatings == 1
            && !pageCache.TryGet(qC, out _, allowExpired: true)
            && pageCache.TryGet(qA, out _, allowExpired: true)
            && pageCache.TryGet(qD, out _, allowExpired: true),
            "S5 WorkshopPageLruCache: EvictDisallowedRatings purges sensitive cached pages even when TTL-expired");

        // Capacity <= 0 clamps cleanly to 1
        var capZero = new WorkshopPageLruCache(capacity: 0, timeProvider: clock);
        capZero.Put(qA, MakePage(1));
        capZero.Put(qB, MakePage(2));
        check(capZero.Capacity == 1 && capZero.Count == 1 && !capZero.TryGet(qA, out _) && capZero.TryGet(qB, out _),
            "S5 WorkshopPageLruCache: non-positive capacity clamps safely to 1");

        // BuildCanonicalKey order-independence, case-folding & API key hashing (never leaks raw key)
        var k1 = WorkshopPageLruCache.BuildCanonicalKey(new WorkshopSearchQuery
        {
            SearchText = "  Frieren  ",
            RequiredTags = ["Anime", "4K"],
            ExcludedTags = ["Horror", "Gore"],
            RequiredTagGroups = [new WorkshopTagGroup(["Scene", "Video"])],
            ApiKeyOptions = new WorkshopApiKeyOptions(WorkshopApiKeyMode.UserProvidedOptional, UserApiKey: "SUPER_SECRET_KEY_12345")
        });
        var k2 = WorkshopPageLruCache.BuildCanonicalKey(new WorkshopSearchQuery
        {
            SearchText = "frieren",
            RequiredTags = ["4k", "anime", "ANIME"],
            ExcludedTags = ["gore", "horror"],
            RequiredTagGroups = [new WorkshopTagGroup(["video", "scene"])],
            ApiKeyOptions = new WorkshopApiKeyOptions(WorkshopApiKeyMode.UserProvidedOptional, UserApiKey: "SUPER_SECRET_KEY_12345")
        });
        check(k1 == k2 && !k1.Contains("SUPER_SECRET_KEY_12345", StringComparison.Ordinal) && k1.Contains("|key=", StringComparison.Ordinal),
            "S5 WorkshopPageLruCache: BuildCanonicalKey is order/case-invariant and hashes UserApiKey without secret leak");

        // Concurrent thread-safety stress test on WorkshopPageLruCache
        var stressPageCache = new WorkshopPageLruCache(capacity: 8, ttl: TimeSpan.FromMinutes(5), timeProvider: clock);
        Exception? pageStressErr = null;
        Parallel.For(0, 8, worker =>
        {
            try
            {
                for (int i = 0; i < 300; i++)
                {
                    var rating = (i % 3 == 0) ? WallpaperRatingFilter.All : WallpaperRatingFilter.Everyone;
                    var q = MakeQuery($"item-{(worker * 7 + i) % 24}", rating);
                    stressPageCache.Put(q, MakePage((ulong)(i + 1)));
                    _ = stressPageCache.TryGet(q, out _);
                    if (i % 40 == 0) stressPageCache.EvictDisallowedRatings(WallpaperRatingFilter.Everyone);
                    if (stressPageCache.Count > 8)
                        throw new InvalidOperationException($"Capacity exceeded: {stressPageCache.Count}");
                }
            }
            catch (Exception ex) { Interlocked.CompareExchange(ref pageStressErr, ex, null); }
        });
        check(pageStressErr is null && stressPageCache.Count <= 8,
            pageStressErr?.Message ?? "S5 WorkshopPageLruCache: 8-thread concurrent stress test passes with strict capacity invariant");

        // 2B. BoundedFifoCache: true FIFO (overwrite does NOT refresh eviction order) + concurrent stress test
        var fifo = new BoundedFifoCache<string, int>(maxEntries: 3, StringComparer.OrdinalIgnoreCase);
        fifo.Set("A", 1);
        fifo.Set("B", 2);
        fifo.Set("C", 3);
        fifo.Set("a", 99); // overwrite existing key: value updates, FIFO order stays [A, B, C]
        fifo.Set("D", 4);  // must evict A (oldest inserted)
        check(!fifo.ContainsKey("A")
            && fifo.TryGetValue("B", out int vb) && vb == 2
            && fifo.TryGetValue("C", out int vc) && vc == 3
            && fifo.TryGetValue("D", out int vd) && vd == 4,
            "S5 BoundedFifoCache: duplicate key overwrite updates value while preserving strict FIFO eviction order");

        var stressFifo = new BoundedFifoCache<int, int>(maxEntries: 32);
        Exception? fifoStressErr = null;
        Parallel.For(0, 8, worker =>
        {
            try
            {
                for (int i = 0; i < 400; i++)
                {
                    int key = (worker * 13 + i) % 96;
                    stressFifo.Set(key, key * 10);
                    if (stressFifo.TryGetValue(key, out int val) && val != key * 10)
                        throw new InvalidOperationException($"Corrupted value for key {key}: {val}");
                }
            }
            catch (Exception ex) { Interlocked.CompareExchange(ref fifoStressErr, ex, null); }
        });
        check(fifoStressErr is null,
            fifoStressErr?.Message ?? "S5 BoundedFifoCache: 8-thread concurrent stress test passes with zero corruption");

        // 2C. WorkshopPreviewCache<TResource> & WorkshopPreviewCachePolicy: byte budget, pin priority, overwrite disposal, atomic reject counter
        long pressureAdded = 0, pressureRemoved = 0;
        var pressureLedger = new WorkshopPreviewMemoryPressure(
            addPressure: b => Interlocked.Add(ref pressureAdded, b),
            removePressure: b => Interlocked.Add(ref pressureRemoved, b));
        var limits = new WorkshopPreviewCacheLimits
        {
            MaxTotalBytes = 4096,
            MaxStaticEntries = 3,
            MaxActiveGifStreams = 1
        };
        int disposedResources = 0;
        int stoppedGifs = 0;
        using (var previewCache = new WorkshopPreviewCache<StubPreviewResource>(
            limits,
            disposeResource: r => { r.Dispose(); Interlocked.Increment(ref disposedResources); },
            stopGifCallback: (_, _) => Interlocked.Increment(ref stoppedGifs),
            memoryPressure: pressureLedger))
        {
            var r1 = new StubPreviewResource(1);
            var r2 = new StubPreviewResource(2);
            var r3 = new StubPreviewResource(3);
            check(previewCache.TryPut(1, r1, 1000, isGif: false)
                && previewCache.TryPut(2, r2, 1000, isGif: false)
                && previewCache.TryPut(3, r3, 1000, isGif: false),
                "S5 WorkshopPreviewCache: admits 3 static items within 4096B budget");

            // Pin item 1 (oldest) so inserting item 4 must evict unpinned item 2 instead of pinned item 1!
            previewCache.SetPinned(1, true);
            var r4 = new StubPreviewResource(4);
            check(previewCache.TryPut(4, r4, 1000, isGif: false)
                && previewCache.TryGet(1, out _)
                && !previewCache.TryGet(2, out _)
                && r2.IsDisposed
                && previewCache.TryGet(3, out _)
                && previewCache.TryGet(4, out _),
                "S5 WorkshopPreviewCache: pinned oldest item survives eviction while oldest unpinned item is evicted & disposed");

            // Overwrite item 3 with a new resource: disposes old r3 and updates pressure accurately
            var r3New = new StubPreviewResource(30);
            check(previewCache.TryPut(3, r3New, 850, isGif: false)
                && r3.IsDisposed
                && previewCache.TryGet(3, out var fetched3) && ReferenceEquals(fetched3, r3New)
                && previewCache.GetSnapshot().TotalBytes == 2850
                && previewCache.GetSnapshot().TrackedPressureBytes == 2850,
                "S5 WorkshopPreviewCache: duplicate key overwrite disposes replaced resource and tracks exact bytes");

            // Oversize rejection & concurrent atomic counter test
            var huge = new StubPreviewResource(99);
            check(!previewCache.TryPut(99, huge, 9000, isGif: false) && huge.IsDisposed,
                "S5 WorkshopPreviewCache: oversize item rejected and immediately disposed");

            Parallel.For(0, 64, i =>
            {
                if (i % 2 == 0)
                    previewCache.RecordOversizeRejection();
                else
                    previewCache.TryPut((ulong)(500 + i), new StubPreviewResource(500 + i), 9000, isGif: false);
            });
            check(previewCache.GetSnapshot().RejectedOversizeCount == 65,
                $"S5 WorkshopPreviewCache: atomic RejectedOversizeCount exact under concurrency ({previewCache.GetSnapshot().RejectedOversizeCount} == 65)");

            // SetDetailHero within remaining byte budget (2850 + 500 <= 4096) must NOT falsely evict any card at MaxStaticEntries!
            var hero = new StubPreviewResource(777);
            previewCache.SetDetailHero(777, hero, 500);
            var heroSnap = previewCache.GetSnapshot();
            check(heroSnap.StaticEntryCount == 3 && heroSnap.DetailHeroBytes == 500 && heroSnap.TotalBytes == 3350,
                "S5 WorkshopPreviewCache: SetDetailHero within byte budget does not off-by-one evict static cards");
            previewCache.ClearDetailHero();

            // LowMemory mode drops GIFs and retains exact MaxStaticEntries (1) instead of off-by-one evicting down to 0
            previewCache.SetPinned(1, false);
            previewCache.SetLowMemory(true);
            var lowSnap = previewCache.GetSnapshot();
            check(lowSnap.LowMemory && lowSnap.TotalBytes <= 2048 && lowSnap.StaticEntryCount == 1 && lowSnap.ActiveGifCount == 0,
                "S5 WorkshopPreviewCache: SetLowMemory enforces reduced byte/entry/GIF budgets without off-by-one over-eviction");
        }
        check(pressureLedger.TrackedBytes == 0 && pressureAdded == pressureRemoved && pressureAdded > 0,
            "S5 WorkshopPreviewCache: Dispose zeroes native GC memory pressure ledger cleanly");

        // 2D. WorkshopThumbnailDiskCache: valid image storage, version replacement, invalid header rejection
        string diskCacheDir = Path.Combine(root, "thumb-disk-cache");
        byte[] validPngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 1, 2, 3, 4];
        using (var diskCache = new WorkshopThumbnailDiskCache(diskCacheDir, lowMemory: false))
        {
            check(!diskCache.TryPut(1001, 100, 256, [0x00, 0x01, 0x02, 0x03]),
                "S5 DiskCache: rejects non-image payload bytes");
            check(diskCache.TryPut(1001, 100, 256, validPngHeader)
                && diskCache.TryGet(1001, 100, 256, out var got) && got is not null && got.SequenceEqual(validPngHeader),
                "S5 DiskCache: stores and reads verified PNG bytes");
            // Newer UpdatedUnix evicts stale version for same workshopId + sizeTier
            check(diskCache.TryPut(1001, 200, 256, validPngHeader)
                && diskCache.EntryCount == 1
                && !diskCache.TryGet(1001, 100, 256, out _)
                && diskCache.TryGet(1001, 200, 256, out _),
                "S5 DiskCache: newer UpdatedUnix atomically invalidates stale version entry");
        }
    }

    // =========================================================================
    // 3. ScreenshotTitleCleaner & ScreenshotVisualScorer & OCR Normalization
    // =========================================================================

    private static void RunScreenshotCleanerAndVisualScorerChecks(Action<bool, string> check)
    {
        // 3A. Degenerate title cleaner inputs
        var emptyAnalysis = ScreenshotTitleCleaner.Analyze(null);
        var wsAnalysis = ScreenshotTitleCleaner.Analyze("   \r\n  ", isTruncated: true);
        check(emptyAnalysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle
            && emptyAnalysis.CleanedQuery.Length == 0
            && wsAnalysis.Suitability == ScreenshotCardSuitability.TruncatedOrIncomplete,
            "S5 TitleCleaner: null/whitespace/truncated inputs return safe empty suitability");

        // Pure boilerplate falls back to normalized text rather than crashing or returning null
        var boilerplateOnly = ScreenshotTitleCleaner.Analyze("【4K 60fps HDR】动态壁纸分享 Wallpaper Engine");
        check(boilerplateOnly.CleanedQuery.Length > 0
            && boilerplateOnly.ExtractedSpecs.Contains("4K")
            && boilerplateOnly.ExtractedSpecs.Contains("HDR"),
            "S5 TitleCleaner: pure boilerplate preserves specs and never returns empty crash state");

        // Wrapped CJK OCR lines + play count/duration/UP metadata filtering + OCR bracket/Celsius/Yi-dash repair
        string noisyOcr = "(PROJECT NEONI 芙莉 莲 星空 一 22 33 | 【4 ℃ 动态壁\n纸分享 60fps\n12.3万\n03:45\nUP 每日动态壁纸 2026-05-01";
        string normOcr = ScreenshotTitleCleaner.NormalizeOcrText(noisyOcr);
        check(normOcr.Contains("【PROJECT NEON】", StringComparison.Ordinal)
            && normOcr.Contains("芙莉莲", StringComparison.Ordinal)
            && normOcr.Contains("-- 22", StringComparison.Ordinal)
            && normOcr.Contains("【4K】", StringComparison.Ordinal)
            && !normOcr.Contains("12.3万", StringComparison.Ordinal)
            && !normOcr.Contains("03:45", StringComparison.Ordinal)
            && !normOcr.Contains("每日动态壁纸", StringComparison.Ordinal),
            $"S5 OCR normalization: repairs broken brackets/4℃/一-dash, joins wrapped CJK, strips play-count/duration/UP ({normOcr})");

        // Mixed CN/EN title cleaning + Bilibili noise blocking + explicit labeled Workshop ID
        var mixed = ScreenshotTitleCleaner.Analyze(
            "【4K 120帧】原神 雷电将军 Raiden Shogun | BV1xx411c7mD UID:987654321 工坊ID: 3262683806 https://www.bilibili.com/video/BV1xx411c7mD");
        check(mixed.IdSource == ScreenshotIdSourceKind.ExplicitLabeledId
            && mixed.DetectedWorkshopIds.SequenceEqual([3262683806UL])
            && mixed.Suitability == ScreenshotCardSuitability.ExactWorkshopId
            && mixed.CleanedQuery.Contains("原神", StringComparison.Ordinal)
            && mixed.CleanedQuery.Contains("Raiden Shogun", StringComparison.Ordinal),
            "S5 TitleCleaner: extracts explicit Workshop ID while ignoring BV/UID/Bilibili URLs and keeping CN/EN title");

        // Showcase / collection / tutorial detection
        var showcase = ScreenshotTitleCleaner.Analyze("Top 10 超清动态壁纸合集 第3期 附带提示词");
        check(showcase.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection,
            "S5 TitleCleaner: flags Top-N/collection/prompt-showcase titles for manual review");

        // 3B. ScreenshotVisualScorer degenerate inputs (0x0, 1x1, 11x11, short buffer)
        check(ScreenshotVisualScorer.CreateProfile([], 0, 0) is null
            && ScreenshotVisualScorer.CreateProfile(new byte[4], 1, 1) is null
            && ScreenshotVisualScorer.CreateProfile(new byte[11 * 11 * 4], 11, 11) is null
            && ScreenshotVisualScorer.CreateProfile(new byte[16 * 16 * 2], 16, 16) is null,
            "S5 VisualScorer: safely rejects 0x0, 1x1, sub-12px, and truncated BGRA buffers");

        // Letterbox trimming + discrimination: 16:9 rich artwork vs letterboxed 4:3 version vs unrelated artwork
        byte[] art16x9 = BuildRichPatternBgra(64, 36, seed: 1);
        byte[] artLetterboxed4x3 = EmbedWithBlackLetterbox(art16x9, 64, 36, totalHeight: 48); // 6px black bars top & bottom
        byte[] unrelated16x9 = BuildRichPatternBgra(64, 36, seed: 2);

        var profOrig = ScreenshotVisualScorer.CreateProfile(art16x9, 64, 36);
        var profLetterbox = ScreenshotVisualScorer.CreateProfile(artLetterboxed4x3, 64, 48);
        var profUnrelated = ScreenshotVisualScorer.CreateProfile(unrelated16x9, 64, 36);
        check(profOrig is not null && profLetterbox is not null && profUnrelated is not null,
            "S5 VisualScorer: creates valid profiles for 16:9, letterboxed 4:3, and distinct scenes");

        double aspectErr = Math.Abs(profLetterbox!.ContentAspect - (64.0 / 36.0));
        var sameMetrics = ScreenshotVisualScorer.CompareCovers(profOrig!, profLetterbox);
        var diffMetrics = ScreenshotVisualScorer.CompareCovers(profOrig!, profUnrelated!);
        check(aspectErr < 0.12
            && sameMetrics.Score >= 0.85f
            && diffMetrics.Score < 0.55f
            && sameMetrics.Score - diffMetrics.Score >= 0.35f,
            $"S5 VisualScorer: letterbox trim recovers 16:9 aspect (err={aspectErr:F3}) and strongly separates match ({sameMetrics.Score:F2}) from unrelated ({diffMetrics.Score:F2})");

        // RankCandidates promotes clear visual+title winner to High while keeping title-conflicted bare ID in Review
        var itemGood = new WorkshopRemoteItem(100, "芙莉莲 星空", "", 0, 0, 0, 1024, 0, 0, 0f, 5000, 0, [], "", WallpaperContentRating.Everyone, "Scene", null, null, false, false);
        var itemBad = new WorkshopRemoteItem(200, "赛博朋克 街道", "", 0, 0, 0, 1024, 0, 0, 0f, 50000, 0, [], "", WallpaperContentRating.Everyone, "Scene", null, null, false, false);
        var cleanedFrieren = ScreenshotTitleCleaner.Analyze("【4K】芙莉莲 星空 动态壁纸");
        var outcome = ScreenshotVisualScorer.RankCandidates(
            cleanedFrieren,
            profOrig,
            [itemBad, itemGood],
            new Dictionary<ulong, CoverVisualProfile?> { [100] = profLetterbox, [200] = profUnrelated });
        check(outcome.RecommendedCandidateId == 100
            && outcome.TopConfidence == ScreenshotMatchConfidence.High
            && outcome.Candidates[0].Item.Id == 100,
            "S5 VisualScorer: RankCandidates ranks visually+title matching candidate #1 with High confidence over higher-sub mismatch");
    }

    // =========================================================================
    // 4. SimilarWallpaperMatcher Perceptual Invariance & Edge Cases
    // =========================================================================

    private static void RunSimilarWallpaperInvarianceChecks(Action<bool, string> check)
    {
        byte[] base64x36 = BuildRichPatternBgra(64, 36, seed: 1);
        var sigBase = SimilarWallpaperMatcher.CreateSignature(base64x36, 64, 36, 16.0 / 9.0);
        check(sigBase is not null, "S5 SimilarMatcher: creates perceptual signature for textured 64x36 image");

        // 4A. Identical image -> Hamming distance 0, FullFrame match
        var sigSame = SimilarWallpaperMatcher.CreateSignature(base64x36, 64, 36, 16.0 / 9.0)!;
        int selfHamming = BitOperations.PopCount(sigBase!.Across ^ sigSame.Across)
            + BitOperations.PopCount(sigBase.Down ^ sigSame.Down);
        check(selfHamming == 0 && SimilarWallpaperMatcher.ClassifyMatch(sigBase, sigSame) == SimilarMatchKind.FullFrame,
            "S5 SimilarMatcher: identical image has Hamming distance 0 and classifies as FullFrame");

        // 4B. Brightness shift (+18% gain) & 2x downscale resize (32x18) -> still FullFrame match
        byte[] brighter = AdjustBrightnessBgra(base64x36, gain: 1.18f, bias: 10f);
        byte[] resized = Downscale2xBgra(base64x36, 64, 36);
        var sigBright = SimilarWallpaperMatcher.CreateSignature(brighter, 64, 36, 16.0 / 9.0);
        var sigResized = SimilarWallpaperMatcher.CreateSignature(resized, 32, 18, 16.0 / 9.0);
        check(sigBright is not null && SimilarWallpaperMatcher.ClassifyMatch(sigBase, sigBright) == SimilarMatchKind.FullFrame
            && sigResized is not null && SimilarWallpaperMatcher.ClassifyMatch(sigBase, sigResized) == SimilarMatchKind.FullFrame,
            "S5 SimilarMatcher: invariant to brightness shift and 2x resolution resize");

        // 4C. Distinct pattern & inverted colors -> rejected (None)
        byte[] distinct = BuildRichPatternBgra(64, 36, seed: 2);
        byte[] inverted = InvertBgra(base64x36);
        var sigDistinct = SimilarWallpaperMatcher.CreateSignature(distinct, 64, 36, 16.0 / 9.0)!;
        var sigInverted = SimilarWallpaperMatcher.CreateSignature(inverted, 64, 36, 16.0 / 9.0)!;
        int invertedHamming = BitOperations.PopCount(sigBase.Across ^ sigInverted.Across)
            + BitOperations.PopCount(sigBase.Down ^ sigInverted.Down);
        check(!SimilarWallpaperMatcher.IsSimilar(sigBase, sigDistinct)
            && !SimilarWallpaperMatcher.IsSimilar(sigBase, sigInverted)
            && invertedHamming >= 80,
            $"S5 SimilarMatcher: rejects distinct pattern and inverted image (inverted hamming={invertedHamming})");

        // 4D. Center 1:1 square crop (36x36) from 16:9 master (aspectRatio=1.78 > 1.38) -> Tier 2 CroppedOrFramed match
        byte[] cropSquare = CropCenterBgra(base64x36, 64, 36, cropW: 36, cropH: 36);
        var sigSquare = SimilarWallpaperMatcher.CreateSignature(cropSquare, 36, 36, 1.0);
        var squareKind = sigSquare is not null ? SimilarWallpaperMatcher.ClassifyMatch(sigBase, sigSquare) : SimilarMatchKind.None;
        check(sigSquare is not null && squareKind == SimilarMatchKind.CroppedOrFramed,
            $"S5 SimilarMatcher: detects 1:1 center crop from 16:9 master as CroppedOrFramed (got {squareKind})");

        // 4:3 center crop (aspectRatio=1.33 <= 1.38) -> recognized as similar (FullFrame or CroppedOrFramed)
        byte[] crop4x3 = CropCenterBgra(base64x36, 64, 36, cropW: 48, cropH: 36);
        var sigCrop = SimilarWallpaperMatcher.CreateSignature(crop4x3, 48, 36, 4.0 / 3.0);
        check(sigCrop is not null && SimilarWallpaperMatcher.IsSimilar(sigBase, sigCrop),
            "S5 SimilarMatcher: recognizes 4:3 center crop from 16:9 master as similar");

        // 4E. Degenerate inputs: solid-color flat image, fully transparent, tiny (<9px), bad aspects, mismatched buffer length
        byte[] solidFlat = BuildSolidBgra(32, 32, b: 120, g: 120, r: 120, a: 255);
        byte[] transparent = BuildSolidBgra(32, 32, b: 200, g: 100, r: 50, a: 0);
        check(SimilarWallpaperMatcher.CreateSignature(solidFlat, 32, 32, 1.0) is null
            && SimilarWallpaperMatcher.CreateSignature(transparent, 32, 32, 1.0) is null
            && SimilarWallpaperMatcher.CreateSignature(new byte[4], 1, 1, 1.0) is null
            && SimilarWallpaperMatcher.CreateSignature(new byte[8 * 8 * 4], 8, 8, 1.0) is null
            && SimilarWallpaperMatcher.CreateSignature(base64x36, 64, 36, 0.0) is null
            && SimilarWallpaperMatcher.CreateSignature(base64x36, 64, 36, -1.5) is null
            && SimilarWallpaperMatcher.CreateSignature(base64x36, 64, 36, double.NaN) is null
            && SimilarWallpaperMatcher.CreateSignature(base64x36, 64, 36, double.PositiveInfinity) is null
            && SimilarWallpaperMatcher.CreateSignature(new byte[100], 64, 36, 16.0 / 9.0) is null,
            "S5 SimilarMatcher: rejects flat solid-color, transparent, sub-9px, NaN/Inf/non-positive aspect, and short buffers");
    }

    // =========================================================================
    // 5. WallpaperHdExporter, WallpaperFramingMath & ThemeCropMath
    // =========================================================================

    private static void RunExporterFramingAndCropMathChecks(Action<bool, string> check)
    {
        // 5A. WallpaperHdExporter.ComputeOutputDimensions: extreme ratios & int-overflow regression
        var zeroSrc = WallpaperHdExporter.ComputeOutputDimensions(0, 0, ExportResolutionPreset.Fhd1080p);
        var negSrc = WallpaperHdExporter.ComputeOutputDimensions(-100, -200, ExportResolutionPreset.Custom, customW: 800, customH: 600);
        check(zeroSrc == (1920, 1080) && negSrc == (800, 600),
            "S5 HdExporter: non-positive source dimensions fall back safely to render viewport dimensions");

        // Regression test for Bug 4: srcW=1, srcH=1_000_000 with customW=16384 previously overflowed int to int.MinValue -> 1!
        var extremeTall = WallpaperHdExporter.ComputeOutputDimensions(
            srcW: 1, srcH: 1_000_000, ExportResolutionPreset.Custom, customW: 16384, customH: 0, allowUpscale: true);
        var extremeWide = WallpaperHdExporter.ComputeOutputDimensions(
            srcW: 1_000_000, srcH: 1, ExportResolutionPreset.Custom, customW: 0, customH: 16384, allowUpscale: true);
        check(extremeTall.Width >= 1 && extremeTall.Height == WallpaperHdExporter.MaxCustomDimension
            && extremeWide.Width == WallpaperHdExporter.MaxCustomDimension && extremeWide.Height >= 1,
            $"S5 HdExporter: extreme 1:1,000,000 custom aspect clamps cleanly to MaxCustomDimension without int overflow (tall={extremeTall}, wide={extremeWide})");

        // Width-only and height-only custom scaling preserve exact aspect ratio
        var widthOnly = WallpaperHdExporter.ComputeOutputDimensions(3840, 2160, ExportResolutionPreset.Custom, customW: 1280, customH: 0);
        var heightOnly = WallpaperHdExporter.ComputeOutputDimensions(3840, 2160, ExportResolutionPreset.Custom, customW: 0, customH: 720);
        check(widthOnly == (1280, 720) && heightOnly == (1280, 720),
            "S5 HdExporter: single-axis Custom dimensions preserve exact 16:9 pixels");

        // 5B. WallpaperFramingMath: NaN/Infinity sanitization, zero/extreme aspects, all 5 SmartFit modes
        var mon = MonitorGeometry.Default16x10; // 2560x1600 with 48px bottom taskbar
        var nanState = new WallpaperFramingState(
            (WallpaperAlignmentMode)999,
            double.NaN,
            double.PositiveInfinity,
            double.NegativeInfinity,
            double.NaN).Clamped();
        check(nanState.Alignment == WallpaperAlignmentMode.Cover
            && nanState.AlignmentPosition == 50.0
            && nanState.AlignmentX == 50.0
            && nanState.AlignmentY == 50.0
            && nanState.AlignmentZoom == 100.0,
            "S5 FramingMath: Clamped() sanitizes invalid enum & NaN/Infinity fields cleanly");

        foreach (double badAspect in new[] { 0.0, -2.0, double.NaN, double.PositiveInfinity, 0.01, 100.0 })
        {
            var layout = WallpaperFramingMath.ComputeLayout(mon, badAspect, WallpaperFramingState.Default);
            check(double.IsFinite(layout.ImageRect.Left) && double.IsFinite(layout.ImageRect.Top)
                && double.IsFinite(layout.ImageRect.Width) && layout.ImageRect.Width > 0
                && double.IsFinite(layout.ImageRect.Height) && layout.ImageRect.Height > 0
                && !layout.HasMonitorBlackGaps,
                $"S5 FramingMath: degenerate aspect ({badAspect}) produces finite gap-free layout");
        }

        // Extreme portrait (1:4 = 0.25) exceeds MaxZoom=200% -> must fall back cleanly to Cover with ClampedByMaxZoom=true & 0 gaps
        var extremePortraitFit = WallpaperFramingMath.ComputeFillCenter(mon, wallpaperAspect: 0.25);
        check(extremePortraitFit.ClampedByMaxZoom
            && extremePortraitFit.State.Alignment == WallpaperAlignmentMode.Cover
            && !extremePortraitFit.Layout.HasMonitorBlackGaps,
            "S5 FramingMath: extreme portrait aspect falls back to gap-free Cover mode when minCover > 200%");

        // All 5 SmartFit modes on a 16:9 wallpaper over 16:10 monitor with bottom taskbar -> zero work-area gaps
        var sampleFace = new DetectedFace(CenterX: 0.44f, CenterY: 0.26f, Width: 0.18f, Height: 0.22f, Confidence: 0.92f, EyeY: 0.23f);
        foreach (SmartFitMode mode in Enum.GetValues<SmartFitMode>())
        {
            var fit = WallpaperFramingMath.ComputeSmartFit(mode, mon, 16.0 / 9.0, [sampleFace]);
            check(!fit.Layout.HasWorkAreaBlackGaps
                && fit.State.AlignmentZoom >= WallpaperFramingMath.MinZoom
                && fit.State.AlignmentZoom <= WallpaperFramingMath.MaxZoom,
                $"S5 FramingMath: SmartFit.{mode} yields zero work-area gaps and clamped zoom ({fit.State.AlignmentZoom:F1}%)");
        }

        // ApplyMagneticSnap tolerates NaN threshold without NaN propagation
        var snapNan = WallpaperFramingMath.ApplyMagneticSnap(mon, 16.0 / 9.0,
            new WallpaperFramingState(WallpaperAlignmentMode.Free, 50, 50.2, 50.2, 120),
            thresholdFraction: double.NaN);
        check(!snapNan.HasSnap && double.IsFinite(snapNan.State.AlignmentX) && double.IsFinite(snapNan.State.AlignmentY),
            "S5 FramingMath: ApplyMagneticSnap handles NaN threshold without corrupting coordinates");

        // 5C. ThemeCropMath: framing <-> rect round-trip & extreme/NaN bounds
        var origFraming = new CropFraming(FocusX: 30, FocusY: 70, Zoom: 160);
        var rect = ThemeCropMath.FromFraming(origFraming, imageAspect: 16.0 / 9.0, targetAspect: 1.0);
        var roundTrip = ThemeCropMath.ToFraming(rect, imageAspect: 16.0 / 9.0, targetAspect: 1.0);
        double pxAspect = ThemeCropMath.PixelAspect(rect, 16.0 / 9.0);
        check(roundTrip == origFraming
            && rect.X >= 0 && rect.Y >= 0 && rect.Right <= 1.000001 && rect.Bottom <= 1.000001
            && Math.Abs(pxAspect - 1.0) < 1e-6,
            "S5 ThemeCropMath: FromFraming <-> ToFraming round-trip is exact and preserves target pixel aspect");

        var clampedNanCrop = ThemeCropMath.Constrain(new CropRect(double.NaN, double.PositiveInfinity, -5, double.NaN), 0, -1);
        var spannedNanCrop = ThemeCropMath.Span(double.NaN, -10, 50, double.PositiveInfinity, 16.0 / 9.0, 21.0 / 9.0);
        var scaledNanCrop = ThemeCropMath.ScaleAround(rect, double.NaN, double.NegativeInfinity, 99, 16.0 / 9.0, 1.0);
        check(IsValidUnitCrop(clampedNanCrop) && IsValidUnitCrop(spannedNanCrop) && IsValidUnitCrop(scaledNanCrop),
            "S5 ThemeCropMath: Constrain/Span/ScaleAround keep degenerate NaN/Inf rects strictly inside [0,1]x[0,1]");
    }

    // =========================================================================
    // 6. OOBE / Steam Registry Fallback & VDF Discovery
    // =========================================================================

    private static void RunSteamOobeRegistryFallbackChecks(string root, Action<bool, string> check)
    {
        string hkcuDir = Path.Combine(root, "SteamHkcu");
        string wow64Dir = Path.Combine(root, "SteamWow64");
        string hklmDir = Path.Combine(root, "SteamHklm");
        string progFilesDir = Path.Combine(root, "ProgramFilesX86");
        string defaultSteamDir = Path.Combine(progFilesDir, "Steam");
        string customDir = Path.Combine(root, "PortableSteam");
        string staleDir = Path.Combine(root, "DeletedOldDriveSteam"); // intentionally does NOT exist

        Directory.CreateDirectory(Path.Combine(hkcuDir, "steamapps"));
        Directory.CreateDirectory(Path.Combine(wow64Dir, "steamapps"));
        Directory.CreateDirectory(Path.Combine(hklmDir, "steamapps"));
        Directory.CreateDirectory(Path.Combine(defaultSteamDir, "steamapps"));
        Directory.CreateDirectory(Path.Combine(customDir, "steamapps"));
        File.WriteAllBytes(Path.Combine(customDir, "steam.exe"), []);

        // 1. HKCU wins when live on disk
        check(SteamLibraryService.ResolveSteamPathCore(() => hkcuDir, () => wow64Dir, () => hklmDir, progFilesDir, [customDir]) == hkcuDir,
            "S5 OOBE Steam: live HKCU SteamPath takes highest priority");

        // 2. Stale (missing-on-disk) HKCU falls through to live WOW6432Node!
        check(SteamLibraryService.ResolveSteamPathCore(() => staleDir, () => wow64Dir, () => hklmDir, progFilesDir, [customDir]) == wow64Dir,
            "S5 OOBE Steam: stale HKCU falls through cleanly to live WOW6432Node InstallPath");

        // 3. Missing HKCU + missing WOW6432Node -> falls through to native HKLM
        check(SteamLibraryService.ResolveSteamPathCore(() => null, () => null, () => hklmDir, progFilesDir, [customDir]) == hklmDir,
            "S5 OOBE Steam: empty HKCU/WOW6432Node falls back to native HKLM InstallPath");

        // 4. All registry empty -> falls back to ProgramFilesX86\Steam
        check(SteamLibraryService.ResolveSteamPathCore(() => null, () => null, () => null, progFilesDir, [customDir]) == defaultSteamDir,
            "S5 OOBE Steam: empty registry falls back to Program Files (x86)\\Steam");

        // 5. Registry & ProgramFiles empty -> falls back to custom portable Steam folder
        check(SteamLibraryService.ResolveSteamPathCore(() => null, () => null, () => null, Path.Combine(root, "NoProgFiles"), [customDir]) == customDir,
            "S5 OOBE Steam: falls back to user-configured portable custom Steam path");

        // 6. All sources missing -> returns null cleanly
        check(SteamLibraryService.ResolveSteamPathCore(() => null, () => null, () => null, Path.Combine(root, "NoProgFiles"), []) is null,
            "S5 OOBE Steam: returns null cleanly when no Steam installation exists");

        // 7. VDF parser extracts escaped paths and ignores unrelated keys containing "path" in value
        const string sampleVdf = """
        "libraryfolders"
        {
            "0"
            {
                "path"		"C:\\Program Files (x86)\\Steam"
                "label"		"main_path_drive"
            }
            "1"
            {
                "path"		"D:\\SteamLibrary"
                "contentid"	"pathfinder_01"
            }
            "2"
            {
                "path"		"E:\\Games\\Steam"
            }
        }
        """;
        var vdfPaths = SteamLibraryService.ParseLibraryFoldersVdf(sampleVdf);
        check(vdfPaths.SequenceEqual([@"C:\Program Files (x86)\Steam", @"D:\SteamLibrary", @"E:\Games\Steam"]),
            $"S5 OOBE Steam VDF: parses escaped paths and ignores non-path keys (got {vdfPaths.Count})");

        check(SteamLibraryService.ParseLibraryFoldersVdf("").Count == 0
            && SteamLibraryService.ParseLibraryFoldersVdf("\"path\" \"unterminated").Count == 0,
            "S5 OOBE Steam VDF: handles empty & malformed VDF lines without throwing");
    }

    // =========================================================================
    // Helper Builders & Test Doubles
    // =========================================================================

    private sealed class FakeTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StubPreviewResource(int id) : IDisposable
    {
        public int Id { get; } = id;
        public bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }

    private static bool IsValidUnitCrop(CropRect r) =>
        double.IsFinite(r.X) && double.IsFinite(r.Y) && double.IsFinite(r.Width) && double.IsFinite(r.Height)
        && r.Width > 0 && r.Height > 0
        && r.X >= -1e-9 && r.Y >= -1e-9
        && r.Right <= 1.0 + 1e-6 && r.Bottom <= 1.0 + 1e-6;

    private static void WritePkg(string path, string magic, IReadOnlyList<(string EntryPath, byte[] Data)> entries)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);
        byte[] magicBytes = Encoding.ASCII.GetBytes(magic);
        bw.Write(magicBytes.Length);
        bw.Write(magicBytes);
        bw.Write(entries.Count);
        int offset = 0;
        foreach (var (entryPath, data) in entries)
        {
            byte[] p = Encoding.UTF8.GetBytes(entryPath);
            bw.Write(p.Length);
            bw.Write(p);
            bw.Write(offset);
            bw.Write(data.Length);
            offset += data.Length;
        }
        foreach (var (_, data) in entries)
            bw.Write(data);
    }

    private static byte[] BuildSingleMipTex(int texbVersion, TexPixelFormat format, int w, int h, byte[] payload)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII);
        WriteNullAscii(bw, "TEXV0005");
        WriteNullAscii(bw, "TEXI0001");
        bw.Write((int)format);
        bw.Write(0u);
        bw.Write(w);
        bw.Write(h);
        bw.Write(w);
        bw.Write(h);
        bw.Write(0u);
        WriteNullAscii(bw, $"TEXB000{texbVersion}");
        bw.Write(1); // imageCount
        if (texbVersion >= 3) bw.Write(-1);
        if (texbVersion >= 4) bw.Write(0);
        bw.Write(1); // mipmapCount
        bw.Write(w);
        bw.Write(h);
        if (texbVersion >= 2)
        {
            bw.Write(0);
            bw.Write(payload.Length);
        }
        bw.Write(payload.Length);
        bw.Write(payload);
        return ms.ToArray();
    }

    private static byte[] BuildMultiMipTexV2(TexPixelFormat format, IReadOnlyList<(int W, int H, byte[] Payload)> mips)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII);
        WriteNullAscii(bw, "TEXV0005");
        WriteNullAscii(bw, "TEXI0001");
        bw.Write((int)format);
        bw.Write(0u);
        bw.Write(mips[0].W);
        bw.Write(mips[0].H);
        bw.Write(mips[0].W);
        bw.Write(mips[0].H);
        bw.Write(0u);
        WriteNullAscii(bw, "TEXB0002");
        bw.Write(1);
        bw.Write(mips.Count);
        foreach (var (w, h, payload) in mips)
        {
            bw.Write(w);
            bw.Write(h);
            bw.Write(0); // not lz4
            bw.Write(payload.Length);
            bw.Write(payload.Length);
            bw.Write(payload);
        }
        return ms.ToArray();
    }

    private static byte[] BuildRawTexB1WithMipHeader(int mipW, int mipH, int byteCount, byte[] trailingBytes)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII);
        WriteNullAscii(bw, "TEXV0005");
        WriteNullAscii(bw, "TEXI0001");
        bw.Write((int)TexPixelFormat.Rgba8888);
        bw.Write(0u);
        bw.Write(4);
        bw.Write(4);
        bw.Write(4);
        bw.Write(4);
        bw.Write(0u);
        WriteNullAscii(bw, "TEXB0001");
        bw.Write(1); // imageCount
        bw.Write(1); // mipmapCount
        bw.Write(mipW);
        bw.Write(mipH);
        bw.Write(byteCount);
        bw.Write(trailingBytes);
        return ms.ToArray();
    }

    private static void WriteNullAscii(BinaryWriter bw, string s)
    {
        bw.Write(Encoding.ASCII.GetBytes(s));
        bw.Write((byte)0);
    }

    private static byte[] BuildSolidRgba(int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] buf = new byte[w * h * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = r; buf[i + 1] = g; buf[i + 2] = b; buf[i + 3] = a;
        }
        return buf;
    }

    private static byte[] BuildSolidBgra(int w, int h, byte b, byte g, byte r, byte a)
    {
        byte[] buf = new byte[w * h * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = b; buf[i + 1] = g; buf[i + 2] = r; buf[i + 3] = a;
        }
        return buf;
    }

    private static byte[] BuildRichPatternBgra(int w, int h, int seed)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)Math.Max(1, h - 1);
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)Math.Max(1, w - 1);
                float r, g, b;
                if (seed == 1)
                {
                    // Asymmetric mountain/sun/lake composition with rich spatial gradients + chroma separation
                    float sunDist = MathF.Sqrt((nx - 0.72f) * (nx - 0.72f) + (ny - 0.25f) * (ny - 0.25f));
                    float ridge = 0.55f + 0.14f * MathF.Sin(nx * 9.5f) + 0.08f * MathF.Cos(nx * 19f);
                    if (sunDist < 0.16f)
                    {
                        r = 250f; g = 215f; b = 95f;
                    }
                    else if (ny < ridge)
                    {
                        r = 40f + 140f * nx;
                        g = 90f + 110f * (1f - ny);
                        b = 180f + 65f * (1f - nx);
                    }
                    else
                    {
                        float wave = 0.5f + 0.5f * MathF.Sin(nx * 22f + ny * 18f);
                        r = 25f + 65f * wave;
                        g = 55f + 95f * (1f - ny) + 30f * wave;
                        b = 45f + 85f * nx;
                    }
                }
                else
                {
                    // Distinct high-contrast crimson/purple diagonal lattice composition
                    bool checker = (((int)(nx * 6f) + (int)(ny * 4f)) & 1) == 0;
                    float diag = MathF.Sin((nx - ny) * 14f) * 0.5f + 0.5f;
                    r = checker ? (185f + 60f * diag) : (30f + 40f * ny);
                    g = checker ? (35f + 30f * nx) : (160f + 70f * (1f - diag));
                    b = checker ? (170f + 70f * (1f - ny)) : (45f + 60f * nx);
                }

                int o = (y * w + x) * 4;
                bgra[o] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
                bgra[o + 1] = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
                bgra[o + 2] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
                bgra[o + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte[] EmbedWithBlackLetterbox(byte[] src, int w, int srcH, int totalHeight)
    {
        byte[] dst = new byte[w * totalHeight * 4];
        for (int i = 3; i < dst.Length; i += 4) dst[i] = 255; // opaque black bars
        int padTop = (totalHeight - srcH) / 2;
        Buffer.BlockCopy(src, 0, dst, padTop * w * 4, src.Length);
        return dst;
    }

    private static byte[] AdjustBrightnessBgra(byte[] src, float gain, float bias)
    {
        byte[] dst = new byte[src.Length];
        for (int i = 0; i < src.Length; i += 4)
        {
            dst[i] = (byte)Math.Clamp((int)MathF.Round(src[i] * gain + bias), 0, 255);
            dst[i + 1] = (byte)Math.Clamp((int)MathF.Round(src[i + 1] * gain + bias), 0, 255);
            dst[i + 2] = (byte)Math.Clamp((int)MathF.Round(src[i + 2] * gain + bias), 0, 255);
            dst[i + 3] = src[i + 3];
        }
        return dst;
    }

    private static byte[] Downscale2xBgra(byte[] src, int w, int h)
    {
        int nw = w / 2, nh = h / 2;
        byte[] dst = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
        {
            for (int x = 0; x < nw; x++)
            {
                int o00 = ((y * 2) * w + (x * 2)) * 4;
                int o10 = ((y * 2) * w + (x * 2 + 1)) * 4;
                int o01 = ((y * 2 + 1) * w + (x * 2)) * 4;
                int o11 = ((y * 2 + 1) * w + (x * 2 + 1)) * 4;
                int d = (y * nw + x) * 4;
                for (int c = 0; c < 4; c++)
                    dst[d + c] = (byte)((src[o00 + c] + src[o10 + c] + src[o01 + c] + src[o11 + c]) / 4);
            }
        }
        return dst;
    }

    private static byte[] InvertBgra(byte[] src)
    {
        byte[] dst = new byte[src.Length];
        for (int i = 0; i < src.Length; i += 4)
        {
            dst[i] = (byte)(255 - src[i]);
            dst[i + 1] = (byte)(255 - src[i + 1]);
            dst[i + 2] = (byte)(255 - src[i + 2]);
            dst[i + 3] = src[i + 3];
        }
        return dst;
    }

    private static byte[] CropCenterBgra(byte[] src, int srcW, int srcH, int cropW, int cropH)
    {
        int x0 = (srcW - cropW) / 2;
        int y0 = (srcH - cropH) / 2;
        byte[] dst = new byte[cropW * cropH * 4];
        for (int y = 0; y < cropH; y++)
            Buffer.BlockCopy(src, ((y0 + y) * srcW + x0) * 4, dst, y * cropW * 4, cropW * 4);
        return dst;
    }

    private static byte[] MutateBytes(byte[] template, Random rng, int mutations)
    {
        int len = rng.Next(1, template.Length + 1);
        byte[] copy = new byte[len];
        Buffer.BlockCopy(template, 0, copy, 0, len);
        for (int m = 0; m < mutations; m++)
            copy[rng.Next(len)] = (byte)rng.Next(256);
        return copy;
    }

    private static byte[] RandomBytes(Random rng, int length)
    {
        byte[] buf = new byte[length];
        rng.NextBytes(buf);
        return buf;
    }

    private static bool ThrowsInvalidData(Action action) => CheckTestHelpers.ThrowsInvalidData(action);
}
