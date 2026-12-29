using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private readonly record struct WorkshopVisibleCardStamp(
        ulong Id,
        string? Title,
        string? PreviewUrl,
        string? WallpaperType,
        long FileSizeBytes,
        WallpaperContentRating Rating,
        int ApprovalPercent,
        bool IsInstalledOnSteam,
        bool IsSubscribedOnSteam,
        ulong OwnerSteamId,
        string? CreatorName,
        bool IsCollection,
        uint? NumChildren);

    private readonly HashSet<CardHolder> _realizedCards = [];
    private readonly List<WorkshopVisibleCardStamp> _visibleItemStamps = [];
    private BrowserCardFactory? _cardFactory;

    private static string BuildVisibleCardKey(WorkshopBrowseItem item) =>
        item.Id.ToString(CultureInfo.InvariantCulture);

    private static WorkshopVisibleCardStamp CaptureVisibleCardStamp(WorkshopBrowseItem browseItem)
    {
        var item = browseItem.Item;
        return new WorkshopVisibleCardStamp(
            browseItem.Id,
            item.Title,
            item.PreviewUrl,
            item.WallpaperType,
            item.FileSizeBytes,
            item.Rating,
            item.ApprovalPercent,
            item.IsInstalledOnSteam,
            item.IsSubscribedOnSteam,
            browseItem.OwnerSteamId,
            browseItem.CreatorName,
            browseItem.IsCollection,
            browseItem.NumChildren);
    }

    private void ClearVisibleItems()
    {
        _visibleItems.Clear();
        _visibleItemStamps.Clear();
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
        // Zero-timer, zero-animation shared-brush placeholder while cover loads (clearly distinct from blank glass).
        var coverLoadingPlate = new Border
        {
            Background = _coverLoadingBrush,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = new FontIcon
            {
                Glyph = "\uEB9F",
                FontSize = 22,
                Opacity = 0.24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = _textSecondaryBrush
            }
        };
        var coverFallbackIcon = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 24,
            Opacity = 0.48,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textSecondaryBrush,
            Visibility = Visibility.Collapsed
        };
        var retryIcon = new FontIcon
        {
            Glyph = "\uE72C",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        var retryLabel = new TextBlock
        {
            Text = UiText.Get("重试"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var coverRetryButton = new Button
        {
            Height = 24,
            MinHeight = 24,
            MinWidth = 0,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = _panelSubtleBrush,
            BorderBrush = _borderHairlineBrush,
            Foreground = _textPrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { retryIcon, retryLabel }
            }
        };
        NameAction(coverRetryButton, UiText.Get("重试"));
        var coverRetryOverlay = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Children =
            {
                new FontIcon
                {
                    Glyph = "\uEB9F",
                    FontSize = 22,
                    Opacity = 0.58,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = _textSecondaryBrush
                },
                coverRetryButton
            }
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
            FontSize = 11,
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
            FontSize = 11,
            Foreground = CoverBadgeTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var quickActionLabel = new TextBlock
        {
            FontSize = 12,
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
            FontSize = 11,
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
                    coverLoadingPlate, coverFallbackIcon, cover, coverRetryOverlay, privacyScrim,
                    downloadProgressBar, statusBadge, quickActionButton, ratingBadge, selectPlate
                }
            }
        };

        var titleText = new TextBlock
        {
            FontSize = 13,
            LineHeight = 17,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textPrimaryBrush
        };
        var authorText = new TextBlock
        {
            FontSize = 12,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textSecondaryBrush
        };
        var metaText = new TextBlock
        {
            FontSize = 12,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textSecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);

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
            CoverLoadingPlate = coverLoadingPlate,
            CoverRetryOverlay = coverRetryOverlay,
            CoverRetryButton = coverRetryButton,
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
            AuthorText = authorText
        };
        cardBorder.Tag = holder;
        cardBorder.Loaded += (_, _) =>
        {
            if (IsClosingOrHidden || holder.BoundItem is not { } item) return;
            ApplyCardStateVisuals(holder, item);
            StartCardPreview(holder, item);
            StartAuthorResolve(holder, item, holder.BindGeneration);
        };

        selectBox.Checked += (_, _) => OnCardSelectionChanged(holder, true);
        selectBox.Unchecked += (_, _) => OnCardSelectionChanged(holder, false);

        quickActionButton.Tapped += (_, args) => args.Handled = true;
        quickActionButton.Click += (_, _) => OnCardQuickActionClicked(holder);

        coverRetryButton.Tapped += (_, args) => args.Handled = true;
        coverRetryButton.Click += (_, _) => RetrySingleCardCover(holder);

        cardBorder.PointerEntered += (_, _) =>
        {
            if (IsClosingOrHidden || !cardBorder.IsLoaded) return;
            SetCardHover(holder, true);
            if (_motionMode == WorkshopPreviewMotionMode.HoverOnly && holder.BoundItem is not null)
                StartHoverGifTimer(holder);
        };
        cardBorder.PointerExited += (_, _) =>
        {
            if (IsClosingOrHidden || !cardBorder.IsLoaded) return;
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
            if (IsClosingOrHidden || !cardBorder.IsLoaded) return;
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
        if (IsClosingOrHidden || holder.BoundItem is not { } bi || !CanPreview(bi.Item.Rating)) return;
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
        string selectName = UiText.Format($"选择 {holder.TitleText.Text}");
        if (!string.Equals(holder.LastSelectBoxName, selectName, StringComparison.Ordinal))
        {
            holder.LastSelectBoxName = selectName;
            AutomationProperties.SetName(holder.SelectBox, selectName);
        }
        string tip = item.ApprovalPercent > 0 ? $"{holder.TitleText.Text} · {item.ApprovalPercent}%" : holder.TitleText.Text;
        if (!string.Equals(holder.LastTitleTip, tip, StringComparison.Ordinal))
        {
            holder.LastTitleTip = tip;
            ToolTipService.SetToolTip(holder.TitleText, tip);
        }

        string typeText = LocalizedTypeName(item.WallpaperType);
        string sizeText = item.FileSizeBytes > 0 ? WallpaperDiskSize.FormatCompact(item.FileSizeBytes) : "";
        holder.MetaText.Text = typeText.Length > 0 && sizeText.Length > 0
            ? $"{typeText} · {sizeText}"
            : (typeText.Length > 0 ? typeText : sizeText);

        ApplyCardStateVisuals(holder, browseItem);

        if (holder.Root.IsLoaded)
        {
            StartCardPreview(holder, browseItem);
            if (author is null) StartAuthorResolve(holder, browseItem, holder.BindGeneration);
        }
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
            SetCardQuickActionName(holder, hasPath ? UiText.Get("设为桌面壁纸") : UiText.Get("已入库"));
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
            SetCardQuickActionName(holder, UiText.Get("正在下载"));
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
            SetCardQuickActionName(holder, UiText.Get("展开合集"));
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
            SetCardQuickActionName(holder, UiText.Get("订阅并下载"));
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

    private static void SetCardQuickActionName(CardHolder holder, string label)
    {
        if (string.Equals(holder.LastQuickActionName, label, StringComparison.Ordinal))
            return;
        holder.LastQuickActionName = label;
        NameAction(holder.QuickActionButton, label);
    }

    private void OnCardSelectionChanged(CardHolder holder, bool isChecked)
    {
        if (IsClosingOrHidden || !holder.Root.IsLoaded || _suppressUiEvents || holder.BoundItem is null) return;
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

    private void DetachCardHolder(CardHolder holder)
    {
        ResetCardHover(holder);
        holder.CancelLoads();
        holder.DisposeHoverGifTimer();
        if (holder.PinnedPreviewId != 0)
        {
            UnpinPreview(holder.PinnedPreviewId);
            holder.PinnedPreviewId = 0;
        }
        holder.BoundPreview = null;
        holder.BoundItem = null;
        SetCardCoverState(holder, CoverLoadState.Idle);
        try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private void RebuildVisibleItems()
    {
        var sizeFilter = BuildFileSizeFilter();
        var filtered = WorkshopBrowseSessionHelper.FilterVisibleItems(
            _rawPageItems,
            _ratingFilter,
            _hideLocallyInstalled,
            _options.IsLocallyInstalled,
            sizeFilter);

        var activeIds = new HashSet<ulong>(filtered.Count);
        foreach (var item in filtered)
            activeIds.Add(item.Id);
        // Cancel stale off-page downloads immediately so fresh searches never queue behind abandoned Explore/previous-page fetches.
        _previewCache?.CancelInFlightExcept(activeIds);

        // Sync _visibleItems incrementally via LIS-guided diff so local filter toggles
        // (HideInstalled, rating, size) keep surviving realized cards & decoded covers intact.
        var sync = GalleryCollectionSync.Sync(
            _visibleItems,
            _visibleItemStamps,
            filtered,
            BuildVisibleCardKey,
            CaptureVisibleCardStamp);
        if (sync.RequiresReset)
        {
            _visibleItems.Clear();
            _visibleItemStamps.Clear();
            _visibleItemStamps.EnsureCapacity(filtered.Count);
            foreach (var item in filtered)
            {
                _visibleItems.Add(item);
                _visibleItemStamps.Add(CaptureVisibleCardStamp(item));
            }
        }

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
        if (IsClosingOrHidden) return;
        foreach (var holder in _realizedCards)
        {
            if (!IsClosingOrHidden && holder.Root.IsLoaded && holder.BoundItem is { } bi)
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
                if (holder.PinnedPreviewId != 0) { UnpinPreview(holder.PinnedPreviewId); holder.PinnedPreviewId = 0; }
                holder.BoundPreview = null;
                SetCardCoverState(holder, CoverLoadState.Idle);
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
        _cardFactory?.ClearPooledCoverSources();
        // Clearing _visibleItems lets ItemsRepeater recycle realized cards back into _cardFactory._pool
        // so reopen reuses existing XAML/DComp card subtrees instead of creating ~30 brand-new WinRT trees.
        ClearVisibleItems();
        _pinnedPreviewCounts.Clear();
        _previewCache?.Clear();
        _realizedCards.Clear();
        _diskCache?.FlushNow();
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
        _diskCache?.Dispose();
        _diskCache = null;
        try { _coverDecodeGate.Dispose(); } catch (ObjectDisposedException) { }
    }
}
