using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H7WorkshopHangAndLiveBugChecks
{
    private sealed class FakeCardElement(int id)
    {
        public int Id { get; } = id;
        public int BoundIndex { get; set; } = -1;
        public int MeasureCount { get; set; }
    }

    /// <summary>
    /// Simulates WinUI 3 ItemsRepeater ViewManager + BrowserCardFactory pooling semantics
    /// under ElementRealizationOptions.None (O(1) reuse of held elements + recycle pool reuse).
    /// </summary>
    private sealed class FakeRepeaterViewManager(int poolCap = 24)
    {
        private readonly Dictionary<int, FakeCardElement> _heldByLayout = new();
        private readonly Stack<FakeCardElement> _recyclePool = new();
        private int _nextElementId;

        public int TotalAllocatedElements => _nextElementId;
        public int ActiveHeldCount => _heldByLayout.Count;
        public int PooledCount => _recyclePool.Count;
        public int GetFromFactoryCount { get; private set; }
        public int RecycleCallCount { get; private set; }
        public int RecycleBeforeAllocateCount { get; private set; }

        public FakeCardElement GetOrCreateNone(int index)
        {
            if (_heldByLayout.TryGetValue(index, out var existing))
                return existing;

            GetFromFactoryCount++;
            FakeCardElement elem;
            if (_recyclePool.Count > 0)
            {
                elem = _recyclePool.Pop();
                RecycleBeforeAllocateCount++;
            }
            else
            {
                elem = new FakeCardElement(++_nextElementId);
            }
            elem.BoundIndex = index;
            _heldByLayout[index] = elem;
            return elem;
        }

        public void RecycleElement(FakeCardElement elem)
        {
            RecycleCallCount++;
            if (elem.BoundIndex >= 0
                && _heldByLayout.TryGetValue(elem.BoundIndex, out var current)
                && ReferenceEquals(current, elem))
            {
                _heldByLayout.Remove(elem.BoundIndex);
            }
            elem.BoundIndex = -1;
            if (_recyclePool.Count < poolCap)
                _recyclePool.Push(elem);
        }

        public void SimulateItemsSourceReset()
        {
            foreach (var elem in _heldByLayout.Values)
            {
                elem.BoundIndex = -1;
                if (_recyclePool.Count < poolCap)
                    _recyclePool.Push(elem);
            }
            _heldByLayout.Clear();
        }
    }

    public static void Run(Action<bool, string> check)
    {
        RunP0FixedSquareGridRealizationStressChecks(check);
        RunP0LayoutAndCoverLoaderSourceGuards(check);
        RunP1BilibiliLightDrawerBleedGuards(check);
        RunP2EqualFormattedMetricTieSuppressionChecks(check);
        Console.WriteLine("H7 Workshop P0 hang/leak, Bilibili Light drawer bleed & equal-size tie checks passed.");
    }

    private static void RunP0FixedSquareGridRealizationStressChecks(Action<bool, string> check)
    {
        var window = new SquareGridRealizationWindow<FakeCardElement>();
        var vm = new FakeRepeaterViewManager(poolCap: 24);

        // 1. Initial 24-card viewport realization ([0..23]).
        window.Reconcile(
            hasRange: true,
            first: 0,
            last: 23,
            vm,
            static (m, i) => m.GetOrCreateNone(i),
            static (m, e) => m.RecycleElement(e),
            static (_, e) => e.MeasureCount++);

        check(window.First == 0
            && window.Realized.Count == 24
            && vm.TotalAllocatedElements == 24
            && vm.ActiveHeldCount == 24
            && vm.GetFromFactoryCount == 24
            && vm.RecycleCallCount == 0,
            "H7 P0 FixedSquareGridLayout: initial [0..23] realizes exactly 24 elements with 0 extra allocations");

        // 2. Stress 200 repeated MeasureOverride passes on the exact same viewport ([0..23]).
        // Before fix, ForceCreate allocated 200 * 24 = 4,800 leaked Border trees and froze the UI thread!
        int factoryBeforeSteady = vm.GetFromFactoryCount;
        int recycleBeforeSteady = vm.RecycleCallCount;
        var initialRefs = window.Realized.ToArray();

        for (int pass = 0; pass < 200; pass++)
        {
            window.Reconcile(
                hasRange: true,
                first: 0,
                last: 23,
                vm,
                static (m, i) => m.GetOrCreateNone(i),
                static (m, e) => m.RecycleElement(e),
                static (_, e) => e.MeasureCount++);
        }

        bool allSameInstances = window.Realized.Count == 24;
        for (int k = 0; k < 24 && allSameInstances; k++)
        {
            if (!ReferenceEquals(window.Realized[k], initialRefs[k]))
                allSameInstances = false;
        }

        check(allSameInstances
            && vm.TotalAllocatedElements == 24
            && vm.ActiveHeldCount == 24
            && vm.GetFromFactoryCount == factoryBeforeSteady
            && vm.RecycleCallCount == recycleBeforeSteady
            && initialRefs[0].MeasureCount == 201,
            "H7 P0 FixedSquareGridLayout: 200 repeated MeasureOverride passes perform 0 creations, 0 recycles, 0 leaks");

        // 3. Scroll down [0..23] -> [8..31]:
        //    - Exiting [0..7] recycled BEFORE entering [24..31] are acquired -> 0 new allocations!
        //    - Overlapping [8..23] keep exact same instances (zero cover reload flicker).
        var overlapRefs = initialRefs[8..24];
        int poolReusesBeforeScroll = vm.RecycleBeforeAllocateCount;
        window.Reconcile(
            hasRange: true,
            first: 8,
            last: 31,
            vm,
            static (m, i) => m.GetOrCreateNone(i),
            static (m, e) => m.RecycleElement(e),
            static (_, e) => e.MeasureCount++);

        bool overlapPreserved = window.First == 8 && window.Realized.Count == 24;
        for (int k = 0; k < 16 && overlapPreserved; k++)
        {
            if (!ReferenceEquals(window.Realized[k], overlapRefs[k]))
                overlapPreserved = false;
        }

        check(overlapPreserved
            && vm.TotalAllocatedElements == 24
            && vm.ActiveHeldCount == 24
            && vm.RecycleBeforeAllocateCount == poolReusesBeforeScroll + 8,
            "H7 P0 FixedSquareGridLayout: scrolling [0..23]->[8..31] recycles exiting row first, reuses 8 pooled cards, preserves 16 overlap cards");

        // 4. Rapid scroll sweep down and back up across 100 steps stays strictly capped at 24 allocated cards.
        for (int step = 0; step < 50; step++)
        {
            int start = (step % 5) * 8;
            window.Reconcile(
                hasRange: true,
                first: start,
                last: start + 23,
                vm,
                static (m, i) => m.GetOrCreateNone(i),
                static (m, e) => m.RecycleElement(e),
                static (_, e) => e.MeasureCount++);
        }
        check(vm.TotalAllocatedElements == 24 && vm.ActiveHeldCount == 24,
            "H7 P0 FixedSquareGridLayout: 50-step scroll sweep never exceeds 24 allocated or active containers");

        // 5. Collection Reset (OnItemsChangedCore) + re-measure reuses pooled containers cleanly.
        vm.SimulateItemsSourceReset();
        window.Reset();
        check(window.First == -1 && window.Realized.Count == 0 && vm.ActiveHeldCount == 0,
            "H7 P0 FixedSquareGridLayout: Reset clears realized window cleanly after ItemsSource reset");

        window.Reconcile(
            hasRange: true,
            first: 0,
            last: 23,
            vm,
            static (m, i) => m.GetOrCreateNone(i),
            static (m, e) => m.RecycleElement(e),
            static (_, e) => e.MeasureCount++);
        check(vm.TotalAllocatedElements == 24 && vm.ActiveHeldCount == 24,
            "H7 P0 FixedSquareGridLayout: post-Reset realization reuses all 24 pooled containers with 0 new allocations");

        // 6. Empty range / Uninitialize teardown recycles all realized elements.
        window.Reconcile(
            hasRange: false,
            first: -1,
            last: -1,
            vm,
            static (m, i) => m.GetOrCreateNone(i),
            static (m, e) => m.RecycleElement(e),
            static (_, e) => e.MeasureCount++);
        check(window.First == -1 && window.Realized.Count == 0 && vm.ActiveHeldCount == 0 && vm.PooledCount == 24,
            "H7 P0 FixedSquareGridLayout: empty range recycles all 24 containers back to pool");
    }

    private static void RunP0LayoutAndCoverLoaderSourceGuards(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string layoutPath = Path.Combine(repoRoot, "WallArchivist", "Controls", "FixedSquareGridLayout.cs");
        string coverLoaderPath = Path.Combine(repoRoot, "WallArchivist", "Views", "WorkshopBrowserWindow.CoverLoader.cs");

        string layoutSrc = File.ReadAllText(layoutPath);
        string coverLoaderSrc = File.ReadAllText(coverLoaderPath);

        // Ensure ForceCreate | SuppressAutoRecycle regression can never return in FixedSquareGridLayout.
        string layoutCodeOnly = StripComments(layoutSrc);
        check(!layoutCodeOnly.Contains("ElementRealizationOptions.ForceCreate", StringComparison.Ordinal)
            && !layoutCodeOnly.Contains("ElementRealizationOptions.SuppressAutoRecycle", StringComparison.Ordinal)
            && layoutCodeOnly.Contains("ElementRealizationOptions.None", StringComparison.Ordinal)
            && layoutCodeOnly.Contains("SquareGridRealizationWindow<UIElement>", StringComparison.Ordinal),
            "H7 P0 Guard: FixedSquareGridLayout uses ElementRealizationOptions.None + SquareGridRealizationWindow (zero ForceCreate/SuppressAutoRecycle)");

        // Ensure CoverLoader guards low-priority reschedule against hidden window too.
        check(coverLoaderSrc.Contains("rescheduled = !IsClosingOrHidden && DispatcherQueue.TryEnqueue(", StringComparison.Ordinal),
            "H7 P0 Guard: CoverLoader PumpPendingStaticSurfaceBindsOnUiThread stops rescheduling when window is closing or hidden");
    }

    private static void RunP1BilibiliLightDrawerBleedGuards(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string biliThemePath = Path.Combine(repoRoot, "WallArchivist", "Views", "BilibiliHarvestWindow.Theme.cs");
        string themeSrc = File.ReadAllText(biliThemePath);

        check(themeSrc.Contains("Math.Max((int)palette.Panel.A, 244)", StringComparison.Ordinal)
            && themeSrc.Contains("IsTranslucentOverlayBackdrop()", StringComparison.Ordinal)
            && themeSrc.Contains("IsDarkLowSurfaceLiveGlass() || IsTranslucentOverlayBackdrop()", StringComparison.Ordinal)
            && themeSrc.Contains("BodyGrid.Opacity = hideBodyForOverlay ? 0.0 : 1.0;", StringComparison.Ordinal)
            && !themeSrc.Contains("(byte)252", StringComparison.Ordinal),
            "H7 P1 Guard: BilibiliHarvestWindow Light overlay uses >=244 frosted fog and hides BodyGrid over translucent glass without dark opacity floors");
    }

    private static void RunP2EqualFormattedMetricTieSuppressionChecks(Action<bool, string> check)
    {
        // Real live-capture scenario (dark_05_similar_wallpapers.png):
        // 16,450,000 B => "15.7 MB", 16,490,000 B => "15.7 MB".
        const long sizeA = 16_450_000L;
        const long sizeB = 16_490_000L;
        const long sizeLarge = 41_943_040L; // 40.0 MB
        check(MetricFormat.Size(sizeA).FullText == "15.7 MB" && MetricFormat.Size(sizeB).FullText == "15.7 MB",
            "H7 P2 Precondition: 16,450,000 B and 16,490,000 B both format to '15.7 MB'");

        // 1. SimilarWallpaperCompareModel: suppress 最大/最小 & SizeDiff when displayed sizes tie,
        //    and suppress 较新 when displayed yyyy-MM-dd dates tie.
        uint sameDayMorning = 1791250000u;
        uint sameDayEvening = sameDayMorning + 600u; // 10 minutes later, same local calendar day
        bool sameLocalDay = SimilarWallpaperCompareModel.FormatModifiedDate(sameDayMorning)
            == SimilarWallpaperCompareModel.FormatModifiedDate(sameDayEvening);
        check(sameLocalDay, "H7 P2 Precondition: +10m timestamps format to same yyyy-MM-dd date");

        var equalDisplayedMembers = new[]
        {
            new SimilarMemberSnapshot(
                Key: "w:2632612726", WorkshopId: 2632612726, DisplayName: "芙洛伦 战损",
                WallpaperType: "video", Rating: ArchiveRating.Nsfw,
                PreviewWidth: 864, PreviewHeight: 864, DiskBytes: sizeB,
                LocalModifiedUnix: sameDayEvening, CategorySummary: "少前",
                References: [], IsFavorite: false, IsApproved: false,
                ProjectJsonPath: @"C:\ws\1\project.json", PreviewPath: @"C:\ws\1\preview.jpg"),
            new SimilarMemberSnapshot(
                Key: "w:2632614322", WorkshopId: 2632614322, DisplayName: "芙洛伦",
                WallpaperType: "video", Rating: ArchiveRating.Mild,
                PreviewWidth: 864, PreviewHeight: 864, DiskBytes: sizeA,
                LocalModifiedUnix: sameDayMorning, CategorySummary: "少前",
                References: [], IsFavorite: false, IsApproved: false,
                ProjectJsonPath: @"C:\ws\2\project.json", PreviewPath: @"C:\ws\2\preview.jpg")
        };

        var equalResult = SimilarWallpaperCompareModel.Analyze(equalDisplayedMembers);
        check(!equalResult.Diffs.SizeDiff
            && !equalResult.Members[0].IsLargestSize && !equalResult.Members[0].IsSmallestSize
            && !equalResult.Members[1].IsLargestSize && !equalResult.Members[1].IsSmallestSize
            && !equalResult.Diffs.ModifiedDiff
            && !equalResult.Members[0].IsNewestModified && !equalResult.Members[0].IsOldestModified
            && !equalResult.Members[1].IsNewestModified && !equalResult.Members[1].IsOldestModified
            && equalResult.Diffs.RatingDiff,
            "H7 P2 SimilarWallpaperCompareModel: suppresses false 最大/最小 and 较新 when displayed size ('15.7 MB') and date tie");

        // 2. 3-member group: two tied '15.7 MB' cards + one '40.0 MB' card -> both '15.7 MB' share IsSmallestSize.
        var threeWay = new[]
        {
            equalDisplayedMembers[0],
            equalDisplayedMembers[1],
            equalDisplayedMembers[0] with { Key = "w:3", WorkshopId = 3, DiskBytes = sizeLarge }
        };
        var threeWayResult = SimilarWallpaperCompareModel.Analyze(threeWay);
        check(threeWayResult.Diffs.SizeDiff
            && threeWayResult.Members[0].IsSmallestSize && !threeWayResult.Members[0].IsLargestSize
            && threeWayResult.Members[1].IsSmallestSize && !threeWayResult.Members[1].IsLargestSize
            && threeWayResult.Members[2].IsLargestSize && !threeWayResult.Members[2].IsSmallestSize,
            "H7 P2 SimilarWallpaperCompareModel: tied '15.7 MB' cards both share IsSmallestSize against '40.0 MB'");

        // 3. GroupMetricHighlights (BilibiliMetricHighlights.cs): suppress highlight when formatted sizes tie.
        var rankedA = MakeRanked(1001, sizeA);
        var rankedB = MakeRanked(1002, sizeB);
        var rankedLarge = MakeRanked(1003, sizeLarge);

        var biliTie = GroupMetricHighlights.Compute([rankedA, rankedB]);
        check(biliTie.SizeMode == SizeHighlightMode.None && biliTie.BestSizeIds.Count == 0,
            "H7 P2 GroupMetricHighlights: suppresses size highlight when min and max both format to '15.7 MB'");

        var biliThree = GroupMetricHighlights.Compute([rankedA, rankedB, rankedLarge]);
        check(biliThree.SizeMode == SizeHighlightMode.PreferSmallerLargeGap
            && biliThree.IsBestSize(1001) && biliThree.IsBestSize(1002) && !biliThree.IsBestSize(1003),
            "H7 P2 GroupMetricHighlights: both tied '15.7 MB' candidates share BestSize against '40.0 MB'");

        // 4. MetricComparisonGroup (MetricFormat.cs): suppress size highlight across all 3 policies on equal formatted size,
        //    and suppress approval highlight when rounded integer approval percentages tie (both '94%').
        var metricTieItems = new MetricComparisonItem[]
        {
            new("a", FileSizeBytes: (ulong)sizeA, VotesUp: 941, VotesDown: 59, HasVoteCounts: true),
            new("b", FileSizeBytes: (ulong)sizeB, VotesUp: 942, VotesDown: 58, HasVoteCounts: true)
        };
        foreach (var policy in new[] { SizeComparisonPolicy.PreferSmaller, SizeComparisonPolicy.PreferLarger, SizeComparisonPolicy.AdaptiveSmallGap })
        {
            var g = MetricComparisonGroup.Compute(metricTieItems, policy);
            check(g.SizeMode == SizeHighlightMode.None
                && g.BestSizeKeys.Count == 0
                && g.BestApprovalKeys.Count == 0,
                $"H7 P2 MetricComparisonGroup ({policy}): suppresses equal-formatted size ('15.7 MB') and approval ('94%') highlights");
        }

        var metricThree = MetricComparisonGroup.Compute(
        [
            new("a", FileSizeBytes: (ulong)sizeA),
            new("b", FileSizeBytes: (ulong)sizeB),
            new("c", FileSizeBytes: (ulong)sizeLarge)
        ], SizeComparisonPolicy.PreferSmaller);
        check(metricThree.BestSizeKeys.SetEquals(["a", "b"]),
            "H7 P2 MetricComparisonGroup: both tied '15.7 MB' items share BestSizeKeys against '40.0 MB'");
    }

    private static RankedCandidateResult MakeRanked(ulong id, long bytes) =>
        new(
            new WorkshopRemoteItem(
                id, $"Item {id}", "", 0, 0, 0, bytes, 10, 0, 0.9f, 500, 0,
                ["Scene", "3840 x 2160"], "", WallpaperContentRating.Everyone, "Scene", "3840 x 2160", null, false, false),
            0.9f, 0.9f, 0.9f, false, false, true, ScreenshotMatchConfidence.Review, "");

    private static string StripComments(string source)
    {
        var lines = source.Split('\n');
        var sb = new System.Text.StringBuilder(source.Length);
        foreach (string line in lines)
        {
            int idx = line.IndexOf("//", StringComparison.Ordinal);
            sb.AppendLine(idx >= 0 ? line[..idx] : line);
        }
        return sb.ToString();
    }
}
