using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private Image? _detailHeroImage;
    private TextBlock? _detailTitleText;
    private Button? _detailAuthorButton;
    private StackPanel? _detailStatsHost;
    private StackPanel? _detailExtraPreviewsHost;
    private TextBlock? _detailDescText;
    private Border? _detailChildrenSection;
    private StackPanel? _detailChildrenHost;
    private StackPanel? _detailTagsHost;
    private Button? _detailPrimaryActionBtn;
    private Button? _detailSecondaryLocalBtn;
    private Button? _detailOpenPageBtn;
    private Button? _detailCopyLinkBtn;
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
            Content = new FontIcon { Glyph = "\uE711", FontSize = 11.5 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0)
        };
        closeBtn.Click += (_, _) => CloseDetailDrawer();
        Grid.SetColumn(closeBtn, 1);
        ((Grid)header.Child).Children.Add(closeBtn);
        root.Children.Add(header);

        // Scrollable detail body
        _detailHeroImage = new Image { Stretch = Stretch.UniformToFill, Height = 178 };
        var heroFrame = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = _coverFallbackBrush,
            Child = _detailHeroImage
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
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = _textPrimaryBrush
        };

        _detailAuthorButton = new Button
        {
            Padding = new Thickness(0, 2, 6, 2),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Foreground = _accentBrush,
            FontSize = 12
        };
        _detailAuthorButton.Click += (_, _) =>
        {
            if (_activeDetailItem is { OwnerSteamId: > 0 } bi)
                OpenAuthorView(bi.OwnerSteamId, bi.CreatorName);
        };

        _detailStatsHost = new StackPanel { Spacing = 5 };

        _detailDescText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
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
            Spacing = 10,
            Padding = new Thickness(12, 10, 12, 14),
            Children =
            {
                heroFrame,
                extraScroll,
                _detailTitleText,
                _detailAuthorButton,
                _detailStatsHost,
                new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = _borderHairlineBrush,
                    Background = _panelSubtleBrush,
                    Padding = new Thickness(9, 8, 9, 8),
                    Child = _detailDescText
                },
                _detailChildrenSection,
                new StackPanel
                {
                    Spacing = 5,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = UiText.Get("标签（点击加入筛选，右键排除）"),
                            FontSize = 11.5,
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
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);

        // Bottom actions footer
        _detailPrimaryActionBtn = new Button
        {
            Height = 34,
            CornerRadius = new CornerRadius(7),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Content = UiText.Get("订阅并下载")
        };
        _detailPrimaryActionBtn.Click += (_, _) => OnDetailPrimaryAction();

        _detailSecondaryLocalBtn = new Button
        {
            Height = 30,
            CornerRadius = new CornerRadius(6),
            Content = UiText.Get("本地目录"),
            Visibility = Visibility.Collapsed
        };
        _detailSecondaryLocalBtn.Click += (_, _) =>
        {
            if (_activeDetailItem is { } bi && _options.ResolveLocalProjectPath?.Invoke(bi.Id) is { Length: > 0 } path)
                (_options.OpenWallpaperLocation ?? WallpaperItem.OpenWallpaperLocation)(path);
        };

        _detailOpenPageBtn = new Button
        {
            Height = 30,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = UiText.Get("打开工坊页")
        };
        _detailOpenPageBtn.Click += (_, _) =>
        {
            if (_activeDetailItem is { } bi)
                _ = Launcher.LaunchUriAsync(new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={bi.Id}"));
        };

        _detailCopyLinkBtn = new Button
        {
            Height = 30,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = UiText.Get("复制链接")
        };
        _detailCopyLinkBtn.Click += (_, _) =>
        {
            if (_activeDetailItem is not { } bi) return;
            var pkg = new DataPackage();
            pkg.SetText($"https://steamcommunity.com/sharedfiles/filedetails/?id={bi.Id}");
            Clipboard.SetContent(pkg);
            _options.ShowToast?.Invoke(UiText.Get("已复制链接"), $"#{bi.Id}");
        };

        var secondaryRow = new Grid { ColumnSpacing = 6 };
        secondaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secondaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secondaryRow.Children.Add(_detailOpenPageBtn);
        Grid.SetColumn(_detailCopyLinkBtn, 1);
        secondaryRow.Children.Add(_detailCopyLinkBtn);

        var footer = new Border
        {
            Padding = new Thickness(12, 9, 12, 11),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = _borderHairlineBrush,
            Child = new StackPanel
            {
                Spacing = 6,
                Children = { _detailPrimaryActionBtn, _detailSecondaryLocalBtn, secondaryRow }
            }
        };
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        DetailDrawerHost.Children.Add(root);
    }

    private void UpdateDetailDrawerTheme()
    {
        if (_detailTitleText is not null) _detailTitleText.Foreground = _textPrimaryBrush;
        if (_detailAuthorButton is not null) _detailAuthorButton.Foreground = _accentBrush;
        if (_detailDescText is not null) _detailDescText.Foreground = _textSecondaryBrush;
    }

    private async Task OpenDetailByIdAsync(ulong workshopId)
    {
        if (_isClosed || workshopId == 0) return;
        _activeDetailItem = null;
        ReleaseDetailHeroResources();
        ShowDetailDrawerShell();
        CancelDetailLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _detailCts = cts;
        try
        {
            var detail = await _options.Gateway.GetItemDetailAsync(
                workshopId,
                includeAdditionalPreviews: true,
                includeLongDescription: true,
                includeChildren: true,
                cts.Token);
            if (_isClosed || cts.IsCancellationRequested || detail is null) return;
            if (!_ratingFilter.Allows(detail.Item.Rating))
            {
                CloseDetailDrawer();
                _options.ShowToast?.Invoke(UiText.Get("已按分级拦截"), UiText.Get("该壁纸超出当前允许的年龄分级。"));
                return;
            }
            _activeDetailItem = detail;
            BindDetail(detail);
            _ = LoadDetailHeroAsync(detail.Id, detail.Item.PreviewUrl, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && _detailDescText is not null)
                _detailDescText.Text = FormatFriendlyError(ex);
        }
    }

    private async Task OpenDetailAsync(WorkshopBrowseItem browseItem)
    {
        if (_isClosed) return;
        ReleaseDetailHeroResources();
        _activeDetailItem = browseItem;
        ShowDetailDrawerShell();
        BindDetail(browseItem);

        CancelDetailLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _detailCts = cts;
        _ = LoadDetailHeroAsync(browseItem.Id, browseItem.Item.PreviewUrl, cts.Token);

        try
        {
            var enriched = await _options.Gateway.GetItemDetailAsync(
                browseItem.Id,
                includeAdditionalPreviews: true,
                includeLongDescription: true,
                includeChildren: true,
                cts.Token);
            if (_isClosed || cts.IsCancellationRequested || enriched is null || _activeDetailItem?.Id != browseItem.Id)
                return;
            _activeDetailItem = enriched;
            BindDetail(enriched);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop detail fetch skipped ({browseItem.Id}): {ex.GetType().Name}");
        }
    }

    private void ShowDetailDrawerShell()
    {
        _detailDrawerOpen = true;
        if (_isNarrowViewport)
            ShowDetailDrawerOverlay();
        else
            UpdateResponsiveLayout(Root.ActualWidth);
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
        var item = detail.Item;
        if (_detailTitleText is not null)
            _detailTitleText.Text = string.IsNullOrWhiteSpace(item.Title) ? $"#{item.Id}" : item.Title;

        if (_detailAuthorButton is not null)
        {
            string? author = !string.IsNullOrWhiteSpace(detail.CreatorName)
                ? detail.CreatorName
                : (item.OwnerSteamId != 0 ? _options.GetCachedAuthorName?.Invoke(item.OwnerSteamId) : null);
            if (!string.IsNullOrWhiteSpace(author))
            {
                _detailAuthorButton.Content = UiText.Format($"作者：{author}");
                _detailAuthorButton.Visibility = Visibility.Visible;
            }
            else if (item.OwnerSteamId != 0)
            {
                _detailAuthorButton.Content = UiText.Format($"作者 {item.OwnerSteamId}");
                _detailAuthorButton.Visibility = Visibility.Visible;
            }
            else
            {
                _detailAuthorButton.Visibility = Visibility.Collapsed;
            }
        }

        if (_detailStatsHost is not null)
        {
            _detailStatsHost.Children.Clear();
            string sizeStr = item.FileSizeBytes > 0 ? WallpaperDiskSize.FormatCompact(item.FileSizeBytes) : UiText.Get("大小未知");
            string updated = detail.UpdatedUtc?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";
            AddStatRow(UiText.Get("规格"), string.Join(" · ", new[] { LocalizedTypeName(item.WallpaperType), item.Resolution ?? "", sizeStr }.Where(s => s.Length > 0)));
            AddStatRow(UiText.Get("口碑"), UiText.Format($"{item.ApprovalPercent}% 好评（+{item.VotesUp:N0} / -{item.VotesDown:N0}）"));
            AddStatRow(UiText.Get("热度"), UiText.Format($"{item.Subscriptions:N0} 订阅 · {item.Favorites:N0} 收藏"));
            AddStatRow(UiText.Get("更新"), updated);
        }

        if (_detailDescText is not null)
        {
            string rawDesc = !string.IsNullOrWhiteSpace(detail.LongDescription) ? detail.LongDescription : item.CleanDescription;
            string cleaned = WorkshopSubscriptions.CleanWorkshopDescription(rawDesc, maxLength: 1600);
            _detailDescText.Text = string.IsNullOrWhiteSpace(cleaned) ? UiText.Get("暂无简介") : cleaned;
        }

        if (_detailExtraPreviewsHost is not null)
        {
            _detailExtraPreviewsHost.Children.Clear();
            foreach (var extra in detail.Previews.Take(8))
            {
                var btn = new Button
                {
                    Height = 28,
                    Padding = new Thickness(8, 0, 8, 0),
                    CornerRadius = new CornerRadius(6),
                    FontSize = 11,
                    Background = _panelSubtleBrush,
                    BorderBrush = _borderHairlineBrush,
                    BorderThickness = new Thickness(1),
                    Content = extra.Kind == WorkshopPreviewKind.YouTubeVideo
                        ? UiText.Get("视频预览")
                        : UiText.Get("附加预览")
                };
                btn.Click += (_, _) =>
                {
                    if (extra.Kind == WorkshopPreviewKind.Image && !string.IsNullOrWhiteSpace(extra.Url))
                        _ = LoadDetailHeroAsync(detail.Id, extra.Url, _detailCts?.Token ?? _windowCts.Token);
                    else if (!string.IsNullOrWhiteSpace(extra.Url) && Uri.TryCreate(extra.Url, UriKind.Absolute, out var uri))
                        _ = Launcher.LaunchUriAsync(uri);
                };
                _detailExtraPreviewsHost.Children.Add(btn);
            }
        }

        if (_detailChildrenSection is not null && _detailChildrenHost is not null)
        {
            _detailChildrenHost.Children.Clear();
            if (detail.Children.Count > 0 || detail.IsCollection)
            {
                _detailChildrenSection.Visibility = Visibility.Visible;
                int count = detail.Children.Count;
                var openCollectionBtn = new Button
                {
                    Height = 28,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    CornerRadius = new CornerRadius(6),
                    FontSize = 11.5,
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
            var rowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            int perRow = 0;
            foreach (string tag in item.Tags.Take(16))
            {
                if (perRow >= 3)
                {
                    _detailTagsHost.Children.Add(rowPanel);
                    rowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                    perRow = 0;
                }
                string captured = tag;
                var chip = new Button
                {
                    Style = (Style)Root.Resources["WsChipButtonStyle"],
                    Background = _panelSubtleBrush,
                    BorderBrush = _borderHairlineBrush,
                    Foreground = _textPrimaryBrush,
                    Content = captured
                };
                chip.Click += (_, _) =>
                {
                    _includedTags.Add(captured);
                    UpdateTagButtonVisual(captured);
                    _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
                };
                chip.RightTapped += (_, args) =>
                {
                    args.Handled = true;
                    _includedTags.Remove(captured);
                    _excludedTags.Add(captured);
                    UpdateTagButtonVisual(captured);
                    _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
                };
                rowPanel.Children.Add(chip);
                perRow++;
            }
            if (rowPanel.Children.Count > 0)
                _detailTagsHost.Children.Add(rowPanel);
        }

        bool installed = _options.IsLocallyInstalled?.Invoke(item.Id) == true || item.IsInstalledOnSteam;
        if (_detailPrimaryActionBtn is not null && _detailSecondaryLocalBtn is not null)
        {
            if (installed)
            {
                _detailPrimaryActionBtn.Content = UiText.Get("设为壁纸");
                _detailPrimaryActionBtn.IsEnabled = _options.ResolveLocalProjectPath?.Invoke(item.Id) is { Length: > 0 };
                _detailSecondaryLocalBtn.Visibility = Visibility.Visible;
            }
            else
            {
                bool queued = IsItemQueuedOrSubscribed(item.Id) || item.IsSubscribedOnSteam;
                _detailPrimaryActionBtn.Content = queued ? UiText.Get("已加入队列") : UiText.Get("订阅并下载");
                _detailPrimaryActionBtn.IsEnabled = !queued;
                _detailSecondaryLocalBtn.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void AddStatRow(string label, string value)
    {
        if (_detailStatsHost is null) return;
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = _textSecondaryBrush });
        var valBlock = new TextBlock { Text = value, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = _textPrimaryBrush };
        Grid.SetColumn(valBlock, 1);
        grid.Children.Add(valBlock);
        _detailStatsHost.Children.Add(grid);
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
        BindDetail(bi);
    }

    private async Task LoadDetailHeroAsync(ulong itemId, string? rawUrl, CancellationToken ct)
    {
        if (_isClosed || _detailHeroImage is null || _previewDownloader is null) return;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            ReleaseDetailHeroResources();
            return;
        }

        var dl = await _previewDownloader.DownloadDetailPreviewAsync(rawUrl, ct);
        if (dl.RejectedOversize)
            _previewCache?.RecordOversizeRejection();
        if (dl.Bytes is null || dl.Bytes.Length == 0 || _isClosed || ct.IsCancellationRequested) return;

        try
        {
            using var ms = new MemoryStream(dl.Bytes, writable: false);
            using var ras = ms.AsRandomAccessStream();
            var bmp = new BitmapImage
            {
                DecodePixelWidth = 680,
                DecodePixelType = DecodePixelType.Physical,
                AutoPlay = false
            };
            await bmp.SetSourceAsync(ras);
            if (_isClosed || ct.IsCancellationRequested) return;

            long accounted = dl.Bytes.Length + (680L * 382L * 4L);
            var heroEntry = new BoundedPreviewEntry(null)
            {
                Bitmap = bmp,
                IsAnimatedGif = false,
                AccountedBytes = accounted
            };
            ReleaseDetailHeroResources();
            _detailHeroItemId = itemId;
            _detailHeroImage.Source = bmp;
            _previewCache?.SetDetailHero(itemId, heroEntry, accounted);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop detail hero skipped: {ex.GetType().Name}");
        }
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
        if (_detailHeroImage is not null)
        {
            try { _detailHeroImage.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
        if (_detailHeroItemId != 0)
        {
            _detailHeroItemId = 0;
            _previewCache?.ClearDetailHero();
        }
    }
}
