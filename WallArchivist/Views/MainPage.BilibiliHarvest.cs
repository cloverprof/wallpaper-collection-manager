using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private BilibiliHarvestWindow? _bilibiliHarvestWindow;
    private bool _autoMinimizedMainForBilibili;

    internal void ShutdownBilibiliHarvestWindow()
    {
        _autoMinimizedMainForBilibili = false;
        if (_bilibiliHarvestWindow is { } win)
        {
            _bilibiliHarvestWindow = null;
            try { win.ForceClose(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
    }

    private void MinimizeMainWindowForBilibili()
    {
        if (App.Current.MainWindow.AppWindow.Presenter is OverlappedPresenter mainPresenter
            && mainPresenter.State != OverlappedPresenterState.Minimized)
        {
            mainPresenter.Minimize();
            _autoMinimizedMainForBilibili = true;
        }
    }

    private void RestoreMainWindowAfterBilibili()
    {
        if (!_autoMinimizedMainForBilibili) return;
        _autoMinimizedMainForBilibili = false;
        if (App.Current.MainWindow.AppWindow.Presenter is OverlappedPresenter mainPresenter
            && mainPresenter.State == OverlappedPresenterState.Minimized)
        {
            mainPresenter.Restore();
            WindowMaterialHelper.BringToFront(App.Current.MainWindow);
        }
    }

    private void BilibiliHarvestButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading) return;

        if (_bilibiliHarvestWindow is { } existing)
        {
            existing.ShowAndRefresh();
            MinimizeMainWindowForBilibili();
            return;
        }

        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        string? engineExecutable = wallpaperService?.GetWallpaperEnginePath();

        var gateway = new BilibiliWorkshopGateway(engineExecutable, ViewModel);
        var options = new BilibiliHarvestWindowOptions
        {
            Gateway = gateway,
            GetRules = () => ViewModel.CurrentClassificationRules,
            CoverOcrAsync = ScreenshotOcrService.RecognizeTextFromImageAsync,
            DownloadPreviewBytesAsync = BilibiliWorkshopGateway.DownloadPreviewBytesStaticAsync,
            IsOwnedLocally = id => ViewModel.FindInstalledWallpaperByWorkshopId(id) is not null,
            OnSubscribedRefreshAsync = async ct =>
            {
                if (ViewModel.IsLoading) return;
                try
                {
                    await ViewModel.CheckNewSubscriptionsAsync();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Post-Bilibili-harvest refresh skipped: {ex.Message}");
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsLoaded) return;
                    UpdateUI();
                    ShowToastNotification(
                        UiText.Get("B 站收藏导入完成"),
                        UiText.Get("已触发 Steam 下载并刷新壁纸库。"));
                });
            },
            ShowToast = (title, body) => DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsLoaded) return;
                ShowToastNotification(title, body);
            })
        };

        var win = new BilibiliHarvestWindow(options);
        MemoryTrimHelper.RegisterWindowOpened();
        win.HiddenForReuse += RestoreMainWindowAfterBilibili;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_bilibiliHarvestWindow, win))
                _bilibiliHarvestWindow = null;
            RestoreMainWindowAfterBilibili();
            if (!win.IsHidden)
                MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        };
        _bilibiliHarvestWindow = win;
        win.Activate();
        MinimizeMainWindowForBilibili();
    }

    private sealed class BilibiliWorkshopGateway(
        string? engineExecutable,
        MainViewModel viewModel) : IWorkshopSearchGateway
    {
        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
            IReadOnlyList<string> queries,
            int maxPerQuery,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            IProgress<string>? progress,
            CancellationToken ct) =>
            WorkshopSubscriptions.BatchSearchGroupedAsync(
                engineExecutable, queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, ct);

        public Task<WorkshopSearchPage> SearchAsync(
            string query,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            uint page,
            CancellationToken ct) =>
            WorkshopSubscriptions.SearchWorkshopAsync(
                engineExecutable, query, sort, requiredTypeTag, ratingFilter, page, ct);

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
            IReadOnlyList<ulong> ids,
            bool expandCollections,
            IProgress<string>? progress,
            CancellationToken ct) =>
            WorkshopSubscriptions.QueryItemsByIdsAsync(
                engineExecutable, ids, expandCollections, progress, ct);

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            BilibiliImagePipeline.Shared.FetchSteamPreviewAsync(
                primaryUrl: previewUrl,
                originalPreviewUrl: null,
                priority: ImageFetchPriority.P3,
                profile: ImageRequestProfile.Card,
                ct: ct);

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            ScreenshotOcrService.DecodeImageBytesAsync(encodedBytes, ct);

        public Task<WorkshopSubscribeResult> SubscribeAsync(
            IReadOnlyList<ulong> ids,
            bool expandCollections,
            bool triggerDownload,
            IProgress<int>? progress,
            CancellationToken ct) =>
            WorkshopSubscriptions.SubscribeAsync(
                engineExecutable, ids, expandCollections, triggerDownload, progress, ct);

        public bool IsLocallyInstalled(ulong workshopId) =>
            viewModel.FindInstalledWallpaperByWorkshopId(workshopId) is not null;

        public string? GetCachedAuthorName(ulong ownerSteamId) =>
            viewModel.CachedWorkshopAuthorName(ownerSteamId);

        public static Task<byte[]?> DownloadPreviewBytesStaticAsync(string url, CancellationToken ct) =>
            BilibiliImagePipeline.Shared.FetchSteamPreviewAsync(
                primaryUrl: url,
                originalPreviewUrl: null,
                priority: ImageFetchPriority.P1,
                profile: ImageRequestProfile.Card,
                ct: ct);
    }
}
