using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.Storage.Streams;

namespace WallArchivist.Views;

internal sealed class ResettableObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        for (int i = 0; i < items.Count; i++)
            Items.Add(items[i]);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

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
        public required ImageSource Source { get; init; }
        public BitmapImage? AnimatedBitmap { get; init; }
        public required bool IsAnimatedGif { get; init; }
        public bool SourceIsGif { get; init; }
        public required long AccountedBytes { get; init; }
        private int _disposed;
        public InMemoryRandomAccessStream? BackingStream { get; private set; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0 || (IsAnimatedGif && BackingStream is null);

        public BoundedPreviewEntry(InMemoryRandomAccessStream? stream)
        {
            BackingStream = stream;
        }

        public void SetPlaying(bool play)
        {
            if (!IsAnimatedGif || AnimatedBitmap is null) return;
            try
            {
                AnimatedBitmap.AutoPlay = play;
                if (play) AnimatedBitmap.Play();
                else AnimatedBitmap.Stop();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }

        public void MarkDisposed() => Interlocked.Exchange(ref _disposed, 1);

        public void StopAndDispose()
        {
            MarkDisposed();
            SetPlaying(false);
            Dispose();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            var stream = BackingStream;
            BackingStream = null;
            if (stream is not null)
            {
                try { stream.Dispose(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private sealed class CardHolder
    {
        public required Border Root { get; init; }
        public required Image Cover { get; init; }
        public required Border CoverLoadingPlate { get; init; }
        public required StackPanel CoverRetryOverlay { get; init; }
        public required Button CoverRetryButton { get; init; }
        public required FontIcon CoverFallbackIcon { get; init; }
        public required Border PrivacyScrim { get; init; }
        public required Border StatusBadge { get; init; }
        public required FontIcon StatusIcon { get; init; }
        public required TextBlock StatusText { get; init; }
        public required Button QuickActionButton { get; init; }
        public required FontIcon QuickActionIcon { get; init; }
        public required TextBlock QuickActionLabel { get; init; }
        public required Border DownloadProgressBar { get; init; }
        public required Border SelectPlate { get; init; }
        public bool Hovered { get; set; }
        public bool QuickActionAlwaysVisible { get; set; }
        public bool QuickActionAvailable { get; set; }
        public required CheckBox SelectBox { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock SpecText { get; init; }
        public required TextBlock RatingTokenText { get; init; }
        public required CardMetricSlot SubsSlot { get; init; }
        public required Run ApprovalGapRun { get; init; }
        public required Run ApprovalRun { get; init; }
        public required CardMetricSlot SizeSlot { get; init; }
        public required Ellipse AuthorDot { get; init; }
        public required TextBlock AuthorText { get; init; }
        public WorkshopBrowseItem? BoundItem { get; set; }
        public BoundedPreviewEntry? BoundPreview { get; set; }
        public BoundedPreviewEntry? HoverGifPreview { get; set; }
        public ExceptionRoutedEventHandler? HoverGifFailedHandler { get; set; }
        public BitmapImage? BoundGifFailedTarget { get; set; }
        public ExceptionRoutedEventHandler? BoundGifFailedHandler { get; set; }
        public ulong PinnedPreviewId { get; set; }
        public CancellationTokenSource? LoadCts { get; set; }
        public CancellationTokenSource? HoverGifCts { get; set; }
        public CancellationTokenSource? AuthorCts { get; set; }
        public DispatcherTimer? HoverGifTimer { get; set; }
        public EventHandler<object>? HoverGifTickHandler { get; set; }
        public int BindGeneration { get; set; }
        public string? LastTitleTip { get; set; }
        public string? LastSelectBoxName { get; set; }
        public string? LastQuickActionName { get; set; }

        public void DetachBoundGifFailedHandler()
        {
            var target = BoundGifFailedTarget;
            var handler = BoundGifFailedHandler;
            BoundGifFailedTarget = null;
            BoundGifFailedHandler = null;
            if (target is not null && handler is not null)
            {
                try { target.ImageFailed -= handler; }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            }
        }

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
            var handler = HoverGifFailedHandler;
            HoverGifPreview = null;
            HoverGifFailedHandler = null;
            if (hover is not null)
            {
                if (hover.AnimatedBitmap is not null && handler is not null)
                {
                    try { hover.AnimatedBitmap.ImageFailed -= handler; }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
                }
                if (restoreStaticCover)
                {
                    try { Cover.Source = BoundPreview?.Source; }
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
            DetachBoundGifFailedHandler();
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
        private readonly int _poolCap;
        private readonly Stack<UIElement> _pool = new();

        public BrowserCardFactory(WorkshopBrowserWindow owner, int poolCap = 24)
        {
            _owner = owner;
            _poolCap = Math.Max(1, poolCap);
        }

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
            if (!_owner._isClosed && _pool.Count < _poolCap)
                _pool.Push(card);
        }

        public void ClearPooledCoverSources()
        {
            foreach (var elem in _pool)
            {
                if (elem is Border { Tag: CardHolder holder })
                    _owner.DetachCardHolder(holder);
            }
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
