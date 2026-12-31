using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Classification;
using WallArchivist.Controls;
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
        string? Resolution,
        long FileSizeBytes,
        WallpaperContentRating Rating,
        ulong Subscriptions,
        uint VotesUp,
        uint VotesDown,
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
    private int _lastHiddenInstalledCount;
    private int _lastHiddenLocalOtherCount;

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
            item.Resolution,
            item.FileSizeBytes,
            item.Rating,
            item.Subscriptions,
            item.VotesUp,
            item.VotesDown,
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
        _lastHiddenInstalledCount = 0;
        _lastHiddenLocalOtherCount = 0;
    }

    private void InitializeCardsRepeater()
    {
        _cardFactory = new BrowserCardFactory(this);
        CardsRepeater.Layout = _cardsLayout;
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
            Height = 30,
            MinHeight = 30,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = _panelSubtleBrush,
            BorderBrush = _borderHairlineBrush,
            Foreground = _textPrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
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
            Height = 30,
            MinHeight = 30,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = QuickActionBgBrush,
            BorderBrush = QuickActionBorderBrush,
            Foreground = CoverBadgeTextBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            VerticalContentAlignment = VerticalAlignment.Center,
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

        // 30x30 transparent hit wrapper with centered 18x18 visual checkbox inside (no cover rating chip).
        var selectBox = new CheckBox
        {
            Style = (Style)Root.Resources["WsCardSelectCheckBoxStyle"]
        };
        var selectPlate = new Border
        {
            Width = 30,
            Height = 30,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4),
            Background = _transparentBrush,
            BorderThickness = CardZeroThickness,
            Padding = CardZeroThickness,
            Opacity = 0,
            IsHitTestVisible = false,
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
                    downloadProgressBar, statusBadge, quickActionButton, selectPlate
                }
            }
        };

        var titleText = new TextBlock
        {
            FontSize = 13,
            LineHeight = 18,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = _textPrimaryBrush
        };
        var authorDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
            Visibility = Visibility.Collapsed
        };
        var authorText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 17,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var authorCluster = new Grid { VerticalAlignment = VerticalAlignment.Center };
        authorCluster.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        authorCluster.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        authorCluster.Children.Add(authorDot);
        Grid.SetColumn(authorText, 1);
        authorCluster.Children.Add(authorText);

        var specText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 17,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(specText, FontNumeralAlignment.Tabular);

        var ratingTokenText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 17,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        var line1Trailing = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { specText, ratingTokenText }
        };

        // Line 1 (identity): {Author} left (CharacterEllipsis) · {Type Res} right + trailing non-G inline rating ink token.
        var line1Grid = new Grid { ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        line1Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line1Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line1Grid.Children.Add(authorCluster);
        Grid.SetColumn(line1Trailing, 1);
        line1Grid.Children.Add(line1Trailing);

        // Line 2 (metrics): 2 fixed Tabular slots (1*:Auto) via MetricFormat / CardMetricSlot.
        // Slot 0: "3.6万 订阅  94%" (approval in its own Run after 8px gap, VoteCount>=10 gate, no dot).
        // Slot 1: "21.0 MB" (right-aligned). No group-best highlight ink and no 3px bars on browser grid cards.
        var subsSlot = new CardMetricSlot(TextAlignment.Left, fontSize: 12, lineHeight: 17);
        var approvalGapRun = new Run { FontSize = 12 };
        var approvalRun = new Run { FontSize = 12, FontWeight = FontWeights.Normal, Foreground = _textPrimaryBrush };
        subsSlot.TextBlock.Inlines.Add(approvalGapRun);
        subsSlot.TextBlock.Inlines.Add(approvalRun);

        var sizeSlot = new CardMetricSlot(TextAlignment.Right, fontSize: 12, lineHeight: 17);

        var line2Grid = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        line2Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line2Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line2Grid.Children.Add(subsSlot.TextBlock);
        Grid.SetColumn(sizeSlot.TextBlock, 1);
        line2Grid.Children.Add(sizeSlot.TextBlock);

        var infoGrid = new Grid { RowSpacing = 3 };
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.Children.Add(titleText);
        Grid.SetRow(line1Grid, 1);
        infoGrid.Children.Add(line1Grid);
        Grid.SetRow(line2Grid, 2);
        infoGrid.Children.Add(line2Grid);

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
            SelectBox = selectBox,
            SelectPlate = selectPlate,
            TitleText = titleText,
            SpecText = specText,
            RatingTokenText = ratingTokenText,
            SubsSlot = subsSlot,
            ApprovalGapRun = approvalGapRun,
            ApprovalRun = approvalRun,
            SizeSlot = sizeSlot,
            AuthorDot = authorDot,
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
        cardBorder.RightTapped += (_, args) =>
        {
            if (IsClosingOrHidden || !cardBorder.IsLoaded || holder.BoundItem is not { OwnerSteamId: > 0 } bi) return;
            args.Handled = true;
            ShowCardContextMenu(cardBorder, bi);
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
        bool showCreatorDot = _currentMode == WorkshopBrowseMode.MultiAuthor
            && _creatorViewMode == WorkshopCreatorViewMode.Combined
            && browseItem.OwnerSteamId != 0;
        holder.AuthorDot.Visibility = showCreatorDot ? Visibility.Visible : Visibility.Collapsed;
        if (showCreatorDot)
            holder.AuthorDot.Fill = GetCreatorHueBrush(browseItem.OwnerSteamId);
        string selectName = UiText.Format($"选择 {holder.TitleText.Text}");
        if (!string.Equals(holder.LastSelectBoxName, selectName, StringComparison.Ordinal))
        {
            holder.LastSelectBoxName = selectName;
            AutomationProperties.SetName(holder.SelectBox, selectName);
        }
        var subs = MetricFormat.Subs(item.Subscriptions, item.HasSubscriptionCount);
        var approval = MetricFormat.Approval(item.VotesUp, item.VotesDown, item.HasVoteCounts);
        var size = MetricFormat.Size(item.FileSizeBytes);

        string tip = approval.HasValue
            ? $"{holder.TitleText.Text} · {approval.Tooltip}"
            : (!string.IsNullOrEmpty(approval.Tooltip) ? $"{holder.TitleText.Text} ({approval.Tooltip})" : holder.TitleText.Text);
        if (!string.Equals(holder.LastTitleTip, tip, StringComparison.Ordinal))
        {
            holder.LastTitleTip = tip;
            ToolTipService.SetToolTip(holder.TitleText, tip);
        }

        // Line 1 right: "{Type} {CompactRes}" (e.g. "场景 4K", space-separated, no dot).
        string specText = FormatCardSpec(item);
        holder.SpecText.Text = specText;
        holder.SpecText.Visibility = specText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Line 2 Slot 0 (1*): "3.6万 订阅  94%" (approval in its own Run after 8px gap, VoteCount>=10 gate, no dot).
        string? subsAndApprovalTip = !string.IsNullOrEmpty(subs.Tooltip) && !string.IsNullOrEmpty(approval.Tooltip)
            ? $"{subs.Tooltip} · {approval.Tooltip}"
            : (!string.IsNullOrEmpty(subs.Tooltip) ? subs.Tooltip : (!string.IsNullOrEmpty(approval.Tooltip) ? approval.Tooltip : null));
        holder.SubsSlot.Apply(subs, _textPrimaryBrush, _textSecondaryBrush, tooltipOverride: subsAndApprovalTip);
        holder.ApprovalGapRun.Text = subs.HasValue && approval.HasValue ? "  " : "";
        holder.ApprovalRun.Text = approval.HasValue ? approval.Number : "";
        holder.ApprovalRun.Foreground = _textPrimaryBrush;

        // Line 2 Slot 1 (Auto, right-aligned): "21.0 MB" (no group-best highlight ink, no 3px bars).
        holder.SizeSlot.Apply(size, _textPrimaryBrush, _textSecondaryBrush);

        ApplyCardStateVisuals(holder, browseItem);

        if (holder.Root.IsLoaded)
        {
            StartCardPreview(holder, browseItem);
            if (author is null) StartAuthorResolve(holder, browseItem, holder.BindGeneration);
        }
    }

    private static string FormatCardSpec(WorkshopRemoteItem item)
    {
        string typeText = LocalizedTypeName(item.WallpaperType);
        string? rawRes = item.Resolution;
        if (string.IsNullOrWhiteSpace(rawRes) && item.Tags is { Length: > 0 })
            rawRes = WorkshopSubscriptions.ExtractTypeAndResolution(item.Tags).Resolution;
        string resText = FormatCardResolution(rawRes);
        if (typeText.Length > 0 && resText.Length > 0) return $"{typeText} {resText}";
        return typeText.Length > 0 ? typeText : resText;
    }

    private static string FormatCardResolution(string? rawResolution)
    {
        if (string.IsNullOrWhiteSpace(rawResolution)) return "";
        string trimmed = rawResolution.Trim();
        string compact = trimmed.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        if (compact is "3840x2160" or "2160p" or "4k" or "uhd") return "4K";
        if (compact is "2560x1440" or "1440p" or "2k" or "qhd") return "2K";
        if (compact is "1920x1080" or "1080p" or "fhd") return "1080p";
        if (compact is "1280x720" or "720p" or "hd") return "720p";
        if (compact.Contains("otherresolution", StringComparison.Ordinal)) return "";
        if (compact.Contains("dynamic", StringComparison.Ordinal)) return UiText.IsEnglish ? "Dynamic" : "动态";
        if (compact.Contains("ultrawide", StringComparison.Ordinal) || compact is "2560x1080" or "3440x1440") return "21:9";
        if (compact.Contains("triple", StringComparison.Ordinal)) return UiText.IsEnglish ? "Triple" : "三屏";
        if (compact.Contains("dual", StringComparison.Ordinal)) return UiText.IsEnglish ? "Dual" : "双屏";
        if (compact.Contains("portrait", StringComparison.Ordinal) || compact is "1080x1920" or "1440x2560" or "2160x3840")
        {
            if (compact.Contains("2160", StringComparison.Ordinal)) return UiText.IsEnglish ? "9:16 4K" : "竖屏 4K";
            if (compact.Contains("1440", StringComparison.Ordinal)) return UiText.IsEnglish ? "9:16 2K" : "竖屏 2K";
            return UiText.IsEnglish ? "Portrait" : "竖屏";
        }
        return trimmed;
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

        // Inline non-G rating ink token at the end of Line 1 (no cover rating chip; G hidden).
        CardMetricSlot.ApplyRatingToken(
            holder.RatingTokenText,
            MetricFormat.WorkshopRatingToken(item.Rating),
            _glassControls.RatingAdultInk,
            _glassControls.RatingMatureInk);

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

        PaintCard(holder);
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

    private void RebuildVisibleItems(bool forceReset = false)
    {
        var sizeFilter = BuildFileSizeFilter();
        var filterResult = WorkshopBrowseSessionHelper.FilterVisibleItemsWithCounts(
            _rawPageItems,
            _ratingFilter,
            _hideLocallyInstalled,
            _options.IsLocallyInstalled,
            sizeFilter);
        var filtered = filterResult.Visible;
        _lastHiddenInstalledCount = filterResult.HiddenInstalledCount;
        _lastHiddenLocalOtherCount = filterResult.HiddenOtherCount;

        var activeIds = new HashSet<ulong>(filtered.Count);
        foreach (var item in filtered)
            activeIds.Add(item.Id);
        // Cancel stale off-page downloads immediately so fresh searches never queue behind abandoned Explore/previous-page fetches.
        _previewCache?.CancelInFlightExcept(activeIds);

        if (forceReset)
        {
            _visibleItems.ReplaceAll(filtered);
            _visibleItemStamps.Clear();
            _visibleItemStamps.EnsureCapacity(filtered.Count);
            for (int i = 0; i < filtered.Count; i++)
                _visibleItemStamps.Add(CaptureVisibleCardStamp(filtered[i]));
        }
        else
        {
            // Incremental LIS-guided diff is kept ONLY for same-page local-filter toggles (§1.1).
            var sync = GalleryCollectionSync.Sync(
                _visibleItems,
                _visibleItemStamps,
                filtered,
                BuildVisibleCardKey,
                CaptureVisibleCardStamp);
            if (sync.RequiresReset)
            {
                _visibleItems.ReplaceAll(filtered);
                _visibleItemStamps.Clear();
                _visibleItemStamps.EnsureCapacity(filtered.Count);
                for (int i = 0; i < filtered.Count; i++)
                    _visibleItemStamps.Add(CaptureVisibleCardStamp(filtered[i]));
            }
        }

        if (_visibleItems.Count == 0 && _currentMode != WorkshopBrowseMode.MultiAuthor)
        {
            ClearErrorEmptyState();
            ShowEmptyState(
                UiText.Get("未找到符合条件的壁纸"),
                UiText.Get("可尝试放宽左侧筛选、切换排序，或检查年龄分级过滤。"),
                showBrowserFallback: false);
        }
        else if (_visibleItems.Count > 0)
        {
            ClearErrorEmptyState();
            EmptyCreatorRescueRow.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            CardsScrollViewer.Visibility = Visibility.Visible;
        }

        if (_currentPageData is not null && _currentMode != WorkshopBrowseMode.MultiAuthor)
            UpdateStatusAndPagination(_currentPageData);
        UpdateSelectionSummary();
    }

    private void RefreshRealizedCardStates()
    {
        if (IsClosingOrHidden) return;
        foreach (var holder in _realizedCards)
        {
            if (!IsClosingOrHidden && holder.Root.IsLoaded && holder.BoundItem is { } bi)
                ApplyCardStateVisuals(holder, bi);
        }
        RefreshScreenshotCandidateStates();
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
