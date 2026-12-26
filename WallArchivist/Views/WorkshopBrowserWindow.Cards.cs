using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Storage.Streams;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private readonly HashSet<CardHolder> _realizedCards = [];
    private readonly Dictionary<ulong, int> _pinnedGifCounts = new();
    private int _inFlightGifDecodes;
    private int _coverPageEpoch;
    private int _coverAttemptedCount;
    private int _coverSucceededCount;
    private int _coverFailedCount;
    private int _cdnBannerDismissedForEpoch = -1;
    private WorkshopPreviewStreamDownloader? _previewDownloader;
    private WorkshopPreviewCache<BoundedPreviewEntry>? _previewCache;
    private BrowserCardFactory? _cardFactory;

    private void InitializePreviewPipeline()
    {
        var limits = new WorkshopPreviewCacheLimits();
        _previewDownloader = new WorkshopPreviewStreamDownloader(limits);
        _previewCache = new WorkshopPreviewCache<BoundedPreviewEntry>(
            limits,
            disposeResource: DisposePreviewEntryOnUiThread,
            stopGifCallback: StopPreviewEntryOnUiThread);
        _previewCache.SetPlaybackMode(ToPlaybackMode(_motionMode));
        if (_options.IsLowMemoryMode?.Invoke() == true)
            _previewCache.SetLowMemory(true);
    }

    private void StopPreviewEntryOnUiThread(ulong id, BoundedPreviewEntry entry)
    {
        if (_isClosed) return;
        if (DispatcherQueue.HasThreadAccess)
            entry.SetPlaying(false);
        else
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosed) entry.SetPlaying(false);
            });
    }

    private void DisposePreviewEntryOnUiThread(BoundedPreviewEntry entry)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            DetachAndDisposeEntryOnUiThread(entry);
            return;
        }
        if (_isClosed)
        {
            entry.Dispose();
            return;
        }
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed)
                {
                    entry.Dispose();
                    return;
                }
                DetachAndDisposeEntryOnUiThread(entry);
            }))
        {
            entry.Dispose();
        }
    }

    private void DetachAndDisposeEntryOnUiThread(BoundedPreviewEntry entry)
    {
        if (!_isClosed)
        {
            foreach (var holder in _realizedCards)
            {
                if (ReferenceEquals(holder.BoundPreview, entry) || ReferenceEquals(holder.Cover.Source, entry.Bitmap))
                {
                    holder.HoverGifTimer?.Stop();
                    if (holder.PinnedGifId != 0)
                    {
                        UnpinGif(holder.PinnedGifId);
                        holder.PinnedGifId = 0;
                    }
                    holder.BoundPreview = null;
                    try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                }
            }
            if (_detailHeroImage is not null && ReferenceEquals(_detailHeroImage.Source, entry.Bitmap))
            {
                try { _detailHeroImage.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                _detailHeroItemId = 0;
            }
        }
        entry.StopAndDispose();
    }

    private void InitializeCardsRepeater()
    {
        _cardFactory = new BrowserCardFactory(this);
        CardsRepeater.ItemTemplate = _cardFactory;
        CardsRepeater.ItemsSource = _visibleItems;
    }

    private Border CreateCardElement()
    {
        var cover = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var coverFallbackIcon = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 24,
            Opacity = 0.42,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textSecondaryBrush,
            Visibility = Visibility.Collapsed
        };
        var privacyScrim = CreatePrivacyFrost();
        var statusIcon = new FontIcon
        {
            Glyph = "\uE73E",
            FontSize = 10,
            Foreground = InstalledCheckBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var statusText = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = CoverBadgeTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0, 0, 7),
            Background = CoverBadgeBgBrush,
            Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { statusIcon, statusText }
            }
        };

        // Hover Quick-Action button (bottom-right of cover): + Subscribe / ✓ Apply / % Downloading
        var quickActionIcon = new FontIcon
        {
            Glyph = "\uE710",
            FontSize = 10.5,
            Foreground = CoverBadgeTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var quickActionLabel = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = CoverBadgeTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var quickActionButton = new Button
        {
            Height = 26,
            MinHeight = 26,
            MinWidth = 0,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = QuickActionBgBrush,
            BorderBrush = QuickActionBorderBrush,
            Foreground = CoverBadgeTextBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 7, 7),
            Opacity = 0,
            IsHitTestVisible = false,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { quickActionIcon, quickActionLabel }
            }
        };

        var downloadProgressBar = new Border
        {
            Height = 3,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = _accentBrush,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5),
            RenderTransform = new ScaleTransform { ScaleX = 0 },
            Visibility = Visibility.Collapsed
        };

        var ratingText = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = CoverBadgeTextBrush
        };
        var ratingBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            Background = CoverBadgeBgBrush,
            Visibility = Visibility.Collapsed,
            Child = ratingText
        };

        var selectBox = new CheckBox
        {
            MinWidth = 0,
            MinHeight = 0, Width = 20, Height = 20, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var selectPlate = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Opacity = 0,
            Child = selectBox
        };

        // Full-bleed 1:1 cover tile with UniformToFill (detail drawer preserves Stretch.Uniform).
        var mediaFrame = new Border
        {
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            Background = _coverFallbackBrush,
            Child = new Grid
            {
                Children =
                {
                    coverFallbackIcon, cover, privacyScrim,
                    downloadProgressBar, statusBadge, quickActionButton, ratingBadge, selectPlate
                }
            }
        };

        var titleText = new TextBlock
        {
            FontSize = 12.5,
            LineHeight = 17,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textPrimaryBrush
        };
        var authorText = new TextBlock
        {
            FontSize = 11.5,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textSecondaryBrush
        };
        var metaText = new TextBlock
        {
            FontSize = 11.5,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textSecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);
        var statsText = new TextBlock { Visibility = Visibility.Collapsed };

        var infoBottom = new Grid { ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Bottom };
        infoBottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoBottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        infoBottom.Children.Add(authorText);
        Grid.SetColumn(metaText, 1);
        infoBottom.Children.Add(metaText);

        var infoGrid = new Grid { RowSpacing = 3 };
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        infoGrid.Children.Add(titleText);
        Grid.SetRow(infoBottom, 1);
        infoGrid.Children.Add(infoBottom);

        var infoArea = new Border
        {
            Background = _captionScrimBrush,
            CornerRadius = new CornerRadius(0, 0, 9, 9),
            Height = CardCaptionHeight,
            Padding = new Thickness(8, 6, 8, 6),
            Child = infoGrid
        };

        var rootLayout = new Grid();
        rootLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootLayout.Children.Add(mediaFrame);
        Grid.SetRow(infoArea, 1);
        rootLayout.Children.Add(infoArea);

        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = CardOneThickness,
            Padding = CardOneThickness,
            BorderBrush = _borderHairlineBrush,
            Background = _cardBrush,
            Child = rootLayout
        };

        var holder = new CardHolder
        {
            Root = cardBorder,
            Cover = cover,
            CoverFallbackIcon = coverFallbackIcon,
            PrivacyScrim = privacyScrim,
            StatusBadge = statusBadge,
            StatusIcon = statusIcon,
            StatusText = statusText,
            QuickActionButton = quickActionButton,
            QuickActionIcon = quickActionIcon,
            QuickActionLabel = quickActionLabel,
            DownloadProgressBar = downloadProgressBar,
            RatingBadge = ratingBadge,
            RatingText = ratingText,
            SelectBox = selectBox,
            SelectPlate = selectPlate,
            TitleText = titleText,
            MetaText = metaText,
            AuthorText = authorText,
            StatsText = statsText
        };
        cardBorder.Tag = holder;
        cardBorder.Loaded += (_, _) =>
        {
            if (_isClosed || holder.BoundItem is not { } item) return;
            ApplyCardStateVisuals(holder, item);
            StartCardPreview(holder, item);
            StartAuthorResolve(holder, item, holder.BindGeneration);
        };

        selectBox.Checked += (_, _) => OnCardSelectionChanged(holder, true);
        selectBox.Unchecked += (_, _) => OnCardSelectionChanged(holder, false);

        quickActionButton.Tapped += (_, args) => args.Handled = true;
        quickActionButton.Click += (_, _) => OnCardQuickActionClicked(holder);

        cardBorder.PointerEntered += (_, _) =>
        {
            if (_isClosed || !cardBorder.IsLoaded) return;
            SetCardHover(holder, true);
            if (_motionMode == WorkshopPreviewMotionMode.HoverOnly && holder.BoundItem is not null)
                StartHoverGifTimer(holder);
        };
        cardBorder.PointerExited += (_, _) =>
        {
            if (_isClosed || !cardBorder.IsLoaded) return;
            SetCardHover(holder, false);
            holder.HoverGifTimer?.Stop();
            if (_motionMode == WorkshopPreviewMotionMode.HoverOnly)
            {
                holder.CancelAndDisposeHoverGif(restoreStaticCover: true);
                holder.BoundPreview?.SetPlaying(false);
            }
        };
        cardBorder.Tapped += (_, args) =>
        {
            if (_isClosed || !cardBorder.IsLoaded) return;
            if (IsDescendantOfInteractiveChild(args.OriginalSource as DependencyObject))
                return;
            if (holder.BoundItem is { } item && _ratingFilter.Allows(item.Item.Rating))
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                _ = OpenDetailAsync(item);
            }
        };

        return cardBorder;
    }

    private void OnCardQuickActionClicked(CardHolder holder)
    {
        if (_isClosed || holder.BoundItem is not { } bi || !CanPreview(bi.Item.Rating)) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);

        bool installed = _options.IsLocallyInstalled?.Invoke(bi.Id) == true || bi.Item.IsInstalledOnSteam;
        if (installed)
        {
            if (_options.ResolveLocalProjectPath?.Invoke(bi.Id) is { Length: > 0 } path)
                _options.SwitchWallpaper?.Invoke(path);
            return;
        }
        if (bi.IsCollection)
        {
            OpenCollectionView(bi.Id, bi.Title);
            return;
        }
        if (IsItemQueuedOrSubscribed(bi.Id) || bi.Item.IsSubscribedOnSteam)
            return;

        EnqueueItems([bi], startImmediately: true);
    }

    private void BindCard(CardHolder holder, WorkshopBrowseItem browseItem)
    {
        DetachCardHolder(holder);
        holder.BoundItem = browseItem;

        var item = browseItem.Item;
        holder.TitleText.Text = string.IsNullOrWhiteSpace(item.Title) ? $"#{item.Id}" : item.Title;

        string? author = FriendlyAuthor(browseItem);
        holder.AuthorText.Text = author ?? (browseItem.OwnerSteamId == 0 ? UiText.Get("未知作者") : "");
        AutomationProperties.SetName(holder.SelectBox, UiText.Format($"选择 {holder.TitleText.Text}"));
        string tip = item.ApprovalPercent > 0 ? $"{holder.TitleText.Text} · {item.ApprovalPercent}%" : holder.TitleText.Text;
        ToolTipService.SetToolTip(holder.TitleText, tip);

        var metaParts = new List<string>(2);
        string typeText = LocalizedTypeName(item.WallpaperType);
        if (typeText.Length > 0) metaParts.Add(typeText);
        if (item.FileSizeBytes > 0) metaParts.Add(WallpaperDiskSize.FormatCompact(item.FileSizeBytes));
        holder.MetaText.Text = string.Join(" · ", metaParts);
        holder.StatsText.Text = "";

        ApplyCardStateVisuals(holder, browseItem);

        if (holder.Root.IsLoaded)
        {
            StartCardPreview(holder, browseItem);
            if (author is null) StartAuthorResolve(holder, browseItem, holder.BindGeneration);
        }
    }

    private void StartCardPreview(CardHolder holder, WorkshopBrowseItem browseItem)
    {
        if (_isClosed || !holder.Root.IsLoaded || !CanPreview(browseItem.Item.Rating)
            || holder.LoadCts is not null || holder.BoundPreview is not null) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        holder.LoadCts = cts;
        int gen = holder.BindGeneration;
        _ = LoadCardPreviewAsync(holder, browseItem, gen, cts.Token);
    }

    private void ApplyCardStateVisuals(CardHolder holder, WorkshopBrowseItem browseItem)
    {
        var item = browseItem.Item;
        bool canPreview = CanPreview(item.Rating);
        bool installed = _options.IsLocallyInstalled?.Invoke(item.Id) == true || item.IsInstalledOnSteam;
        bool downloading = IsItemDownloading(item.Id, out double pct);
        bool queued = IsItemQueuedOrSubscribed(item.Id) || item.IsSubscribedOnSteam;

        holder.QuickActionAvailable = canPreview;
        holder.QuickActionAlwaysVisible = false;

        if (installed)
        {
            holder.StatusIcon.Visibility = Visibility.Visible;
            holder.StatusText.Text = UiText.Get("已入库");
            holder.StatusText.Foreground = CoverBadgeTextBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
            holder.DownloadProgressBar.Visibility = Visibility.Collapsed;

            bool hasPath = _options.ResolveLocalProjectPath?.Invoke(item.Id) is { Length: > 0 };
            holder.QuickActionIcon.Glyph = "\uE73E";
            holder.QuickActionIcon.Foreground = InstalledCheckBrush;
            holder.QuickActionIcon.Visibility = Visibility.Visible;
            holder.QuickActionLabel.Text = UiText.Get("应用");
            holder.QuickActionButton.IsEnabled = hasPath;
            NameAction(holder.QuickActionButton, hasPath ? UiText.Get("设为桌面壁纸") : UiText.Get("已入库"));
        }
        else if (downloading)
        {
            int pctInt = (int)Math.Clamp(Math.Round(pct), 0, 100);
            holder.StatusIcon.Visibility = Visibility.Collapsed;
            holder.StatusBadge.Visibility = Visibility.Collapsed;
            holder.DownloadProgressBar.Visibility = Visibility.Visible;
            ((ScaleTransform)holder.DownloadProgressBar.RenderTransform).ScaleX = Math.Clamp(pct / 100.0, 0.0, 1.0);

            holder.QuickActionAlwaysVisible = true;
            holder.QuickActionIcon.Glyph = "\uE896";
            holder.QuickActionIcon.Foreground = _accentBrush;
            holder.QuickActionIcon.Visibility = Visibility.Visible;
            holder.QuickActionLabel.Text = pctInt > 0 ? $"{pctInt}%" : UiText.Get("下载中");
            holder.QuickActionButton.IsEnabled = false;
            NameAction(holder.QuickActionButton, UiText.Get("正在下载"));
        }
        else if (browseItem.IsCollection)
        {
            holder.StatusIcon.Visibility = Visibility.Collapsed;
            holder.StatusText.Text = browseItem.NumChildren is { } nc
                ? UiText.Format($"合集 · {nc}")
                : UiText.Get("合集");
            holder.StatusText.Foreground = CoverBadgeTextBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
            holder.DownloadProgressBar.Visibility = Visibility.Collapsed;

            holder.QuickActionIcon.Glyph = "\uE8B7";
            holder.QuickActionIcon.Foreground = CoverBadgeTextBrush;
            holder.QuickActionIcon.Visibility = Visibility.Visible;
            holder.QuickActionLabel.Text = UiText.Get("展开合集");
            holder.QuickActionButton.IsEnabled = true;
            NameAction(holder.QuickActionButton, UiText.Get("展开合集"));
        }
        else if (queued)
        {
            holder.StatusIcon.Visibility = Visibility.Collapsed;
            holder.StatusText.Text = UiText.Get("队列 / 已订阅");
            holder.StatusText.Foreground = CoverBadgeTextBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
            holder.DownloadProgressBar.Visibility = Visibility.Collapsed;

            holder.QuickActionAvailable = false;
            holder.QuickActionButton.IsEnabled = false;
        }
        else
        {
            holder.StatusIcon.Visibility = Visibility.Collapsed;
            holder.StatusBadge.Visibility = Visibility.Collapsed;
            holder.DownloadProgressBar.Visibility = Visibility.Collapsed;

            holder.QuickActionIcon.Glyph = "\uE710";
            holder.QuickActionIcon.Foreground = CoverBadgeTextBrush;
            holder.QuickActionIcon.Visibility = Visibility.Visible;
            holder.QuickActionLabel.Text = UiText.Get("订阅");
            holder.QuickActionButton.IsEnabled = true;
            NameAction(holder.QuickActionButton, UiText.Get("订阅并下载"));
        }

        // Hide ubiquitous G badge; display non-G ratings on the same unified dark translucent chip.
        if (item.Rating == WallpaperContentRating.Everyone)
        {
            holder.RatingBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            holder.RatingText.Text = RatingLabel(item.Rating);
            holder.RatingText.Foreground = CoverBadgeTextBrush;
            holder.RatingBadge.Visibility = Visibility.Visible;
        }

        PaintCard(holder);
        holder.PrivacyScrim.Visibility = !canPreview
            ? Visibility.Visible
            : Visibility.Collapsed;

        _suppressUiEvents = true;
        try
        {
            holder.SelectBox.IsChecked = _selectedItems.ContainsKey(item.Id);
            holder.SelectBox.IsEnabled = !installed && !queued;
            holder.SelectPlate.Visibility = holder.SelectBox.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnCardSelectionChanged(CardHolder holder, bool isChecked)
    {
        if (_isClosed || !holder.Root.IsLoaded || _suppressUiEvents || holder.BoundItem is null) return;
        int prevCount = _selectedItems.Count;
        ulong id = holder.BoundItem.Id;
        if (isChecked) _selectedItems[id] = holder.BoundItem;
        else _selectedItems.Remove(id);
        if ((prevCount == 0) != (_selectedItems.Count == 0))
        {
            foreach (var h in _realizedCards)
                if (!_isClosed && h.Root.IsLoaded) PaintCard(h);
        }
        else
        {
            PaintCard(holder);
        }
        UpdateSelectionSummary();
    }

    private void StartHoverGifTimer(CardHolder holder)
    {
        if (holder.HoverGifTimer is null)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            EventHandler<object> handler = (_, _) =>
            {
                timer.Stop();
                if (_isClosed || _isHidden || !holder.Root.IsLoaded || !holder.Hovered || _motionMode != WorkshopPreviewMotionMode.HoverOnly)
                    return;
                if (holder.BoundPreview is { IsAnimatedGif: true })
                {
                    holder.BoundPreview.SetPlaying(true);
                }
                else if (holder.BoundPreview is { SourceIsGif: true, IsAnimatedGif: false }
                    && holder.BoundItem is { } item
                    && holder.HoverGifPreview is null)
                {
                    _ = LoadHoverGifOnDemandAsync(holder, item, holder.BindGeneration);
                }
            };
            timer.Tick += handler;
            holder.HoverGifTimer = timer;
            holder.HoverGifTickHandler = handler;
        }
        holder.HoverGifTimer.Stop();
        holder.HoverGifTimer.Start();
    }

    private async Task LoadHoverGifOnDemandAsync(CardHolder holder, WorkshopBrowseItem browseItem, int gen)
    {
        if (_isClosed || _isHidden || _previewDownloader is null || _options.IsLowMemoryMode?.Invoke() == true)
            return;
        if (!CanPreview(browseItem.Item.Rating) || !holder.Hovered || holder.BindGeneration != gen)
            return;

        holder.CancelAndDisposeHoverGif(restoreStaticCover: false);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        holder.HoverGifCts = cts;
        var ct = cts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);

        try
        {
            var dl = await _previewDownloader.DownloadCardPreviewAsync(browseItem.Item.PreviewUrl, ct).ConfigureAwait(false);
            if (dl.Bytes is null || dl.Bytes.Length == 0 || !dl.IsGif
                || _isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
                return;

            DispatcherQueue.TryEnqueue(async () =>
            {
                if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch
                    || ct.IsCancellationRequested || !holder.Hovered || !holder.Root.IsLoaded
                    || holder.BindGeneration != gen || _motionMode != WorkshopPreviewMotionMode.HoverOnly
                    || !CanPreview(browseItem.Item.Rating))
                    return;

                InMemoryRandomAccessStream? stream = null;
                try
                {
                    var bmp = new BitmapImage
                    {
                        DecodePixelHeight = 320,
                        DecodePixelType = DecodePixelType.Physical,
                        AutoPlay = true
                    };
                    stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(dl.Bytes.AsBuffer());
                    if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !holder.Hovered || holder.BindGeneration != gen)
                    {
                        stream.Dispose();
                        return;
                    }
                    await stream.FlushAsync();
                    stream.Seek(0);
                    await bmp.SetSourceAsync(stream);
                    if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !holder.Hovered || holder.BindGeneration != gen)
                    {
                        stream.Dispose();
                        return;
                    }

                    var entry = new BoundedPreviewEntry(stream)
                    {
                        Bitmap = bmp,
                        IsAnimatedGif = true,
                        SourceIsGif = true,
                        AccountedBytes = dl.Bytes.Length
                    };
                    stream = null;
                    holder.HoverGifPreview = entry;
                    holder.Cover.Source = bmp;
                    entry.SetPlaying(true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    stream?.Dispose();
                    System.Diagnostics.Debug.WriteLine($"WorkshopBrowser hover GIF skipped ({browseItem.Id}): {ex.GetType().Name}");
                }
            });
        }
        catch (OperationCanceledException) { }
    }

    private void DetachCardHolder(CardHolder holder)
    {
        ResetCardHover(holder);
        holder.CancelLoads();
        holder.DisposeHoverGifTimer();
        if (holder.PinnedGifId != 0)
        {
            UnpinGif(holder.PinnedGifId);
            holder.PinnedGifId = 0;
        }
        holder.BoundPreview = null;
        holder.BoundItem = null;
        holder.CoverFallbackIcon.Visibility = Visibility.Collapsed;
        try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private void PinGif(ulong id)
    {
        _pinnedGifCounts.TryGetValue(id, out int count);
        _pinnedGifCounts[id] = count + 1;
        if (count == 0) _previewCache?.SetPinned(id, true);
    }

    private void UnpinGif(ulong id)
    {
        if (!_pinnedGifCounts.TryGetValue(id, out int count)) return;
        if (count <= 1)
        {
            _pinnedGifCounts.Remove(id);
            _previewCache?.SetPinned(id, false);
        }
        else
        {
            _pinnedGifCounts[id] = count - 1;
        }
    }

    private void ApplyMotionModeToRealizedCards()
    {
        var playbackMode = ToPlaybackMode(_motionMode);
        if (playbackMode == WorkshopPreviewPlaybackMode.Off)
        {
            // Cancel in-flight card loads and detach live Image.Source BEFORE cache evicts/disposes GIF backing streams (prevents 0xc000027b).
            foreach (var holder in _realizedCards)
            {
                if (holder.BoundPreview is { IsAnimatedGif: true })
                {
                    holder.CancelPreviewLoad();
                    if (holder.PinnedGifId != 0) { UnpinGif(holder.PinnedGifId); holder.PinnedGifId = 0; }
                    try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                    holder.BoundPreview.SetPlaying(false);
                    holder.BoundPreview = null;
                }
                else if (holder.BoundPreview is null && holder.LoadCts is not null)
                {
                    holder.CancelPreviewLoad();
                }
            }
            _previewCache?.SetPlaybackMode(WorkshopPreviewPlaybackMode.Off);
            return;
        }

        _previewCache?.SetPlaybackMode(playbackMode);
        bool playAll = playbackMode == WorkshopPreviewPlaybackMode.All;
        foreach (var holder in _realizedCards)
        {
            if (!holder.Root.IsLoaded || _isClosed) continue;
            if (playAll && holder.BoundPreview is { SourceIsGif: true, IsAnimatedGif: false } && holder.BoundItem is { } gifItem)
            {
                holder.CancelPreviewLoad();
                holder.BoundPreview = null;
                PurgePreviewEntries([gifItem.Id]);
                StartCardPreview(holder, gifItem);
            }
            else
            {
                holder.BoundPreview?.SetPlaying(playAll);
            }
        }
    }

    private void StopAllHoverGifs()
    {
        foreach (var holder in _realizedCards)
        {
            holder.CancelAndDisposeHoverGif(restoreStaticCover: !_isHidden && !_isClosed);
            holder.BoundPreview?.SetPlaying(false);
        }
    }

    private void ResetCoverFailureTracking()
    {
        _coverPageEpoch++;
        _coverAttemptedCount = 0;
        _coverSucceededCount = 0;
        _coverFailedCount = 0;
        HideDiagnosticBanner(WorkshopErrorCodes.CdnUnavailable);
    }

    private void RecordCoverOutcome(int epoch, bool succeeded)
    {
        if (_isClosed || epoch != _coverPageEpoch) return;
        _coverAttemptedCount++;
        if (succeeded)
        {
            _coverSucceededCount++;
            return;
        }
        _coverFailedCount++;
        if (_cdnBannerDismissedForEpoch == epoch) return;

        bool massFailure = (_coverAttemptedCount >= 4 && _coverFailedCount * 10 >= _coverAttemptedCount * 6)
            || (_coverSucceededCount == 0 && _coverFailedCount >= 3);
        if (massFailure)
        {
            var diag = WorkshopDiagnostics.CdnUnavailable(_coverFailedCount, _coverAttemptedCount);
            ShowDiagnosticBanner(diag, UiText.Get("重试"), RetryCurrentCovers);
        }
    }

    private void RetryCurrentCovers()
    {
        if (_isClosed) return;
        ResetCoverFailureTracking();
        foreach (var holder in _realizedCards)
        {
            if (!holder.Root.IsLoaded || holder.BoundItem is not { } item || holder.BoundPreview is not null)
                continue;
            holder.CancelLoads();
            holder.CoverFallbackIcon.Visibility = Visibility.Collapsed;
            StartCardPreview(holder, item);
        }
    }

    private async Task LoadCardPreviewAsync(CardHolder holder, WorkshopBrowseItem browseItem, int gen, CancellationToken ct)
    {
        if (_isClosed || ct.IsCancellationRequested || _previewCache is null || _previewDownloader is null) return;
        ulong id = browseItem.Id;
        int pageEpoch = _coverPageEpoch;
        bool hasPreviewUrl = !string.IsNullOrWhiteSpace(browseItem.Item.PreviewUrl);

        var entry = await _previewCache.GetOrLoadAsync(
            id,
            token => FetchAndDecodeCardPreviewAsync(browseItem.Item, token),
            ct);

        if (_isClosed || ct.IsCancellationRequested || holder.BindGeneration != gen)
            return;
        if (!holder.Root.IsLoaded || !CanPreview(browseItem.Item.Rating))
        {
            holder.CancelLoads();
            return;
        }
        if (entry is null)
        {
            if (hasPreviewUrl)
            {
                holder.CoverFallbackIcon.Visibility = Visibility.Visible;
                RecordCoverOutcome(pageEpoch, succeeded: false);
            }
            return;
        }
        if (!WorkshopPreviewCachePolicy.CanBindPreview(entry.IsDisposed, entry.IsAnimatedGif, ToPlaybackMode(_motionMode)))
        {
            holder.CancelPreviewLoad();
            return;
        }

        holder.CoverFallbackIcon.Visibility = Visibility.Collapsed;
        RecordCoverOutcome(pageEpoch, succeeded: true);
        holder.BoundPreview = entry;
        if (entry.IsAnimatedGif)
        {
            holder.PinnedGifId = id;
            PinGif(id);
            entry.SetPlaying(_motionMode == WorkshopPreviewMotionMode.All);
        }
        holder.Cover.Source = entry.Bitmap;
    }

    private async Task<WorkshopPreviewLoadResult<BoundedPreviewEntry>?> FetchAndDecodeCardPreviewAsync(
        WorkshopRemoteItem item,
        CancellationToken ct)
    {
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        if (_isClosed || _isHidden || ct.IsCancellationRequested || _previewDownloader is null) return null;
        var dl = await _previewDownloader.DownloadCardPreviewAsync(item.PreviewUrl, ct).ConfigureAwait(false);
        if (dl.RejectedOversize)
            _previewCache?.RecordOversizeRejection();
        if (dl.Bytes is null || dl.Bytes.Length == 0 || _isClosed || _isHidden
            || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
            return null;

        bool lowMem = _options.IsLowMemoryMode?.Invoke() == true;
        int decodeHeight = lowMem ? WorkshopPreviewCacheLimits.DefaultLowMemoryDecodeHeight : 320;

        var tcs = new TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration ctRegistration = default;
        if (ct.CanBeCanceled)
        {
            try
            {
                ctRegistration = ct.Register(static state => ((TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?>)state!).TrySetResult(null), tcs);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
        using var _ = ctRegistration;
        if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return null;
        bool enqueued = DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch
                || ct.IsCancellationRequested || !CanPreview(item.Rating))
            {
                tcs.TrySetResult(null);
                return;
            }
            // HoverOnly decodes static covers on initial page load and lazily upgrades on 200ms hover (zero idle GIF streams).
            // Only All mode eagerly retains animated GIF streams, strictly capped below MaxActiveGifStreams.
            bool allowGifStream = dl.IsGif
                && !lowMem
                && _motionMode == WorkshopPreviewMotionMode.All
                && (_pinnedGifCounts.Count + _inFlightGifDecodes) < WorkshopPreviewCacheLimits.DefaultMaxActiveGifStreams;
            if (allowGifStream) _inFlightGifDecodes++;
            InMemoryRandomAccessStream? retainedStream = null;
            try
            {
                var bmp = new BitmapImage
                {
                    DecodePixelHeight = decodeHeight,
                    DecodePixelType = DecodePixelType.Physical,
                    AutoPlay = allowGifStream && _motionMode == WorkshopPreviewMotionMode.All
                };

                if (allowGifStream)
                {
                    retainedStream = new InMemoryRandomAccessStream();
                    await retainedStream.WriteAsync(dl.Bytes.AsBuffer());
                    if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !CanPreview(item.Rating))
                    {
                        retainedStream.Dispose();
                        retainedStream = null;
                        tcs.TrySetResult(null);
                        return;
                    }
                    await retainedStream.FlushAsync();
                    if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !CanPreview(item.Rating))
                    {
                        retainedStream.Dispose();
                        retainedStream = null;
                        tcs.TrySetResult(null);
                        return;
                    }
                    retainedStream.Seek(0);
                    await bmp.SetSourceAsync(retainedStream);
                }
                else
                {
                    using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(dl.Bytes);
                    if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !CanPreview(item.Rating))
                    {
                        tcs.TrySetResult(null);
                        return;
                    }
                    await bmp.SetSourceAsync(ras);
                }

                if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !CanPreview(item.Rating))
                {
                    retainedStream?.Dispose();
                    tcs.TrySetResult(null);
                    return;
                }

                long decodedW = Math.Max(decodeHeight, bmp.PixelWidth);
                long decodedH = Math.Max(decodeHeight, bmp.PixelHeight);
                long decodedFrameBytes = decodedW * decodedH * 4L;
                // Animated GIFs hold multi-frame native WIC/D2D surfaces plus the retained stream; budget realistically to cap native PM.
                long nativeEstimate = allowGifStream
                    ? Math.Max(decodedFrameBytes * 6L, dl.Bytes.Length * 4L)
                    : decodedFrameBytes;
                long accounted = dl.Bytes.Length + nativeEstimate;
                var entry = new BoundedPreviewEntry(retainedStream)
                {
                    Bitmap = bmp,
                    IsAnimatedGif = allowGifStream,
                    SourceIsGif = dl.IsGif,
                    AccountedBytes = accounted
                };
                retainedStream = null;
                if (!tcs.TrySetResult(new WorkshopPreviewLoadResult<BoundedPreviewEntry>(entry, accounted, allowGifStream)))
                    entry.StopAndDispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                retainedStream?.Dispose();
                System.Diagnostics.Debug.WriteLine($"WorkshopBrowser preview decode skipped ({item.Id}): {ex.GetType().Name}");
                tcs.TrySetResult(null);
            }
            finally
            {
                if (allowGifStream) _inFlightGifDecodes = Math.Max(0, _inFlightGifDecodes - 1);
            }
        });
        if (!enqueued) return null;
        return await tcs.Task.ConfigureAwait(false);
    }

    private void RebuildVisibleItems()
    {
        var sizeFilter = BuildFileSizeFilter();
        var filtered = new List<WorkshopBrowseItem>(_rawPageItems.Count);
        foreach (var browseItem in _rawPageItems)
        {
            if (!_ratingFilter.Allows(browseItem.Item.Rating)) continue;
            if (_hideLocallyInstalled && (_options.IsLocallyInstalled?.Invoke(browseItem.Id) == true || browseItem.Item.IsInstalledOnSteam))
                continue;
            if (sizeFilter is { IsRestricted: true } && browseItem.Item.FileSizeBytes > 0 && !sizeFilter.Matches(browseItem.Item.FileSizeBytes))
                continue;
            filtered.Add(browseItem);
        }

        _visibleItems.Clear();
        foreach (var item in filtered)
            _visibleItems.Add(item);

        if (_visibleItems.Count == 0)
        {
            ClearErrorEmptyState();
            ShowEmptyState(
                UiText.Get("未找到符合条件的壁纸"),
                UiText.Get("可尝试放宽左侧筛选、切换排序，或检查年龄分级过滤。"),
                showBrowserFallback: false);
        }
        else
        {
            ClearErrorEmptyState();
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            CardsScrollViewer.Visibility = Visibility.Visible;
        }

        if (_currentPageData is not null)
            UpdateStatusAndPagination(_currentPageData);
        UpdateSelectionSummary();
    }

    private void UpdateStatusAndPagination(WorkshopBrowsePage page)
    {
        bool isFallback = page.BackendSource == WorkshopSearchBackend.NativeSteamUgc
            || (page.DowngradeReasons & WorkshopDowngradeReason.HttpCircuitFallbackToNative) != 0;
        BackendBadgeBorder.Visibility = isFallback ? Visibility.Visible : Visibility.Collapsed;
        if (isFallback) BackendBadgeText.Text = UiText.Get("已回退本地接口");

        string backendLabel = page.BackendSource switch
        {
            WorkshopSearchBackend.HttpSsr => UiText.Get("Web SSR"),
            WorkshopSearchBackend.HttpDetailsApi => UiText.Get("详情 API"),
            WorkshopSearchBackend.NativeSteamUgc => UiText.Get("Steam 本地"),
            WorkshopSearchBackend.UserWebApi => UiText.Get("个人 API Key"),
            WorkshopSearchBackend.SessionCache => UiText.Get("会话缓存"),
            _ => UiText.Get("工坊接口")
        };

        RenderContextHeader(page);
        int visible = _visibleItems.Count;
        int rawCount = _rawPageItems.Count;
        uint totalMatching = page.TotalMatching;
        bool hasLocalFilter = visible != rawCount || page.IsClientFiltered || (_minSizeBytes is > 0) || (_maxSizeBytes is > 0);
        ResultSummaryText.Text = hasLocalFilter
            ? UiText.Format($"显示 {visible} / 本页 {rawCount} · 共 {totalMatching:N0}")
            : UiText.Format($"共 {totalMatching:N0} 项");
        uint effectiveSize = page.EffectivePageSize;
        string pageSizeLabel = UiText.Format($"{effectiveSize} 条/页");
        ToolTipService.SetToolTip(ResultSummaryText, $"{backendLabel} · {pageSizeLabel}");

        if (page.DowngradeReasons != WorkshopDowngradeReason.None || !string.IsNullOrWhiteSpace(page.DowngradeNotice))
        {
            DowngradeNoticeBadge.Visibility = Visibility.Visible;
            DowngradeNoticeText.Text = UiText.Get("已降级");
            ToolTipService.SetToolTip(DowngradeNoticeBadge, FormatDowngradeNotice(page.DowngradeReasons));
        }
        else
        {
            DowngradeNoticeBadge.Visibility = Visibility.Collapsed;
        }

        uint totalPages = page.TotalPages;
        PrevPageButton.IsEnabled = page.HasPreviousPage;
        NextPageButton.IsEnabled = page.HasNextPage;
        PageJumpInput.Text = page.Page.ToString(CultureInfo.InvariantCulture);
        PageTotalText.Text = totalPages > 0 ? $"/ {totalPages:N0}" : "/ —";
        ToolTipService.SetToolTip(PageTotalText, pageSizeLabel);
    }

    private void RefreshRealizedCardStates()
    {
        foreach (var holder in _realizedCards)
        {
            if (!_isClosed && holder.Root.IsLoaded && holder.BoundItem is { } bi)
                ApplyCardStateVisuals(holder, bi);
        }
    }

    private void PrevPageButton_Click(object sender, RoutedEventArgs e) => GoToRelativePage(-1);
    private void NextPageButton_Click(object sender, RoutedEventArgs e) => GoToRelativePage(1);

    private void GoToRelativePage(int delta)
    {
        if (_currentPageData is null || _isSearching) return;
        if (delta < 0 && !_currentPageData.HasPreviousPage) return;
        if (delta > 0 && !_currentPageData.HasNextPage) return;
        uint target = delta < 0 ? Math.Max(1u, _currentPageData.Page - 1u) : _currentPageData.Page + 1u;
        _ = ExecuteBrowseAsync(BuildCurrentQuery(target), pushHistory: false);
    }

    private void PageJumpInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _currentPageData is null) return;
        e.Handled = true;
        if (uint.TryParse(PageJumpInput.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint target))
        {
            uint maxPage = Math.Max(1u, _currentPageData.TotalPages);
            target = Math.Clamp(target, 1u, Math.Min(maxPage, WorkshopPagination.MaxPageNumber));
            _ = ExecuteBrowseAsync(BuildCurrentQuery(target), pushHistory: false);
        }
        else
        {
            PageJumpInput.Text = _currentPageData.Page.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void DetachPreviewElements(IReadOnlyCollection<ulong> ids)
    {
        if (ids.Count == 0) return;
        var idSet = ids as IReadOnlySet<ulong> ?? ids.ToHashSet();
        foreach (var holder in _realizedCards)
        {
            if (holder.BoundItem is { } bi && idSet.Contains(bi.Id))
            {
                holder.CancelLoads();
                if (holder.PinnedGifId != 0) { UnpinGif(holder.PinnedGifId); holder.PinnedGifId = 0; }
                holder.BoundPreview = null;
                try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            }
        }
    }

    private void PurgePreviewEntries(IEnumerable<ulong> ids) =>
        _previewCache?.RemoveItems(ids);

    private void ClearCardsForHide()
    {
        foreach (var holder in _realizedCards.ToArray())
            DetachCardHolder(holder);
        // Clearing _visibleItems lets ItemsRepeater recycle realized cards back into _cardFactory._pool
        // so reopen reuses existing XAML/DComp card subtrees instead of creating ~30 brand-new WinRT trees.
        _visibleItems.Clear();
        _realizedCards.Clear();
        _pinnedGifCounts.Clear();
        _previewCache?.Clear();
    }

    private void DisposeCardsAndPreviewCache()
    {
        ClearCardsForHide();
        CardsRepeater.ItemsSource = null;
        // Never set CardsRepeater.ItemTemplate = null (WinUI 3 throws ArgumentException("ItemTemplate")).
        _cardFactory?.Clear();
        _previewCache?.Dispose();
        _previewCache = null;
        _previewDownloader?.Dispose();
        _previewDownloader = null;
    }
}
