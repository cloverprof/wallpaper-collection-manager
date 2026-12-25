using System.Runtime.InteropServices;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private SimilarWallpapersWindow? _similarWallpapersWindow;

    internal void ShutdownSimilarWallpapersWindow()
    {
        if (_similarWallpapersWindow is { } win)
        {
            _similarWallpapersWindow = null;
            try { win.Close(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
    }

    private async void SimilarWallpapers_Click(object sender, RoutedEventArgs e)
    {
        if (_similarWallpapersWindow is { } existing)
        {
            WindowMaterialHelper.BringToFront(existing);
            return;
        }

        if (_batchOperationRunning || ViewModel.IsLoading || XamlRoot is null) return;
        var scope = ViewModel.Wallpapers.ToArray();
        if (scope.Length < 2)
        {
            ShowToastNotification(UiText.Get("相似壁纸对比"), UiText.Get("当前筛选结果至少需要两张壁纸。"));
            return;
        }

        _batchOperationRunning = true;
        try
        {
            var ignored = SimilarIgnoreStore.Load(LocalDataPaths.ProfileDirectory);
            var result = await ShowBatchProgressAsync(UiText.Get("查找相似壁纸"), UiText.Format($"已检查 0 / {scope.Length:N0} 张"),
                (progress, cancellation) => SimilarWallpaperScanner.ScanAsync(scope,
                    new Progress<int>(done => progress.Report(UiText.Format($"已检查 {done:N0} / {scope.Length:N0} 张"))),
                    cancellation, ignored));
            if (result.Groups.Length == 0)
            {
                string extra = ignored.Count > 0 ? $"（{UiText.Format($"已忽略 {ignored.Count:N0} 对")}）" : "";
                ShowToastNotification(UiText.Get("相似壁纸对比"),
                    UiText.Format($"已比较 {result.Compared:N0} / {result.Total:N0} 张预览，未发现相似组。") + extra);
                return;
            }
            OpenSimilarWallpapersWindow(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("对比失败"), error.Message); }
        finally { _batchOperationRunning = false; }
    }

    private void OpenSimilarWallpapersWindow(SimilarWallpaperScan result)
    {
        if (_similarWallpapersWindow is { } existing)
        {
            WindowMaterialHelper.BringToFront(existing);
            return;
        }

        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        var refLookup = ViewModel.BuildWallpaperReferenceLookup();
        var classificationIndex = ViewModel.CurrentClassificationIndex;
        var previewDims = new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
        var fallbackSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var initialGroups = new List<SimilarGroupState<WallpaperInfo>>(result.Groups.Length);

        foreach (var group in result.Groups)
        {
            var members = new List<WallpaperInfo>(group.Members.Length);
            foreach (var member in group.Members)
            {
                var wp = member.Wallpaper;
                string key = WorkshopWallpaperReference.ForWallpaper(wp);
                if (member.PreviewWidth > 0 && member.PreviewHeight > 0)
                    previewDims[key] = (member.PreviewWidth, member.PreviewHeight);
                if (member.FolderBytes is { } fb && fb > 0)
                    fallbackSizes[key] = fb;
                members.Add(wp);
            }
            initialGroups.Add(new SimilarGroupState<WallpaperInfo>(members, group.MatchSummary));
        }

        var options = new SimilarWallpapersWindowOptions
        {
            InitialGroups = initialGroups,
            ComparedCount = result.Compared,
            TotalCount = result.Total,
            InitialIgnoredPairCount = result.IgnoredPairCount,
            ProfileDirectory = LocalDataPaths.ProfileDirectory,
            Monitors = ViewModel.Monitors.ToArray(),
            PreviewDimensionsByKey = previewDims,
            ResolveDiskBytes = wp =>
            {
                long known = ViewModel.DiskSizeOf(wp);
                if (known > 0) return known;
                string key = WorkshopWallpaperReference.ForWallpaper(wp);
                return fallbackSizes.TryGetValue(key, out long scanned) ? scanned : 0;
            },
            ResolveCategorySummary = wp =>
            {
                IEnumerable<string>? classified = null;
                if (classificationIndex is not null && !string.IsNullOrWhiteSpace(wp.ProjectJsonPath))
                {
                    classified = classificationIndex.GetTags(wp.ProjectJsonPath)
                        .Where(t => t.Key.Kind is FacetKind.Work or FacetKind.Character or FacetKind.Scenery)
                        .Select(t => t.Name);
                }
                return SimilarWallpaperCompareModel.BuildCategorySummary(classified, wp.Groups, wp.Category);
            },
            ResolveReferences = wp => ViewModels.MainViewModel.ReferencesForWallpaper(wp, refLookup),
            SwitchWallpaper = (path, monitorIndex) =>
            {
                if (wallpaperService is null || string.IsNullOrWhiteSpace(path)) return false;
                wallpaperService.SwitchWallpaper(path, monitorIndex);
                return true;
            },
            OpenWallpaperLocation = WallpaperItem.OpenWallpaperLocation,
            ShowToast = (title, message) => ShowToastNotification(title, message),
            UnsubscribeAsync = async (items, progress, cancellation) =>
            {
                var ids = items.Select(WorkshopSubscriptions.IdOf).Where(id => id != 0).Distinct().ToArray();
                string? engine = WallpaperEngineExecutable();
                return await WorkshopSubscriptions.UnsubscribeAsync(
                    engine,
                    ids,
                    new Progress<int>(count => progress?.Report(UiText.Format($"正在取消工坊订阅（{count:N0} / {ids.Length:N0}）…"))),
                    cancellation);
            },
            OnWallpapersRemoved = removed =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!CanTouchUi || App.Current.IsExiting) return;
                    if (ViewModel.RemoveWallpapers(removed) > 0)
                        UpdateUI();
                });
            }
        };

        var window = new SimilarWallpapersWindow(options);
        _similarWallpapersWindow = window;
        MemoryTrimHelper.RegisterWindowOpened();
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_similarWallpapersWindow, window))
                _similarWallpapersWindow = null;
            MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        };
        window.Activate();
    }
}
