using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Storage.Streams;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private static WorkshopPreviewPlaybackMode ToPlaybackMode(WorkshopPreviewMotionMode mode) => mode switch
    {
        WorkshopPreviewMotionMode.All => WorkshopPreviewPlaybackMode.All,
        WorkshopPreviewMotionMode.Off => WorkshopPreviewPlaybackMode.Off,
        _ => WorkshopPreviewPlaybackMode.HoverOnly
    };

    private sealed class BoundedPreviewEntry : IDisposable
    {
        public required BitmapImage Bitmap { get; init; }
        public required bool IsAnimatedGif { get; init; }
        public bool SourceIsGif { get; init; }
        public required long AccountedBytes { get; init; }
        private int _disposed;
        public InMemoryRandomAccessStream? BackingStream { get; private set; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0 || (IsAnimatedGif && BackingStream is null);

        public BoundedPreviewEntry(InMemoryRandomAccessStream? stream) => BackingStream = stream;

        public void SetPlaying(bool play)
        {
            if (!IsAnimatedGif) return;
            try
            {
                Bitmap.AutoPlay = play;
                if (play) Bitmap.Play();
                else Bitmap.Stop();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }

        public void StopAndDispose()
        {
            SetPlaying(false);
            Dispose();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            var stream = BackingStream;
            BackingStream = null;
            if (stream is null) return;
            try { stream.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    private sealed class CardHolder
    {
        public required Border Root { get; init; }
        public required Image Cover { get; init; }
        public required FontIcon CoverFallbackIcon { get; init; }
        public required Border PrivacyScrim { get; init; }
        public required Border StatusBadge { get; init; }
        public required FontIcon StatusIcon { get; init; }
        public required TextBlock StatusText { get; init; }
        public required Button QuickActionButton { get; init; }
        public required FontIcon QuickActionIcon { get; init; }
        public required TextBlock QuickActionLabel { get; init; }
        public required Border DownloadProgressBar { get; init; }
        public required Border RatingBadge { get; init; }
        public required TextBlock RatingText { get; init; }
        public required Border SelectPlate { get; init; }
        public bool Hovered { get; set; }
        public bool QuickActionAlwaysVisible { get; set; }
        public bool QuickActionAvailable { get; set; }
        public required CheckBox SelectBox { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock MetaText { get; init; }
        public required TextBlock AuthorText { get; init; }
        public required TextBlock StatsText { get; init; }
        public WorkshopBrowseItem? BoundItem { get; set; }
        public BoundedPreviewEntry? BoundPreview { get; set; }
        public BoundedPreviewEntry? HoverGifPreview { get; set; }
        public ulong PinnedGifId { get; set; }
        public CancellationTokenSource? LoadCts { get; set; }
        public CancellationTokenSource? HoverGifCts { get; set; }
        public CancellationTokenSource? AuthorCts { get; set; }
        public DispatcherTimer? HoverGifTimer { get; set; }
        public EventHandler<object>? HoverGifTickHandler { get; set; }
        public int BindGeneration { get; set; }

        public void CancelAndDisposeHoverGif(bool restoreStaticCover = true)
        {
            HoverGifTimer?.Stop();
            if (HoverGifCts is not null)
            {
                try { HoverGifCts.Cancel(); } catch (ObjectDisposedException) { }
                HoverGifCts.Dispose();
                HoverGifCts = null;
            }
            var hover = HoverGifPreview;
            HoverGifPreview = null;
            if (hover is not null)
            {
                if (restoreStaticCover)
                {
                    try { Cover.Source = BoundPreview?.Bitmap; }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                }
                hover.StopAndDispose();
            }
        }

        public void DisposeHoverGifTimer()
        {
            CancelAndDisposeHoverGif(restoreStaticCover: false);
            var timer = HoverGifTimer;
            var handler = HoverGifTickHandler;
            HoverGifTimer = null;
            HoverGifTickHandler = null;
            if (timer is null) return;
            timer.Stop();
            if (handler is not null)
                timer.Tick -= handler;
        }

        public void CancelPreviewLoad()
        {
            CancelAndDisposeHoverGif(restoreStaticCover: false);
            if (LoadCts is not null)
            {
                try { LoadCts.Cancel(); } catch (ObjectDisposedException) { }
                LoadCts.Dispose();
                LoadCts = null;
            }
        }

        public void CancelLoads()
        {
            BindGeneration++;
            CancelPreviewLoad();
            if (AuthorCts is not null)
            {
                try { AuthorCts.Cancel(); } catch (ObjectDisposedException) { }
                AuthorCts.Dispose();
                AuthorCts = null;
            }
        }
    }

    private sealed class BrowserCardFactory : IElementFactory
    {
        private readonly WorkshopBrowserWindow _owner;
        private readonly Stack<UIElement> _pool = new();

        public BrowserCardFactory(WorkshopBrowserWindow owner) => _owner = owner;

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            Border card = _pool.Count > 0 ? (Border)_pool.Pop() : _owner.CreateCardElement();
            if (card.Tag is CardHolder holder && args.Data is WorkshopBrowseItem item)
            {
                _owner._realizedCards.Add(holder);
                _owner.BindCard(holder, item);
            }
            return card;
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is not Border card || card.Tag is not CardHolder holder) return;
            _owner.DetachCardHolder(holder);
            _owner._realizedCards.Remove(holder);
            if (!_owner._isClosed && _pool.Count < 24)
                _pool.Push(card);
        }

        public void Clear() => _pool.Clear();
    }

    private static bool IsDescendantOfInteractiveChild(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is CheckBox or Button) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private static string FormatDowngradeNotice(WorkshopDowngradeReason reasons)
    {
        if (reasons == WorkshopDowngradeReason.None)
            return UiText.Get("部分筛选条件已切换为本地过滤或降级接口。");

        var parts = new List<string>(4);
        if ((reasons & WorkshopDowngradeReason.HttpCircuitFallbackToNative) != 0)
            parts.Add(UiText.Get("Web SSR 受限，已回退到 Steam 本地接口。"));
        if ((reasons & WorkshopDowngradeReason.DateRangeUnsupported) != 0
            || (reasons & WorkshopDowngradeReason.ClientSideDateFilter) != 0)
            parts.Add(UiText.Get("日期范围已切换为本地过滤。"));
        if ((reasons & WorkshopDowngradeReason.ClientSideFileSizeFilter) != 0)
            parts.Add(UiText.Get("文件大小仅在当前页本地过滤。"));
        if ((reasons & WorkshopDowngradeReason.MostFavoritedUnavailable) != 0)
            parts.Add(UiText.Get("当前后端不支持按最多收藏排序，已自动切换相近排序。"));
        if ((reasons & WorkshopDowngradeReason.TagGroupsOrUnsupported) != 0)
            parts.Add(UiText.Get("部分多选标签条件已切换为本地过滤。"));
        if ((reasons & WorkshopDowngradeReason.AuthorModeUnsupported) != 0)
            parts.Add(UiText.Get("当前 Steam 接口不支持作者作品查询。"));
        return parts.Count > 0
            ? string.Join(" ", parts)
            : UiText.Get("部分筛选条件已切换为本地过滤或降级接口。");
    }

    private static string LocalizedTypeName(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return "";
        return WorkshopFacetCatalog.GetDisplayName(type, !UiText.IsEnglish);
    }
}
