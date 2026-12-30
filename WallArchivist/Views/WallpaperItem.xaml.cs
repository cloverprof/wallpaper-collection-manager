using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class WallpaperItem : UserControl
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(WallpaperGalleryEntry), typeof(WallpaperItem),
        new PropertyMetadata(null, (item, _) => ((WallpaperItem)item).UpdateEntry()));

    private static readonly ConditionalWeakTable<Compositor, CompositionEasingFunction> CrossfadeEasings = new();

    private readonly IImageCacheService? _imageCache;
    private readonly CoverCrossfadeStateMachine _crossfade = new();
    private bool _hovered;
    private bool _isUnloaded;
    private int _coverIndex;
    private int _previewGeneration;
    private CancellationTokenSource? _previewCts;

    private Image? _watchedStandby;
    private int _watchedStandbyGeneration;
    private long _pendingStartedTick;
    private WallpaperInfo? _pendingCoverInfo;
    private WallpaperGalleryEntry? _pendingEntry;

    private Image? _watchedActive;
    private int _watchedActiveGeneration;

    private CompositionScopedBatch? _activeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _activeBatchHandler;

    internal WallpaperInfo? Cover { get; private set; }

    public WallpaperGalleryEntry? Entry
    {
        get => (WallpaperGalleryEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    private bool CanMutateVisuals => !_isUnloaded && IsLoaded && !App.Current.IsExiting;

    public WallpaperItem()
    {
        InitializeComponent();
        _imageCache = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
        ElementCompositionPreview.GetElementVisual(StandbyImage).Opacity = 0f;

        Loaded += (_, _) =>
        {
            _isUnloaded = false;
            if (!App.Current.IsExiting && Entry is not null && !_crossfade.HasDisplayedCover && _previewCts is null)
                RefreshPreview();
            SyncGlyphShadowsAfterLoad();
        };

        Unloaded += (_, _) =>
        {
            _isUnloaded = true;
            _selected = false;
            _locateHighlighted = false;
            _organizerDisplay = null;
            Art.Opacity = 1.0;
            MetaLeftText.Opacity = 1.0;
            SetHandCursor(false);
            ClearDisplayedImages();
            ClearGlyphShadows();
            ClearHover();
        };
    }

    private Image LayerElement(CoverLayerSlot slot) => slot == CoverLayerSlot.Primary ? PreviewImage : StandbyImage;

    private static string? BuildItemIdentity(WallpaperGalleryEntry? entry)
    {
        if (entry is null) return null;
        if (entry.Folder is { } folder) return $"folder:{(int)folder.Key.Kind}:{folder.Key.Id}";
        if (entry.Wallpaper?.ProjectJsonPath is { Length: > 0 } path) return $"wall:{path}";
        return $"name:{entry.Name}";
    }

    private static bool IsSourceDecoded(ImageSource source) => source switch
    {
        WriteableBitmap wb => wb.PixelWidth > 0 && wb.PixelHeight > 0,
        BitmapImage bmp => bmp.PixelWidth > 0 && bmp.PixelHeight > 0,
        _ => true
    };

    private static CompositionEasingFunction GetCrossfadeEasing(Compositor compositor) =>
        CrossfadeEasings.GetValue(compositor, static c => c.CreateCubicBezierEasingFunction(
            new Vector2(CoverCrossfadeStateMachine.EaseOutX1, CoverCrossfadeStateMachine.EaseOutY1),
            new Vector2(CoverCrossfadeStateMachine.EaseOutX2, CoverCrossfadeStateMachine.EaseOutY2)));

    private void ClearLayer(Image layer, int zIndex)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(layer);
            visual.StopAnimation("Opacity");
            visual.Opacity = 0f;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        layer.Visibility = Visibility.Collapsed;
        layer.Source = null;
        Canvas.SetZIndex(layer, zIndex);
    }

    private void ShowLayerImmediate(Image layer, ImageSource? source, int zIndex)
    {
        var visual = ElementCompositionPreview.GetElementVisual(layer);
        visual.StopAnimation("Opacity");
        layer.Source = source;
        visual.Opacity = source is not null ? 1f : 0f;
        layer.Visibility = source is not null ? Visibility.Visible : Visibility.Collapsed;
        Canvas.SetZIndex(layer, zIndex);
    }

    private void WatchStandbyImage(Image image, int generation)
    {
        DetachStandbyWatchers();
        _watchedStandby = image;
        _watchedStandbyGeneration = generation;
        image.ImageOpened += StandbyImage_Opened;
        image.ImageFailed += StandbyImage_Failed;
    }

    private void DetachStandbyWatchers()
    {
        if (_watchedStandby is { } image)
        {
            image.ImageOpened -= StandbyImage_Opened;
            image.ImageFailed -= StandbyImage_Failed;
            _watchedStandby = null;
            _watchedStandbyGeneration = 0;
        }
    }

    private void WatchActiveImage(Image image, int generation)
    {
        DetachActiveWatchers();
        _watchedActive = image;
        _watchedActiveGeneration = generation;
        image.ImageOpened += ActiveImage_Opened;
        image.ImageFailed += ActiveImage_Failed;
    }

    private void DetachActiveWatchers()
    {
        if (_watchedActive is { } image)
        {
            image.ImageOpened -= ActiveImage_Opened;
            image.ImageFailed -= ActiveImage_Failed;
            _watchedActive = null;
            _watchedActiveGeneration = 0;
        }
    }

    private void CancelActiveAnimation()
    {
        if (_activeBatch is { } batch)
        {
            _activeBatch = null;
            if (_activeBatchHandler is { } handler)
            {
                batch.Completed -= handler;
                _activeBatchHandler = null;
            }
            batch.Dispose();
        }
        try
        {
            ElementCompositionPreview.GetElementVisual(PreviewImage).StopAnimation("Opacity");
            ElementCompositionPreview.GetElementVisual(StandbyImage).StopAnimation("Opacity");
            if (_crossfade.HasDisplayedCover)
                ElementCompositionPreview.GetElementVisual(LayerElement(_crossfade.ActiveLayer)).Opacity = 1f;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    internal bool HasDisplayedCover => _crossfade.HasDisplayedCover;

    internal void ClearDisplayedImages()
    {
        CancelPendingPreview();
        _crossfade.BindItem(null, null, hasSource: false);
        ClearLayer(PreviewImage, zIndex: 0);
        ClearLayer(StandbyImage, zIndex: 1);
        ClearFrostedBand();
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
    }

    internal void CancelPendingPreview()
    {
        _previewGeneration++;
        if (_previewCts is { } cts)
        {
            _previewCts = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        DetachStandbyWatchers();
        DetachActiveWatchers();
        CancelActiveAnimation();
        _pendingCoverInfo = null;
        _pendingEntry = null;
        if (_crossfade.CancelPending() is { } standbySlot)
            ClearLayer(LayerElement(standbySlot), zIndex: 1);
    }

    internal void SetHovered(bool hovered)
    {
        if (_hovered == hovered) return;
        _hovered = hovered;
        SyncHoverAndFocusVisuals();
    }

    private void ClearHover()
    {
        if (!_hovered && !_focused) return;
        _hovered = false;
        _focused = false;
        SyncHoverAndFocusVisuals();
    }

    private void UpdateEntry()
    {
        ClearHover();
        var entry = Entry;
        Cover = entry?.Wallpaper;
        _coverIndex = -1;
        if (entry?.Covers is { } images)
            for (int i = 0; i < images.Count; i++)
                if (images[i] == Cover) { _coverIndex = i; break; }
        bool isFolder = entry?.Folder is not null;
        TitleText.Text = entry?.Name ?? "";
        PreviewPlaceholder.Symbol = isFolder ? Symbol.Folder : Symbol.Pictures;
        AutomationProperties.SetName(this, entry?.AccessibleName ?? "");
        ApplyAppearance();
    }

    internal void ApplyAppearance()
    {
        var prefs = ThemeService.Active.Current;
        if (!prefs.CanRotate || !ThemeService.Active.Animations)
        {
            CancelPendingPreview();
            Cover = Entry?.Wallpaper;
            _coverIndex = 0;
        }
        ApplyCardLayoutAndBadges(prefs, deferCoverBandToPreview: true);
        RefreshPreview();
    }

    internal async void AdvanceCover()
    {
        if (!CanMutateVisuals || _hovered || Entry?.Covers is not { Count: > 1 } covers || _imageCache is null || _imageCache.IsPaused)
            return;

        if (_previewCts is not null)
            return;

        if (_crossfade.PendingGeneration != 0 || _crossfade.IsAnimating)
        {
            if (Environment.TickCount64 - _pendingStartedTick < 4000) return;
            CancelPendingPreview();
        }

        try
        {
            var entry = Entry;
            string? identity = BuildItemIdentity(entry);
            if (identity is null) return;

            bool animationsEnabled = ThemeService.Active.Current.CanRotate && ThemeService.Active.Animations;

            for (int i = 0; i < covers.Count; i++)
            {
                _coverIndex = (_coverIndex + 1) % covers.Count;
                var next = covers[_coverIndex];
                if (next == Cover || string.IsNullOrWhiteSpace(next.PreviewPath)) continue;

                var source = _imageCache.GetThumbnail(next.PreviewPath);
                if (source is null)
                {
                    int generation = ++_previewGeneration;
                    using var cts = new CancellationTokenSource();
                    _previewCts = cts;
                    try
                    {
                        source = await _imageCache.GetThumbnailAsync(next.PreviewPath, cts.Token);
                    }
                    finally
                    {
                        if (ReferenceEquals(_previewCts, cts)) _previewCts = null;
                    }
                    if (!CanMutateVisuals || generation != _previewGeneration || _hovered
                        || _crossfade.IsAnimating || _crossfade.PendingGeneration != 0
                        || _imageCache.IsPaused || !ReferenceEquals(Entry, entry))
                        return;
                }
                if (source is null) continue;

                bool alreadyDecoded = IsSourceDecoded(source);
                var decision = _crossfade.RequestRotation(identity, next.PreviewPath, animationsEnabled, alreadyDecoded);
                if (decision.Kind == CoverTransitionKind.None)
                {
                    if (_crossfade.IsSameDisplayed(identity, next.PreviewPath)) continue;
                    return;
                }

                if (decision.Kind == CoverTransitionKind.InstantSwap)
                {
                    DetachStandbyWatchers();
                    CancelActiveAnimation();
                    var target = LayerElement(decision.TargetLayer);
                    ShowLayerImmediate(target, source, zIndex: 0);
                    if (decision.ClearLayer is { } clearSlot)
                        ClearLayer(LayerElement(clearSlot), zIndex: 1);
                    Cover = next;
                    UpdateRatingBadge(next);
                    UpdateCoverBandAndLuma(ThemeService.Active.Current, next.PreviewPath, entry);
                    if (alreadyDecoded)
                    {
                        DetachActiveWatchers();
                        PreviewPlaceholder.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        WatchActiveImage(target, decision.Generation);
                    }
                    return;
                }

                // Double-buffered crossfade: stage incoming image on the standby layer at Opacity = 0
                // while keeping the currently visible cover completely untouched at Opacity = 1.
                var standby = LayerElement(decision.TargetLayer);
                var standbyVisual = ElementCompositionPreview.GetElementVisual(standby);
                standbyVisual.StopAnimation("Opacity");
                standbyVisual.Opacity = 0f;
                Canvas.SetZIndex(standby, 1);
                standby.Visibility = Visibility.Visible;
                _pendingCoverInfo = next;
                _pendingEntry = entry;

                if (decision.Kind == CoverTransitionKind.StagePending)
                {
                    _pendingStartedTick = Environment.TickCount64;
                    WatchStandbyImage(standby, decision.Generation);
                    standby.Source = source;
                    return;
                }

                if (decision.Kind == CoverTransitionKind.StartCrossfade)
                {
                    _pendingStartedTick = Environment.TickCount64;
                    standby.Source = source;
                    int pendingGen = decision.Generation;
                    var capturedEntry = entry;
                    // Give the compositor one tick to commit the already-decoded texture at Opacity = 0
                    // before ramping opacity up so there is never a single-frame flash.
                    if (!DispatcherQueue.TryEnqueue(() => BeginScheduledCrossfade(standby, pendingGen, capturedEntry)))
                        CancelPendingPreview();
                    return;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Cover rotation skipped: {error.Message}");
        }
    }

    private void BeginScheduledCrossfade(Image standby, int generation, WallpaperGalleryEntry? boundEntry)
    {
        if (generation != _crossfade.PendingGeneration)
            return;
        if (!CanMutateVisuals || !ReferenceEquals(Entry, boundEntry))
        {
            CancelPendingPreview();
            return;
        }

        ApplyIncomingMetadata();
        StartCrossfadeAnimation(standby, generation, boundEntry);
    }

    private void ApplyIncomingMetadata()
    {
        if (_pendingCoverInfo is { } next)
        {
            Cover = next;
            UpdateRatingBadge(next);
            UpdateCoverBandAndLuma(ThemeService.Active.Current, next.PreviewPath, Entry);
        }
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void StandbyImage_Opened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _watchedStandby)) return;
        int generation = _watchedStandbyGeneration;
        var standby = _watchedStandby;
        var boundEntry = _pendingEntry;
        DetachStandbyWatchers();

        if (!CanMutateVisuals || standby is null || !ReferenceEquals(Entry, boundEntry))
        {
            if (standby is not null) ClearLayer(standby, zIndex: 1);
            _crossfade.CancelPending();
            _pendingCoverInfo = null;
            _pendingEntry = null;
            return;
        }

        var decision = _crossfade.NotifyStandbyOpened(generation);
        if (decision.Kind != CoverTransitionKind.StartCrossfade) return;

        ApplyIncomingMetadata();
        StartCrossfadeAnimation(standby, decision.Generation, boundEntry);
    }

    private void StandbyImage_Failed(object sender, ExceptionRoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _watchedStandby)) return;
        int generation = _watchedStandbyGeneration;
        var standby = _watchedStandby;
        DetachStandbyWatchers();

        var decision = _crossfade.NotifyStandbyFailed(generation);
        _pendingCoverInfo = null;
        _pendingEntry = null;

        if (decision.ClearLayer is { } clearSlot)
            ClearLayer(LayerElement(clearSlot), zIndex: 1);
        else if (standby is not null)
            ClearLayer(standby, zIndex: 1);
        // Existing active cover remains untouched at Opacity = 1 (zero black flash).
    }

    private void StartCrossfadeAnimation(Image standby, int generation, WallpaperGalleryEntry? boundEntry)
    {
        CancelActiveAnimation();
        _pendingStartedTick = Environment.TickCount64;

        var visual = ElementCompositionPreview.GetElementVisual(standby);
        var outgoing = LayerElement(_crossfade.ActiveLayer);
        var outgoingVisual = ReferenceEquals(outgoing, standby)
            ? null
            : ElementCompositionPreview.GetElementVisual(outgoing);
        var compositor = visual.Compositor;
        var easing = GetCrossfadeEasing(compositor);
        int transitionMs = Math.Clamp(
            ThemeService.Active.Current.CoverTransitionMs,
            CoverCrossfadeStateMachine.MinCrossfadeDurationMs,
            CoverCrossfadeStateMachine.MaxCrossfadeDurationMs);
        var duration = TimeSpan.FromMilliseconds(transitionMs);
        visual.Opacity = 0f;

        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, easing);
        fade.Duration = duration;

        // Hold outgoing layer opaque while incoming ramps to ~85% (zero dark dip on same-aspect covers),
        // then smoothly dissolve any exposed letterbox edges on mixed-aspect Uniform covers.
        using ScalarKeyFrameAnimation? outgoingFade = outgoingVisual is not null
            ? compositor.CreateScalarKeyFrameAnimation()
            : null;
        if (outgoingVisual is not null && outgoingFade is not null)
        {
            outgoingVisual.Opacity = 1f;
            outgoingFade.InsertKeyFrame(0f, 1f);
            outgoingFade.InsertKeyFrame(0.55f, 1f);
            outgoingFade.InsertKeyFrame(1f, 0f, easing);
            outgoingFade.Duration = duration;
        }

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        TypedEventHandler<object, CompositionBatchCompletedEventArgs>? completed = null;
        completed = (_, _) =>
        {
            batch.Completed -= completed;
            if (ReferenceEquals(_activeBatch, batch))
            {
                _activeBatch = null;
                _activeBatchHandler = null;
            }
            batch.Dispose();

            if (generation != _crossfade.PendingGeneration)
                return;
            if (!CanMutateVisuals || !ReferenceEquals(Entry, boundEntry))
            {
                CancelPendingPreview();
                return;
            }

            var done = _crossfade.NotifyCrossfadeCompleted(generation);
            _pendingCoverInfo = null;
            _pendingEntry = null;
            if (done.Kind != CoverTransitionKind.CompleteCrossfade) return;

            var active = LayerElement(done.TargetLayer);
            var activeVisual = ElementCompositionPreview.GetElementVisual(active);
            activeVisual.StopAnimation("Opacity");
            activeVisual.Opacity = 1f;
            Canvas.SetZIndex(active, 0);

            if (done.ClearLayer is { } oldSlot)
                ClearLayer(LayerElement(oldSlot), zIndex: 1);
        };

        _activeBatch = batch;
        _activeBatchHandler = completed;
        batch.Completed += completed;
        visual.StartAnimation("Opacity", fade);
        if (outgoingVisual is not null && outgoingFade is not null)
            outgoingVisual.StartAnimation("Opacity", outgoingFade);
        batch.End();
    }

    private void ActiveImage_Opened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _watchedActive)) return;
        int generation = _watchedActiveGeneration;
        DetachActiveWatchers();
        if (!CanMutateVisuals) return;
        if (generation == _crossfade.Generation)
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void ActiveImage_Failed(object sender, ExceptionRoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _watchedActive)) return;
        int generation = _watchedActiveGeneration;
        DetachActiveWatchers();
        if (!CanMutateVisuals) return;
        if (generation == _crossfade.Generation)
            PreviewPlaceholder.Visibility = Visibility.Visible;
    }

    internal void RefreshPreview()
    {
        string? identity = BuildItemIdentity(Entry);
        string? path = Cover?.PreviewPath;
        if (!CanMutateVisuals || _imageCache is null || _imageCache.IsPaused || string.IsNullOrWhiteSpace(path))
        {
            CancelPendingPreview();
            _crossfade.BindItem(identity, null, hasSource: false);
            ClearLayer(PreviewImage, zIndex: 0);
            ClearLayer(StandbyImage, zIndex: 1);
            ClearFrostedBand();
            if (CanMutateVisuals && CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
                ApplyOverlaySurfaceBrushes(ThemeService.Active.Current);
            // Show placeholder icon only when preview path is genuinely missing; stay blank during pause/recycle.
            PreviewPlaceholder.Visibility = CanMutateVisuals && _imageCache is not null && !_imageCache.IsPaused && string.IsNullOrWhiteSpace(path)
                ? Visibility.Visible
                : Visibility.Collapsed;
            return;
        }

        var thumbnail = _imageCache.GetThumbnail(path);
        if (thumbnail is not null)
        {
            if (_crossfade.IsSameDisplayed(identity, path))
            {
                // Same item & cover already displayed — cancel any in-flight crossfade from an
                // ItemsSource refresh so IsAnimating never gets stuck true, while keeping live frame flicker-free.
                if (_crossfade.PendingGeneration != 0 || _crossfade.IsAnimating || _previewCts is not null)
                {
                    CancelPendingPreview();
                    var activeLayer = LayerElement(_crossfade.ActiveLayer);
                    var activeVisual = ElementCompositionPreview.GetElementVisual(activeLayer);
                    activeVisual.StopAnimation("Opacity");
                    activeVisual.Opacity = 1f;
                    activeLayer.Visibility = Visibility.Visible;
                    Canvas.SetZIndex(activeLayer, 0);
                }
                if (IsSourceDecoded(thumbnail))
                    PreviewPlaceholder.Visibility = Visibility.Collapsed;
                UpdateCoverBandAndLuma(ThemeService.Active.Current, path, Entry);
                return;
            }

            CancelPendingPreview();
            var decision = _crossfade.BindItem(identity, path, hasSource: true);
            var active = LayerElement(decision.TargetLayer);
            ShowLayerImmediate(active, thumbnail, zIndex: 0);
            if (decision.ClearLayer is { } standbySlot)
                ClearLayer(LayerElement(standbySlot), zIndex: 1);

            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            if (IsSourceDecoded(thumbnail))
                DetachActiveWatchers();
            else
                WatchActiveImage(active, decision.Generation);
            UpdateCoverBandAndLuma(ThemeService.Active.Current, path, Entry);
            return;
        }

        CancelPendingPreview();
        _crossfade.BindItem(identity, null, hasSource: false);
        ClearLayer(PreviewImage, zIndex: 0);
        ClearLayer(StandbyImage, zIndex: 1);
        ClearFrostedBand();
        if (CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
            ApplyOverlaySurfaceBrushes(ThemeService.Active.Current);

        if (ImageCachePathHelper.IsGifPath(path))
        {
            // Keep clean Art background while GIF decodes; icon only appears if decode fails.
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            int generation = _previewGeneration;
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            _ = LoadAsyncPreviewAsync(identity, path, generation, cts);
        }
        else
        {
            PreviewPlaceholder.Visibility = Visibility.Visible;
        }
    }

    private async Task LoadAsyncPreviewAsync(string? identity, string path, int generation, CancellationTokenSource cts)
    {
        try
        {
            if (_imageCache is null) return;
            var thumbnail = await _imageCache.GetThumbnailAsync(path, cts.Token);
            if (!CanMutateVisuals || generation != _previewGeneration || cts.IsCancellationRequested || _imageCache.IsPaused) return;
            if (thumbnail is not null)
            {
                var decision = _crossfade.BindItem(identity, path, hasSource: true);
                var active = LayerElement(decision.TargetLayer);
                ShowLayerImmediate(active, thumbnail, zIndex: 0);
                if (decision.ClearLayer is { } standbySlot)
                    ClearLayer(LayerElement(standbySlot), zIndex: 1);
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
                UpdateCoverBandAndLuma(ThemeService.Active.Current, path, Entry);
            }
            else
            {
                PreviewPlaceholder.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_previewCts, cts)) _previewCts = null;
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    internal MenuFlyout CreateWallpaperMenu(WallpaperInfo wallpaper, MenuFlyoutItemBase? classificationAction,
        MenuFlyoutItem? coverAction, MenuFlyoutItem? unsubscribeAction, MenuFlyoutItem namingAction,
        MenuFlyoutSubItem? playlistAction = null)
    {
        var services = App.Current.Services;
        var favorites = services.GetService(typeof(IFavoritesService)) as IFavoritesService;
        var viewModel = services.GetService(typeof(MainViewModel)) as MainViewModel;
        var wallpaperService = services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        var menu = UiFlyouts.CreateMenu();
        if (wallpaper.ProjectJsonPath is not { Length: > 0 } projectPath) return menu;

        viewModel?.LoadMonitors();
        var monitors = viewModel?.Monitors;
        if (monitors is { Count: > 1 })
        {
            var screens = new MenuFlyoutSubItem { Text = UiText.Get("设置到屏幕") };
            var allMonitors = new MenuFlyoutItem { Text = UiText.Get("应用到所有显示器") };
            allMonitors.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath, -1);
            screens.Items.Add(allMonitors);
            screens.Items.Add(new MenuFlyoutSeparator());
            foreach (var monitor in monitors)
            {
                string label = string.IsNullOrWhiteSpace(monitor.Name)
                    ? UiText.Format($"应用到显示器 {monitor.Index + 1}")
                    : UiText.Format($"屏幕 {monitor.Index + 1} · {monitor.Name}");
                var apply = new MenuFlyoutItem { Text = label };
                int monitorIndex = monitor.Index;
                apply.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath, monitorIndex);
                screens.Items.Add(apply);
            }
            menu.Items.Add(screens);
        }
        else
        {
            var apply = new MenuFlyoutItem { Text = UiText.Get("设为壁纸") };
            apply.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath);
            menu.Items.Add(apply);
        }
        var configure = new MenuFlyoutItem { Text = UiText.Get("配置此壁纸…"), IsEnabled = wallpaperService is not null };
        configure.Click += async (_, _) =>
        {
            if (App.Current.MainWindow.Content is Frame { Content: MainPage page })
            {
                try { await page.OpenWallpaperConfigAsync(wallpaper); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    ShowToast(UiText.Get("无法打开壁纸配置"), error.Message);
                }
                return;
            }
            if (wallpaperService is null) return;
            try { await wallpaperService.OpenWallpaperConfigurationAsync(wallpaper); }
            catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
            {
                ShowToast(UiText.Get("无法打开壁纸配置"), error.Message);
            }
        };
        menu.Items.Add(configure);

        var files = new MenuFlyoutSubItem { Text = UiText.Get("文件与工坊"), Icon = new SymbolIcon(Symbol.Folder) };
        var openFolder = new MenuFlyoutItem { Text = UiText.Get("打开本地文件夹"), Icon = new SymbolIcon(Symbol.Folder) };
        ToolTipService.SetToolTip(openFolder, UiText.Get("在文件资源管理器中定位这张壁纸的文件。"));
        openFolder.Click += (_, _) => OpenWallpaperLocation(projectPath);
        files.Items.Add(openFolder);

        if (WorkshopSubscriptions.IdOf(wallpaper) is var workshopId && workshopId != 0)
        {
            var openWorkshop = new MenuFlyoutItem { Text = UiText.Get("打开工坊页面"), Icon = new SymbolIcon(Symbol.Globe) };
            ToolTipService.SetToolTip(openWorkshop, UiText.Get("在浏览器里打开这张壁纸的 Steam 工坊页。"));
            openWorkshop.Click += async (_, _) =>
            {
                try { await Windows.System.Launcher.LaunchUriAsync(new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}")); }
                catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
                {
                    ShowToast(UiText.Get("无法打开工坊页面"), error.Message);
                }
            };
            files.Items.Add(openWorkshop);
        }

        files.Items.Add(new MenuFlyoutSeparator());
        var delete = new MenuFlyoutItem { Text = UiText.Get("永久删除本地文件…"), Icon = new SymbolIcon(Symbol.Delete) };
        delete.Click += async (_, _) => await DeleteWallpaperAsync(projectPath, viewModel);
        files.Items.Add(delete);
        WallpaperClipboardHelper.InsertCopyMenuItems(menu, wallpaper, menu.Items.Count, ShowToast);
        menu.Items.Add(files);
        if (coverAction is not null) menu.Items.Add(coverAction);
        menu.Items.Add(CreateClassificationMenu(wallpaper, viewModel?.ClassificationTags(wallpaper) ?? []));
        if (viewModel?.CanEditWallpaperTags == true)
        {
            var edit = new MenuFlyoutItem { Text = UiText.Get("编辑标签…") };
            ToolTipService.SetToolTip(edit, UiText.Get("给这张壁纸添加或移除标签。"));
            edit.Click += async (_, _) =>
            {
                if (XamlRoot is { } root)
                {
                    try { await new ClassificationTagEditor(viewModel, wallpaper, root).ShowAsync(); }
                    catch (Exception error) when (error is COMException or InvalidOperationException)
                    {
                        System.Diagnostics.Debug.WriteLine($"ClassificationTagEditor skipped: {error.Message}");
                    }
                }
            };
            menu.Items.Add(edit);
        }
        if (classificationAction is not null) menu.Items.Add(classificationAction);
        menu.Items.Add(new MenuFlyoutSeparator());

        menu.Items.Add(namingAction);
        if (playlistAction is not null) menu.Items.Add(playlistAction);

        var groups = new MenuFlyoutSubItem { Text = UiText.Get("加入分组"), MaxHeight = 380 };
        foreach (var group in favorites?.GetAllGroups() ?? [])
        {
            var member = new ToggleMenuFlyoutItem { Text = group, IsChecked = wallpaper.Groups?.Contains(group) == true };
            member.Click += (_, _) =>
            {
                if (member.IsChecked) viewModel?.AddWallpaperToGroup(wallpaper, group);
                else
                {
                    wallpaper.Groups?.Remove(group);
                    if (wallpaper.Groups?.Count == 0) wallpaper.Groups = null;
                    favorites?.RemoveGroupFromWallpaper(projectPath, group);
                }
                viewModel?.RefreshGroupsAndFilter();
            };
            groups.Items.Add(member);
        }
        if (groups.Items.Count > 0) groups.Items.Add(new MenuFlyoutSeparator());
        var addGroup = new MenuFlyoutItem { Text = UiText.Get("新增分组…") };
        addGroup.Click += async (_, _) => await ShowNewGroupDialogAsync(wallpaper, favorites, viewModel);
        groups.Items.Add(addGroup);
        menu.Items.Add(groups);

        menu.Items.Add(ArchiveRatingMenus.CreateSubmenu(
            [wallpaper],
            viewModel,
            XamlRoot,
            onChanged: () =>
            {
                if (ReferenceEquals(Entry?.Wallpaper, wallpaper)) UpdateEntry();
                viewModel?.RefreshFilters();
            },
            findHostPage: () => ArchiveRatingMenus.FindMainPage(this)));

        if (unsubscribeAction is not null)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(unsubscribeAction);
        }
        return menu;
    }

    private MenuFlyoutSubItem CreateClassificationMenu(WallpaperInfo wallpaper, IReadOnlyList<ClassificationTag> tags)
    {
        var submenu = new MenuFlyoutSubItem { Text = UiText.Get("查看标签"), MaxHeight = 380 };
        ToolTipService.SetToolTip(submenu, UiText.Get("查看这张壁纸的分类标签及其依据。"));
        if (tags.Count == 0)
        {
            submenu.Items.Add(new MenuFlyoutItem { Text = UiText.Get("暂无标签"), IsEnabled = false });
            return submenu;
        }

        if (tags.Count > 1)
        {
            var all = new MenuFlyoutItem { Text = UiText.Get("全部标签与依据…") };
            all.Click += async (_, _) => await ShowClassificationAsync(wallpaper, tags);
            submenu.Items.Add(all);
            submenu.Items.Add(new MenuFlyoutSeparator());
        }

        foreach (var tag in tags)
        {
            string label = $"{MainPage.FacetName(tag.Key.Kind)} · {tag.Name}";
            var text = new StringInfo(label);
            var item = new MenuFlyoutItem
            {
                Text = text.LengthInTextElements > 26 ? text.SubstringByTextElements(0, 26) + "…" : label
            };
            if (item.Text != label) { AutomationProperties.SetName(item, label); ToolTipService.SetToolTip(item, label); }
            item.Click += async (_, _) => await ShowClassificationAsync(wallpaper, [tag]);
            submenu.Items.Add(item);
        }
        return submenu;
    }

    private async Task ShowClassificationAsync(WallpaperInfo wallpaper, IReadOnlyList<ClassificationTag> tags)
    {
        if (XamlRoot is not { } root) return;
        var lines = tags.Select(tag => $"{MainPage.FacetName(tag.Key.Kind)} · {tag.Name}\n{tag.Evidence}");
        var contentPanel = new StackPanel { Spacing = 8 };
        if (WallpaperContentRatings.FormatOriginNote(wallpaper) is { } originNote)
        {
            contentPanel.Children.Add(new TextBlock
            {
                Text = originNote,
                FontSize = 12,
                LineHeight = 18,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }
        contentPanel.Children.Add(new TextBlock
        {
            Text = string.Join("\n\n", lines),
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        var dialog = new ContentDialog
        {
            Title = wallpaper.DisplayName,
            Content = new ScrollViewer { MaxHeight = 360, Content = contentPanel },
            XamlRoot = root,
            CloseButtonText = UiText.Get("关闭"),
            DefaultButton = ContentDialogButton.Close
        };
        await ShowContentDialogSafeAsync(dialog);
    }

    private static async Task<ContentDialogResult> ShowContentDialogSafeAsync(ContentDialog dialog)
    {
        try { return await dialog.ShowAsync(); }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"ContentDialog skipped: {error.Message}");
            return ContentDialogResult.None;
        }
    }

    private async Task ShowNewGroupDialogAsync(WallpaperInfo wallpaper, IFavoritesService? favorites, MainViewModel? viewModel)
    {
        if (favorites is null || viewModel is null) return;
        var existing = favorites.GetAllGroups().Select(NormalizeGroupName).ToHashSet(StringComparer.InvariantCultureIgnoreCase);
        var dialog = new InputDialog
        {
            TitleText = UiText.Get("新增分组"), Input = "", RequireNonEmpty = true,
            Validator = text => NormalizeGroupName(text) is { Length: > 0 } name
                ? (string.Equals(name, "All", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "Favorites", StringComparison.OrdinalIgnoreCase)
                    || existing.Contains(name))
                    ? UiText.Get("分组已存在") : null
                : UiText.Get("名称不能为空")
        };
        if (!await ShowInputDialogAsync(dialog)) return;

        var group = NormalizeGroupName(dialog.Input);
        viewModel.AddGroup(group);
        viewModel.AddWallpaperToGroup(wallpaper, group);
        viewModel.RefreshGroupsAndFilter();
    }

    private static async Task<bool> ShowInputDialogAsync(InputDialog dialog)
    {
        try { return await dialog.ShowCenteredAsync(); }
        catch (Exception error)
        {
            ShowToast(UiText.Get("无法打开输入框"), error.Message);
            return false;
        }
    }

    internal static string NormalizeGroupName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string name = Regex.Replace(value.Trim(), "\\s+", " ");
        try { return name.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return name; }
    }

    private async Task DeleteWallpaperAsync(string projectPath, MainViewModel? viewModel)
    {
        if (XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            Title = UiText.Get("删除本地壁纸文件"), Content = new TextBlock
            {
                Text = UiText.Get("这会永久删除这张壁纸的整个本地文件夹。") + "\n\n" + Path.GetDirectoryName(projectPath)
                    + "\n\n" + UiText.Get("已保存的 AI 分类会保留。重新下载同一工坊 ID 时自动恢复。"),
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            },
            PrimaryButtonText = UiText.Get("删除"), CloseButtonText = UiText.Get("取消"), DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot
        };
        if (await ShowContentDialogSafeAsync(dialog) != ContentDialogResult.Primary) return;

        try
        {
            var directory = Path.GetDirectoryName(projectPath);
            if (directory is null || !Directory.Exists(directory))
            {
                ShowToast(UiText.Get("删除失败"), UiText.Get("找不到该壁纸的本地文件夹。"));
                return;
            }
            Directory.Delete(directory, recursive: true);
            if (viewModel is not null) await viewModel.RefreshWallpapers();
            ShowToast(UiText.Get("已删除"), UiText.Get("已删除本地壁纸文件。"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowToast(UiText.Get("删除失败"), error.Message);
        }
    }

    internal static void OpenWallpaperLocation(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return;
        if (!ShellOpenHelper.TryOpenFolderOrSelectFile(projectPath, out string? error) && !string.IsNullOrWhiteSpace(error))
            ShowToast(UiText.Get("无法打开本地文件夹"), error);
    }

    private static void ShowToast(string title, string message)
    {
        var toast = new ToastNotificationWindow(title, message);
        toast.ShowWithoutActivation();
    }
}
