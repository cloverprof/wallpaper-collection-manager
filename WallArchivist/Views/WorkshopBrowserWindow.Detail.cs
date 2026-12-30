using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private Image? _detailHeroImage;
    private Border? _detailHeroFrame;
    private double? _detailHeroAspect;
    private TextBlock? _detailTitleText;
    private Button? _detailAuthorButton;
    private Button? _detailAddCreatorButton;
    private Grid? _detailStatsHost;
    private Border? _detailErrorBadge;
    private TextBlock? _detailErrorCodeText;
    private Button? _detailRetryBtn;
    private ulong _detailLastFailedId;
    private ScrollViewer? _detailScroller;
    private Border? _detailScrollFadeMask;
    private readonly LinearGradientBrush _detailScrollFadeBrush = new()
    {
        StartPoint = new(0.5, 0),
        EndPoint = new(0.5, 1),
        GradientStops =
        {
            new GradientStop { Offset = 0 },
            new GradientStop { Offset = 1 }
        }
    };
    private Border? _detailFrost;
    private readonly Dictionary<string, Button> _detailTagButtons = new(StringComparer.OrdinalIgnoreCase);
    private StackPanel? _detailExtraPreviewsHost;
    private TextBlock? _detailDescText;
    private Border? _detailChildrenSection;
    private StackPanel? _detailChildrenHost;
    private StackPanel? _detailTagsHost;
    private Button? _detailPrimaryActionBtn;
    private Button? _detailSecondaryLocalBtn;
    private Button? _detailOpenPageBtn;
    private Button? _detailCopyLinkBtn;
    private Button? _detailCopyShareBtn;
    private CancellationTokenSource? _detailCts;
    private ulong _detailHeroItemId;

    private void InitializeDetailDrawer()
    {
        var root = new Grid { RowSpacing = 0 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header bar
        var header = new Border
        {
            Padding = new Thickness(12, 8, 8, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = _borderHairlineBrush,
            Child = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = GridLength.Auto }
                },
                Children =
                {
                    new TextBlock
                    {
                        Text = UiText.Get("壁纸详情"),
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = _textPrimaryBrush
                    }
                }
            }
        };
        var closeBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
            Width = 30,
            Height = 30,
            MinWidth = 30,
            MinHeight = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0)
        };
        NameAction(closeBtn, UiText.Get("关闭"));
        closeBtn.Click += (_, _) => CloseDetailDrawer();
        Grid.SetColumn(closeBtn, 1);
        ((Grid)header.Child).Children.Add(closeBtn);
        root.Children.Add(header);

        // Scrollable detail body (Uniform preserves 1:1 / 16:9 / portrait originals with zero cropping)
        _detailHeroImage = new Image { Stretch = Stretch.Uniform };
        _detailFrost = CreatePrivacyFrost();
        _detailHeroImage.Loaded += (_, _) =>
        {
            if (!IsClosingOrHidden && _detailDrawerOpen && _activeDetailItem is { } detail && _mediaCts is null)
                ShowDetailMedia(detail);
        };
        var heroFrame = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 140,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1), BorderBrush = _borderHairlineBrush,
            Background = _coverFallbackBrush,
            Child = new Grid { Children = { _detailHeroImage, _detailFrost } }
        };
        _detailHeroFrame = heroFrame;
        heroFrame.SizeChanged += (_, e) =>
        {
            if (IsClosingOrHidden || e.NewSize.Width < 1) return;
            UpdateDetailHeroHeight(e.NewSize.Width);
        };

        _detailExtraPreviewsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var extraScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _detailExtraPreviewsHost
        };

        _detailTitleText = new TextBlock
        {
            FontSize = 18,
            LineHeight = 24,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Foreground = _textPrimaryBrush
        };

        _detailAuthorButton = new Button
        {
            MinHeight = 30,
            Padding = new Thickness(0, 2, 6, 2),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = _accentBrush,
            FontSize = 12
        };
        _detailAuthorButton.Click += (_, _) =>
        {
            if (_activeDetailItem is { OwnerSteamId: > 0 } bi)
                OpenAuthorView(bi.OwnerSteamId, FriendlyAuthor(bi));
        };

        _detailAddCreatorButton = new Button
        {
            Width = 32,
            Height = 32,
            MinWidth = 32,
            MinHeight = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = _panelSubtleBrush,
            BorderBrush = _borderHairlineBrush,
            Foreground = _textPrimaryBrush,
            Visibility = Visibility.Collapsed,
            Content = new FontIcon { Glyph = "\uE710", FontSize = 12 }
        };
        NameAction(_detailAddCreatorButton, UiText.Get("加入作者筛选"));
        _detailAddCreatorButton.Click += (_, _) =>
        {
            if (_activeDetailItem is { OwnerSteamId: > 0 } bi)
                AddScopedCreator(bi.OwnerSteamId, FriendlyAuthor(bi), executeImmediately: true);
        };

        var authorRow = new Grid { ColumnSpacing = 6 };
        authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        authorRow.Children.Add(_detailAuthorButton);
        Grid.SetColumn(_detailAddCreatorButton, 1);
        authorRow.Children.Add(_detailAddCreatorButton);

        _detailStatsHost = TwoColumns();

        _detailErrorCodeText = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            IsTextSelectionEnabled = true,
            Foreground = _warnAmberBrush
        };
        _detailErrorBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            BorderThickness = new Thickness(1),
            BorderBrush = _borderHairlineBrush,
            Background = _warnAmberBgBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed,
            Child = _detailErrorCodeText
        };
        _detailRetryBtn = new Button
        {
            Style = (Style)Application.Current.Resources["GlassCompactButtonStyle"],
            Content = UiText.Get("重试"),
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _detailRetryBtn.Click += (_, _) =>
        {
            if (_detailLastFailedId != 0)
                _ = OpenDetailByIdAsync(_detailLastFailedId);
        };

        _detailDescText = new TextBlock
        {
            FontSize = 13,
            LineHeight = 21,
            Margin = new Thickness(0, 2, 0, 2),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Foreground = _textSecondaryBrush
        };

        _detailChildrenHost = new StackPanel { Spacing = 4 };
        _detailChildrenSection = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = _borderHairlineBrush,
            Background = _panelSubtleBrush,
            Padding = new Thickness(9, 8, 9, 8),
            Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock
                    {
                        Text = UiText.Get("合集与依赖子项"),
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = _textPrimaryBrush
                    },
                    _detailChildrenHost
                }
            }
        };

        _detailTagsHost = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };

        var bodyStack = new StackPanel
        {
            Spacing = 9,
            Padding = new Thickness(12, 12, 12, 28),
            Children =
            {
                heroFrame,
                extraScroll,
                _detailTitleText,
                authorRow,
                _detailStatsHost,
                _detailErrorBadge,
                _detailDescText,
                _detailRetryBtn,
                _detailChildrenSection,
                new StackPanel
                {
                    Spacing = 5,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = UiText.Get("标签（点击加入筛选，右键排除）"),
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = _textSecondaryBrush
                        },
                        _detailTagsHost
                    }
                }
            }
        };

        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = bodyStack
        };
        _detailScroller = scroller;
        _detailScrollFadeMask = new Border { Height = 24,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Background = _detailScrollFadeBrush,
            Visibility = Visibility.Collapsed
        };
        scroller.ViewChanged += (_, _) => UpdateDetailScrollFadeVisibility();
        scroller.SizeChanged += (_, _) => UpdateDetailScrollFadeVisibility();
        bodyStack.SizeChanged += (_, _) => UpdateDetailScrollFadeVisibility();

        var bodyHost = new Grid { Children = { scroller, _detailScrollFadeMask } };
        Grid.SetRow(bodyHost, 1);
        root.Children.Add(bodyHost);

        // Verb-grouped symmetric 3-row footer (all gaps 8px, footer padding 12):
        // Row 1: Hero primary CTA (H=36, full width, translucent glass accent with Fresnel rim).
        // Row 2 (1*:1*, navigate): 打开工坊页 | 本地目录 (打开工坊页 spans full width when not installed).
        // Row 3 (1*:1*, copy): 复制链接 | 复制名称 + 工坊号.
        var heroPrimaryStyle = (Style)Application.Current.Resources["GlassHeroPrimaryButtonStyle"];
        var compactButtonStyle = (Style)Application.Current.Resources["GlassCompactButtonStyle"];

        _detailPrimaryActionBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = heroPrimaryStyle,
            Content = UiText.Get("订阅并下载")
        };
        _detailPrimaryActionBtn.Click += (_, _) => OnDetailPrimaryAction();

        _detailOpenPageBtn = new Button
        {
            Style = compactButtonStyle,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = UiText.Get("打开工坊页")
        };
        _detailOpenPageBtn.Click += (_, _) =>
        {
            if (_activeDetailItem is { } bi)
                _ = Launcher.LaunchUriAsync(new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={bi.Id}"));
        };

        _detailSecondaryLocalBtn = new Button
        {
            Style = compactButtonStyle,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = UiText.Get("本地目录"),
            Visibility = Visibility.Collapsed
        };
        _detailSecondaryLocalBtn.Click += (_, _) =>
        {
            if (_activeDetailItem is { } bi && _options.ResolveLocalProjectPath?.Invoke(bi.Id) is { Length: > 0 } path)
                (_options.OpenWallpaperLocation ?? WallpaperItem.OpenWallpaperLocation)(path);
        };

        _detailCopyLinkBtn = new Button
        {
            Style = compactButtonStyle,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = UiText.Get("复制链接")
        };
        _detailCopyLinkBtn.Click += (_, _) =>
        {
            if (_activeDetailItem is not { } bi) return;
            if (WallpaperClipboardHelper.TryCopyText($"https://steamcommunity.com/sharedfiles/filedetails/?id={bi.Id}"))
                _options.ShowToast?.Invoke(UiText.Get("已复制链接"), $"#{bi.Id}");
        };

        _detailCopyShareBtn = new Button
        {
            Style = compactButtonStyle,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = UiText.Get("复制名称 + 工坊号")
        };
        _detailCopyShareBtn.Click += (_, _) =>
        {
            if (_activeDetailItem is not { } bi) return;
            if (WallpaperClipboardHelper.TryCopyWallpaper(bi.Item.Title, bi.Id.ToString(CultureInfo.InvariantCulture), WallpaperCopyKind.TitleAndWorkshopId, out string? copied) && copied is not null)
                _options.ShowToast?.Invoke(UiText.Get("已复制"), copied);
        };

        var navigateRow = new Grid { ColumnSpacing = 8 };
        navigateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        navigateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_detailOpenPageBtn, 0);
        Grid.SetColumnSpan(_detailOpenPageBtn, 2);
        navigateRow.Children.Add(_detailOpenPageBtn);
        Grid.SetColumn(_detailSecondaryLocalBtn, 1);
        navigateRow.Children.Add(_detailSecondaryLocalBtn);

        var copyRow = new Grid { ColumnSpacing = 8 };
        copyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        copyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_detailCopyLinkBtn, 0);
        copyRow.Children.Add(_detailCopyLinkBtn);
        Grid.SetColumn(_detailCopyShareBtn, 1);
        copyRow.Children.Add(_detailCopyShareBtn);

        var footer = new Border
        {
            Background = _panelSubtleBrush,
            Padding = new Thickness(12),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = _borderHairlineBrush,
            Child = new StackPanel
            {
                Spacing = 8,
                Children = { _detailPrimaryActionBtn, navigateRow, copyRow }
            }
        };
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        DetailDrawerHost.Children.Add(root);
    }

    private void UpdateDetailDrawerTheme(SecondaryGlassSurfacePalette palette, bool darkLiveGlass)
    {
        if (_detailTitleText is not null) _detailTitleText.Foreground = _textPrimaryBrush;
        if (_detailAuthorButton is not null) _detailAuthorButton.Foreground = _accentBrush;
        if (_detailAddCreatorButton is not null)
        {
            _detailAddCreatorButton.Background = _panelSubtleBrush;
            _detailAddCreatorButton.BorderBrush = _borderHairlineBrush;
            _detailAddCreatorButton.Foreground = _textPrimaryBrush;
        }
        if (_detailDescText is not null) _detailDescText.Foreground = _textSecondaryBrush;

        var baseColor = ThemeService.Active.IsHighContrast
            ? ThemeService.Brush("BackgroundBrush").Color
            : palette.IsLight
                ? Windows.UI.Color.FromArgb(0xE8, palette.Panel.R, palette.Panel.G, palette.Panel.B)
                : darkLiveGlass
                    ? Windows.UI.Color.FromArgb(0xB8, 0x0B, 0x0E, 0x14)
                    : Windows.UI.Color.FromArgb(0xEB, _panelBrush.Color.R, _panelBrush.Color.G, _panelBrush.Color.B);
        _detailScrollFadeBrush.GradientStops[0].Color = Windows.UI.Color.FromArgb(0, baseColor.R, baseColor.G, baseColor.B);
        _detailScrollFadeBrush.GradientStops[1].Color = baseColor;
    }

    private void UpdateDetailScrollFadeVisibility()
    {
        if (IsClosingOrHidden || _detailScroller is null || _detailScrollFadeMask is null) return;
        bool hasMoreBelow = _detailScroller.ScrollableHeight > 1.0
            && _detailScroller.VerticalOffset < _detailScroller.ScrollableHeight - 2.0;
        _detailScrollFadeMask.Visibility = hasMoreBelow ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task OpenDetailByIdAsync(ulong workshopId)
    {
        if (IsClosingOrHidden || workshopId == 0) return;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        _activeDetailItem = null;
        _detailLastFailedId = workshopId;
        ClearDetailContent();
        if (_detailTitleText is not null) _detailTitleText.Text = UiText.Get("正在加载详情…");
        ReleaseDetailHeroResources();
        ShowDetailDrawerShell();
        CancelDetailLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _detailCts = cts;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var detail = await _options.Gateway.GetItemDetailAsync(
                workshopId,
                includeAdditionalPreviews: true,
                includeLongDescription: true,
                includeChildren: true,
                timeoutCts.Token);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || !Root.IsLoaded || cts.IsCancellationRequested) return;
            if (detail is null || detail.Id != workshopId)
            {
                ShowDetailError(WorkshopDiagnostics.NotFound(1), workshopId);
                return;
            }
            HideDetailError();
            ReconcileRating(detail);
            if (!_ratingFilter.Allows(detail.Item.Rating))
            {
                CloseDetailDrawer();
                _options.ShowToast?.Invoke(UiText.Get("已按分级拦截"), UiText.Get("该壁纸超出当前允许的年龄分级。"));
                return;
            }
            _activeDetailItem = detail;
            BindDetail(detail);
            ShowDetailMedia(detail);
            if (FriendlyAuthor(detail) is null && detail.OwnerSteamId != 0)
                _ = ResolveDetailAuthorAsync(detail, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || IsClosingOrHidden) { }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) && IsClosingOrHidden) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch && Root.IsLoaded && !cts.IsCancellationRequested)
            {
                bool userCanceled = cts.IsCancellationRequested && !timeoutCts.IsCancellationRequested;
                ShowDetailError(WorkshopDiagnostics.Classify(ex, hasUserApiKey: _hasSavedApiKey, isUserCanceled: userCanceled), workshopId);
            }
        }
    }

    private void ShowDetailError(WorkshopDiagnostic diag, ulong workshopId)
    {
        _detailLastFailedId = workshopId;
        if (_detailTitleText is not null) _detailTitleText.Text = diag.Title;
        if (_detailErrorCodeText is not null) _detailErrorCodeText.Text = diag.CodeChipText;
        if (_detailErrorBadge is not null) _detailErrorBadge.Visibility = Visibility.Visible;
        if (_detailDescText is not null) _detailDescText.Text = diag.Message;
        if (_detailRetryBtn is not null) _detailRetryBtn.Visibility = Visibility.Visible;
    }

    private void HideDetailError()
    {
        if (_detailErrorBadge is not null) _detailErrorBadge.Visibility = Visibility.Collapsed;
        if (_detailRetryBtn is not null) _detailRetryBtn.Visibility = Visibility.Collapsed;
    }

    private async Task OpenDetailAsync(WorkshopBrowseItem browseItem)
    {
        if (IsClosingOrHidden || !_ratingFilter.Allows(browseItem.Item.Rating)) return;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        ReleaseDetailHeroResources();
        _activeDetailItem = browseItem;
        ShowDetailDrawerShell();
        BindDetail(browseItem);

        CancelDetailLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _detailCts = cts;
        ShowDetailMedia(browseItem);
        if (FriendlyAuthor(browseItem) is null && browseItem.OwnerSteamId != 0)
            _ = ResolveDetailAuthorAsync(browseItem, cts.Token);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var enriched = await _options.Gateway.GetItemDetailAsync(
                browseItem.Id,
                includeAdditionalPreviews: true,
                includeLongDescription: true,
                includeChildren: true,
                timeoutCts.Token);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || cts.IsCancellationRequested || enriched is null || _activeDetailItem?.Id != browseItem.Id)
                return;
            if (!Root.IsLoaded || enriched.Id != browseItem.Id) return;
            // Enrichment can be less specific than the gallery. Never downgrade a protected item to G.
            if (browseItem.Item.Rating != WallpaperContentRating.Everyone && enriched.Item.Rating == WallpaperContentRating.Everyone)
                enriched = enriched with { Item = enriched.Item with { Rating = browseItem.Item.Rating } };
            if (enriched.Item.Rating != browseItem.Item.Rating)
            {
                ReconcileRating(enriched);
                if (!_ratingFilter.Allows(enriched.Item.Rating))
                {
                    CloseDetailDrawer();
                    return;
                }
            }
            if (enriched.OwnerSteamId == browseItem.OwnerSteamId && FriendlyAuthor(enriched) is null)
                enriched = enriched with { CreatorNameOverride = FriendlyAuthor(browseItem) };
            _activeDetailItem = enriched;
            BindDetail(enriched);
            ShowDetailMedia(enriched);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop detail fetch skipped ({browseItem.Id}): {ex.GetType().Name}");
        }
    }

    private void ShowDetailDrawerShell()
    {
        bool opening = !_detailDrawerOpen;
        _detailDrawerOpen = true;
        _detailScroller?.ChangeView(null, 0, null, true);
        if (_isNarrowViewport)
            ShowDetailDrawerOverlay();
        else
            UpdateResponsiveLayout(Root.ActualWidth);
        if (opening) SlideIn(DetailDrawerCard, 16, 0);
    }

    private void CloseDetailDrawer()
    {
        _detailDrawerOpen = false;
        _activeDetailItem = null;
        CancelDetailLoad();
        ReleaseDetailHeroResources();
        if (_isNarrowViewport && _overlayShowsDetail)
            CloseOverlayDrawer();
        else
            UpdateResponsiveLayout(Root.ActualWidth);
    }

    private void BindDetail(WorkshopBrowseItem detail)
    {
        HideDetailError();
        var item = detail.Item;
        if (_detailTitleText is not null)
            _detailTitleText.Text = string.IsNullOrWhiteSpace(item.Title) ? $"#{item.Id}" : item.Title;

        if (_detailAuthorButton is not null)
        {
            string? author = FriendlyAuthor(detail);
            _detailAuthorButton.Content = new TextBlock
            {
                Text = author is null ? UiText.Get("未知作者") : UiText.Format($"作者：{author}"),
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 286
            };
            _detailAuthorButton.IsEnabled = item.OwnerSteamId != 0;
            _detailAuthorButton.Visibility = author is not null || item.OwnerSteamId != 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_detailAddCreatorButton is not null)
                _detailAddCreatorButton.Visibility = item.OwnerSteamId != 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_detailStatsHost is not null)
        {
            _detailStatsHost.Children.Clear();
            _detailStatsHost.RowDefinitions.Clear();
            string sizeStr = item.FileSizeBytes > 0 ? MetricFormat.Size(item.FileSizeBytes).FullText : UiText.Get("大小未知");
            string updated = detail.UpdatedUtc?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";
            var approvalDisplay = WorkshopDetailFormatting.FormatApproval(item.VotesUp, item.VotesDown, item.HasVoteCounts);
            AddStatRow(UiText.Get("工坊号"), item.Id.ToString(CultureInfo.InvariantCulture));
            AddStatRow(UiText.Get("规格"), string.Join(" · ", new[] { LocalizedTypeName(item.WallpaperType), item.Resolution ?? "" }.Where(s => s.Length > 0)));
            AddStatRow(UiText.Get("大小"), sizeStr);
            AddStatRow(
                UiText.Get("口碑"),
                approvalDisplay.Text,
                valueForeground: approvalDisplay.IsInsufficient ? _textSecondaryBrush : null,
                tooltip: approvalDisplay.IsInsufficient ? approvalDisplay.Tooltip : null);
            AddStatRow(UiText.Get("热度"), UiText.Format($"{item.Subscriptions:N0} 订阅 · {item.Favorites:N0} 收藏"));
            AddStatRow(UiText.Get("更新"), updated);
            AddStatRow(UiText.Get("年龄分级"), RatingLabel(item.Rating));
            SpanTrailingOddCell(_detailStatsHost);
            ApplyDetailRatingTileInk(item.Rating);
        }

        if (_detailDescText is not null)
        {
            string rawDesc = !string.IsNullOrWhiteSpace(detail.LongDescription) ? detail.LongDescription : item.CleanDescription;
            string cleaned = WorkshopSubscriptions.CleanWorkshopDescription(rawDesc, maxLength: 1600);
            _detailDescText.Text = string.IsNullOrWhiteSpace(cleaned) ? UiText.Get("暂无简介") : cleaned;
        }

        if (_detailChildrenSection is not null && _detailChildrenHost is not null)
        {
            _detailChildrenHost.Children.Clear();
            if (detail.Children.Count > 0 || detail.IsCollection)
            {
                _detailChildrenSection.Visibility = Visibility.Visible;
                int count = detail.Children.Count;
                foreach (ulong child in detail.Children.Take(4))
                {
                    var known = _rawPageItems.FirstOrDefault(i => i.Id == child);
                    var jump = new Button
                    {
                        Content = new TextBlock
                        {
                            Text = DisplayName(known?.Title) ?? $"#{child}",
                            FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis
                        },
                        MinHeight = 32,
                        Padding = new Thickness(10, 4, 10, 4),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Background = _panelSubtleBrush, BorderBrush = _borderHairlineBrush, CornerRadius = new CornerRadius(8)
                    };
                    jump.Click += (_, _) => _ = OpenDetailByIdAsync(child);
                    _detailChildrenHost.Children.Add(jump);
                }
                var openCollectionBtn = new Button
                {
                    Style = (Style)Application.Current.Resources["GlassCompactButtonStyle"],
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Content = count > 0 ? UiText.Format($"浏览全部 {count} 个子项") : UiText.Get("展开合集子项")
                };
                openCollectionBtn.Click += (_, _) => OpenCollectionView(detail.Id, item.Title);
                _detailChildrenHost.Children.Add(openCollectionBtn);
            }
            else
            {
                _detailChildrenSection.Visibility = Visibility.Collapsed;
            }
        }

        if (_detailTagsHost is not null)
        {
            _detailTagsHost.Children.Clear();
            _detailTagButtons.Clear();
            var tags = TwoColumns();
            foreach (string tag in item.Tags.Distinct(StringComparer.OrdinalIgnoreCase).Take(16))
            {
                var chip = new Button
                {
                    Style = (Style)Root.Resources["WsChipButtonStyle"],
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                chip.Click += (_, _) => CycleTagState(tag);
                chip.RightTapped += (_, args) =>
                {
                    args.Handled = true;
                    ToggleTagExclude(tag);
                };
                _detailTagButtons[tag] = chip;
                PaintTag(chip, tag);
                ToolTipService.SetToolTip(chip, UiText.Get("单击包含 +，再次点击或右键排除 −"));
                AddCell(tags, chip);
            }
            _detailTagsHost.Children.Add(tags);
        }

        if (_detailCopyShareBtn is not null) _detailCopyShareBtn.IsEnabled = true;
        UpdateDetailActions(detail);
        UpdateDetailScrollFadeVisibility();
    }

    private void UpdateDetailActions(WorkshopBrowseItem detail)
    {
        var item = detail.Item;
        bool installed = _options.IsLocallyInstalled?.Invoke(item.Id) == true || item.IsInstalledOnSteam;
        if (_detailPrimaryActionBtn is not null && _detailSecondaryLocalBtn is not null)
        {
            if (installed)
            {
                _detailPrimaryActionBtn.Content = UiText.Get("设为壁纸");
                _detailPrimaryActionBtn.IsEnabled = _options.ResolveLocalProjectPath?.Invoke(item.Id) is { Length: > 0 };
                _detailSecondaryLocalBtn.Visibility = Visibility.Visible;
                if (_detailOpenPageBtn is not null) Grid.SetColumnSpan(_detailOpenPageBtn, 1);
            }
            else
            {
                bool queued = IsItemQueuedOrSubscribed(item.Id) || item.IsSubscribedOnSteam;
                _detailPrimaryActionBtn.Content = queued ? UiText.Get("已加入队列") : UiText.Get("订阅并下载");
                _detailPrimaryActionBtn.IsEnabled = !queued;
                _detailSecondaryLocalBtn.Visibility = Visibility.Collapsed;
                if (_detailOpenPageBtn is not null) Grid.SetColumnSpan(_detailOpenPageBtn, 2);
            }
        }
    }

    private void ClearDetailContent()
    {
        if (_detailTitleText is not null) _detailTitleText.Text = UiText.Get("壁纸详情");
        HideDetailError();
        if (_detailDescText is not null) _detailDescText.Text = "";
        if (_detailAuthorButton is not null) _detailAuthorButton.Visibility = Visibility.Collapsed;
        if (_detailAddCreatorButton is not null) _detailAddCreatorButton.Visibility = Visibility.Collapsed;
        if (_detailChildrenSection is not null) _detailChildrenSection.Visibility = Visibility.Collapsed;
        if (_detailPrimaryActionBtn is not null) _detailPrimaryActionBtn.IsEnabled = false;
        if (_detailCopyShareBtn is not null) _detailCopyShareBtn.IsEnabled = false;
        if (_detailSecondaryLocalBtn is not null) _detailSecondaryLocalBtn.Visibility = Visibility.Collapsed;
        if (_detailOpenPageBtn is not null) Grid.SetColumnSpan(_detailOpenPageBtn, 2);
        _detailStatsHost?.Children.Clear();
        _detailTagButtons.Clear();
        _detailTagsHost?.Children.Clear();
    }

    private static Grid TwoColumns() => new()
    {
        ColumnSpacing = 6, RowSpacing = 6,
        ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() }
    };

    private static void AddCell(Grid grid, FrameworkElement child)
    {
        int index = grid.Children.Count;
        if (index % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(child, index / 2);
        Grid.SetColumn(child, index % 2);
        grid.Children.Add(child);
    }

    private static void SpanTrailingOddCell(Grid grid)
    {
        int count = grid.Children.Count;
        if (count > 0 && count % 2 == 1 && grid.Children[count - 1] is FrameworkElement last)
            Grid.SetColumnSpan(last, 2);
    }

    private void ApplyDetailRatingTileInk(WallpaperContentRating rating)
    {
        if (_detailStatsHost is null || _detailStatsHost.Children.Count == 0) return;
        var token = MetricFormat.WorkshopRatingToken(rating);
        if (!token.HasValue) return;
        if (_detailStatsHost.Children[_detailStatsHost.Children.Count - 1] is Border { Child: StackPanel { Children.Count: >= 2 } stack }
            && stack.Children[1] is TextBlock valueBlock)
        {
            valueBlock.Foreground = token.Tone == RatingInkTone.Adult
                ? _glassControls.RatingAdultInk
                : _glassControls.RatingMatureInk;
        }
    }

    private void AddStatRow(string label, string value, Brush? valueForeground = null, string? tooltip = null)
    {
        if (_detailStatsHost is null) return;
        var valueBlock = new TextBlock
        {
            Text = string.IsNullOrEmpty(value) ? "—" : value,
            FontSize = 12,
            LineHeight = 18,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Foreground = valueForeground ?? _textPrimaryBrush
        };
        if (!string.IsNullOrWhiteSpace(tooltip))
            ToolTipService.SetToolTip(valueBlock, tooltip);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(valueBlock, FontNumeralAlignment.Tabular);
        AddCell(_detailStatsHost, new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = _panelSubtleBrush, BorderBrush = _borderHairlineBrush,
            BorderThickness = new Thickness(1), Padding = new Thickness(9, 6, 9, 7),
            Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = label, FontSize = 11, Foreground = _textSecondaryBrush },
                    valueBlock
                }
            }
        });
    }

    private void OnDetailPrimaryAction()
    {
        if (_activeDetailItem is not { } bi) return;
        bool installed = _options.IsLocallyInstalled?.Invoke(bi.Id) == true || bi.Item.IsInstalledOnSteam;
        if (installed)
        {
            if (_options.ResolveLocalProjectPath?.Invoke(bi.Id) is { Length: > 0 } path)
                _options.SwitchWallpaper?.Invoke(path);
            return;
        }
        EnqueueItems([bi], startImmediately: true);
        UpdateDetailActions(bi);
    }

    private void CancelDetailLoad()
    {
        if (_detailCts is null) return;
        try { _detailCts.Cancel(); } catch (ObjectDisposedException) { }
        _detailCts.Dispose();
        _detailCts = null;
    }

    private void ReleaseDetailHeroResources()
    {
        _heroUrl = null;
        ++_heroGeneration;
        _mediaCts?.Cancel();
        _mediaCts?.Dispose();
        _mediaCts = null;
        _detailExtraPreviewsHost?.Children.Clear();
        if (_detailFrost is not null) _detailFrost.Visibility = Visibility.Collapsed;
        ClearHeroBitmap();
    }

    private void UpdateDetailHeroHeight(double availableWidth)
    {
        if (_detailHeroFrame is null || availableWidth < 1) return;
        double ratio = _detailHeroAspect is { } a && double.IsFinite(a) && a > 0 ? a : 1.0;
        double targetHeight = Math.Clamp(
            Math.Round(availableWidth * ratio),
            120,
            Math.Max(360, Math.Round(availableWidth * 1.4)));
        if (Math.Abs(_detailHeroFrame.Height - targetHeight) > 0.5)
            _detailHeroFrame.Height = targetHeight;
    }

    private void ClearHeroBitmap()
    {
        _detailHeroAspect = null;
        UnpinDetailHeroCard();
        if (_detailHeroImage is not null)
        {
            try { _detailHeroImage.Source = null; } catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) || ex is COMException or InvalidOperationException) { }
        }
        if (_detailHeroItemId != 0)
        {
            _detailHeroItemId = 0;
            _previewCache?.ClearDetailHero();
        }
    }
}
