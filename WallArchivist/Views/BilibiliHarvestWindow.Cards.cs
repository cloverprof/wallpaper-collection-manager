using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private const int CoverDecodeWidth = 320;

    private readonly Dictionary<HarvestTab, ToggleButton> _tabButtons = new();

    private void RebuildKpiChips(BilibiliHarvestAnalysisSummary s)
    {
        KpiChipsHost.Children.Clear();
        SummaryBanner.Visibility = s.TotalScanned > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (s.TotalScanned == 0) return;

        AddKpiChip(UiText.Format($"壁纸视频 {s.WallpaperVideosFound}"), null, null);
        AddKpiChip(
            UiText.Format($"已匹配 {s.HighConfidenceTotalCount}"),
            Color.FromArgb(255, 22, 163, 74),
            UiText.Format($"工坊 ID {s.DirectIdMatchedCount} · 封面匹配 {s.VisualHighConfidenceCount}"));
        AddKpiChip(UiText.Format($"已在本地 {s.AlreadyOwnedCount}"), Color.FromArgb(255, 14, 165, 233), null);
        AddKpiChip(UiText.Format($"待确认 {s.NeedsReviewCount}"), Color.FromArgb(255, 217, 119, 6), null);
        AddKpiChip(UiText.Format($"非工坊来源 {s.SuspectedFakeCloudOnlyCount}"), Color.FromArgb(255, 220, 38, 38), null);
        AddKpiChip(UiText.Format($"多图合集 {s.SuspectedCompilationCount}"), Color.FromArgb(255, 124, 58, 237), null);
        AddKpiChip(UiText.Format($"已忽略 {s.IgnoredNonWallpaperCount}"), null, null);
    }

    private (SolidColorBrush Bg, SolidColorBrush Border, SolidColorBrush Fg) GetAccentBrushes(Color accent)
    {
        if (_accentBrushes.TryGetValue(accent, out var cached))
            return cached;
        var created = (
            new SolidColorBrush(Color.FromArgb(30, accent.R, accent.G, accent.B)),
            new SolidColorBrush(Color.FromArgb(110, accent.R, accent.G, accent.B)),
            new SolidColorBrush(accent));
        _accentBrushes[accent] = created;
        return created;
    }

    private void AddKpiChip(string label, Color? accent, string? tooltip)
    {
        (SolidColorBrush Bg, SolidColorBrush Border, SolidColorBrush Fg)? pair = accent is { } a ? GetAccentBrushes(a) : null;
        var border = new Border
        {
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = pair?.Bg ?? _cardSubtleBrush,
            BorderBrush = pair?.Border ?? ThemeService.Brush("BorderBrush"),
            Child = new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = pair?.Fg ?? ThemeService.Brush("TextPrimaryBrush")
            }
        };
        if (!string.IsNullOrWhiteSpace(tooltip))
            ToolTipService.SetToolTip(border, tooltip);
        KpiChipsHost.Children.Add(border);
    }

    private void RebuildTabs()
    {
        TabStripHost.Children.Clear();
        _tabButtons.Clear();

        var counts = ComputeTabCounts();
        var order = new[]
        {
            (HarvestTab.HighConfidence, UiText.Format($"已匹配 ({counts[HarvestTab.HighConfidence]})")),
            (HarvestTab.AlreadyOwned, UiText.Format($"已在本地 ({counts[HarvestTab.AlreadyOwned]})")),
            (HarvestTab.NeedsReview, UiText.Format($"待确认 ({counts[HarvestTab.NeedsReview]})")),
            (HarvestTab.SuspectedFakeCloudOnly, UiText.Format($"非工坊来源 ({counts[HarvestTab.SuspectedFakeCloudOnly]})")),
            (HarvestTab.SuspectedCompilation, UiText.Format($"多图合集 ({counts[HarvestTab.SuspectedCompilation]})")),
            (HarvestTab.Unmatched, UiText.Format($"未匹配 ({counts[HarvestTab.Unmatched]})")),
            (HarvestTab.IgnoredNonWallpaper, UiText.Format($"已忽略 ({counts[HarvestTab.IgnoredNonWallpaper]})")),
            (HarvestTab.History, UiText.Format($"清理历史 ({counts[HarvestTab.History]})"))
        };

        foreach (var (tab, text) in order)
        {
            var btn = new ToggleButton
            {
                Content = text,
                Padding = new Thickness(11, 6, 11, 6),
                CornerRadius = new CornerRadius(8),
                FontSize = 12,
                BorderThickness = new Thickness(1),
                Tag = tab
            };
            btn.Click += (_, _) =>
            {
                if (_activeTab == tab)
                {
                    btn.IsChecked = true;
                    return;
                }
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                _activeTab = tab;
                _visibleCardLimit = 60;
                _visibleHistoryLimit = 200;
                UpdateTabVisuals();
                RenderActiveTab();
            };
            _tabButtons[tab] = btn;
            TabStripHost.Children.Add(btn);
        }

        UpdateTabVisuals();
    }

    private void UpdateTabVisuals()
    {
        var primary = ThemeService.Brush("PrimaryBrush");
        var sel = ThemeService.Brush("SelectionBrush");
        var border = ThemeService.Brush("BorderBrush");
        var text = ThemeService.Brush("TextPrimaryBrush");

        foreach (var (tab, btn) in _tabButtons)
        {
            bool active = tab == _activeTab;
            btn.IsChecked = active;
            btn.Background = active ? sel : _transparentBrush;
            btn.BorderBrush = active ? primary : border;
            btn.Foreground = active ? primary : text;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private Dictionary<HarvestTab, int> ComputeTabCounts()
    {
        var dict = new Dictionary<HarvestTab, int>
        {
            [HarvestTab.HighConfidence] = 0,
            [HarvestTab.AlreadyOwned] = 0,
            [HarvestTab.NeedsReview] = 0,
            [HarvestTab.SuspectedFakeCloudOnly] = 0,
            [HarvestTab.SuspectedCompilation] = 0,
            [HarvestTab.Unmatched] = 0,
            [HarvestTab.IgnoredNonWallpaper] = 0,
            [HarvestTab.History] = _coordinator.HistoryStore.LoadEntries().Count
        };

        foreach (var item in _coordinator.Items)
        {
            var tab = MapBucketToTab(item.Bucket);
            dict[tab]++;
        }
        return dict;
    }

    private static HarvestTab MapBucketToTab(BilibiliHarvestBucket bucket) => bucket switch
    {
        BilibiliHarvestBucket.HighConfidence => HarvestTab.HighConfidence,
        BilibiliHarvestBucket.AlreadyOwned => HarvestTab.AlreadyOwned,
        BilibiliHarvestBucket.NeedsReview => HarvestTab.NeedsReview,
        BilibiliHarvestBucket.SuspectedFakeCloudOnly => HarvestTab.SuspectedFakeCloudOnly,
        BilibiliHarvestBucket.SuspectedCompilation => HarvestTab.SuspectedCompilation,
        BilibiliHarvestBucket.Unmatched => HarvestTab.Unmatched,
        _ => HarvestTab.IgnoredNonWallpaper
    };

    private static BilibiliHarvestBucket? MapTabToBucket(HarvestTab tab) => tab switch
    {
        HarvestTab.HighConfidence => BilibiliHarvestBucket.HighConfidence,
        HarvestTab.AlreadyOwned => BilibiliHarvestBucket.AlreadyOwned,
        HarvestTab.NeedsReview => BilibiliHarvestBucket.NeedsReview,
        HarvestTab.SuspectedFakeCloudOnly => BilibiliHarvestBucket.SuspectedFakeCloudOnly,
        HarvestTab.SuspectedCompilation => BilibiliHarvestBucket.SuspectedCompilation,
        HarvestTab.Unmatched => BilibiliHarvestBucket.Unmatched,
        HarvestTab.IgnoredNonWallpaper => BilibiliHarvestBucket.IgnoredNonWallpaper,
        _ => null
    };

    private void UpdateSummaryAndFooter()
    {
        _lastSummary = _coordinator.BuildSummary(isDryRunOverride: true);
        RebuildKpiChips(_lastSummary);
        UpdateFooterSummary();
    }

    private void UpdateFooterSummary()
    {
        if (_isClosed) return;
        var s = _coordinator.BuildSummary(isDryRunOverride: true);
        int kept = Math.Max(0, s.TotalScanned - s.SelectedToCleanupVideoCount);

        if (s.TotalScanned == 0)
        {
            FooterSummaryText.Text = UiText.Get("扫描收藏来源或导入 JSON 后，在此确认订阅与清理。");
            ExportReportButton.IsEnabled = false;
            ExecuteActionsButton.IsEnabled = false;
            return;
        }

        FooterSummaryText.Text = UiText.Format($"待订阅 {s.UniqueWorkshopIdsToSubscribe} 项 · 待清理 {s.SelectedToCleanupVideoCount} 条 · 保留 {kept} 条");
        ExportReportButton.IsEnabled = !_isScanning && !_isExecuting;
        ExecuteActionsButton.IsEnabled = !_isScanning && !_isExecuting
            && (s.UniqueWorkshopIdsToSubscribe > 0 || s.SelectedToCleanupVideoCount > 0);
    }

    private void RenderActiveTab()
    {
        ClearRenderedImages();
        CardsListHost.Children.Clear();
        TabContextActionsHost.Children.Clear();

        if (_activeTab == HarvestTab.History)
        {
            RenderHistoryTab();
            return;
        }

        var bucket = MapTabToBucket(_activeTab)!.Value;
        var items = _coordinator.Items.Where(i => i.Bucket == bucket).ToArray();

        ConfigureTabContextBar(bucket, items.Length);

        if (items.Length == 0)
        {
            CardsScrollViewer.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Visible;
            if (_coordinator.Items.Count == 0)
            {
                EmptyStateTitle.Text = UiText.Get("暂无扫描结果");
                EmptyStateSubtitle.Text = UiText.Get("扫码登录后选择来源开始扫描，或切换到「JSON 导入」。");
            }
            else
            {
                EmptyStateTitle.Text = UiText.Get("当前分类暂无视频");
                EmptyStateSubtitle.Text = UiText.Get("可切换上方其他分桶标签查看分析结果。");
            }
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        CardsScrollViewer.Visibility = Visibility.Visible;

        CancelRenderCts();
        _renderCts = new CancellationTokenSource();
        var ct = _renderCts.Token;

        int showCount = Math.Min(items.Length, _visibleCardLimit);
        for (int i = 0; i < showCount; i++)
        {
            var card = BuildVerificationCard(items[i], ct);
            CardsListHost.Children.Add(card);
        }

        if (items.Length > showCount)
        {
            var expandRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 8)
            };
            var loadMore = new Button
            {
                Content = UiText.Format($"显示更多（剩余 {items.Length - showCount} 条）"),
                Padding = new Thickness(16, 7, 16, 7),
                CornerRadius = new CornerRadius(8)
            };
            loadMore.Click += (_, _) =>
            {
                _visibleCardLimit += 60;
                RenderActiveTab();
            };
            var showAll = new Button
            {
                Content = UiText.Format($"显示全部（共 {items.Length} 条）"),
                Padding = new Thickness(16, 7, 16, 7),
                CornerRadius = new CornerRadius(8)
            };
            showAll.Click += (_, _) =>
            {
                _visibleCardLimit = items.Length;
                RenderActiveTab();
            };
            expandRow.Children.Add(loadMore);
            expandRow.Children.Add(showAll);
            CardsListHost.Children.Add(expandRow);
        }
    }

    private void ConfigureTabContextBar(BilibiliHarvestBucket bucket, int count)
    {
        if (count == 0)
        {
            TabContextBar.Visibility = Visibility.Collapsed;
            return;
        }

        TabContextBar.Visibility = Visibility.Visible;
        TabContextHintText.Text = bucket switch
        {
            BilibiliHarvestBucket.HighConfidence => UiText.Get("已按工坊 ID 或封面匹配，默认勾选订阅并在成功后清理。"),
            BilibiliHarvestBucket.AlreadyOwned => UiText.Get("本地已存在对应壁纸，默认不清理，可按需勾选移出。"),
            BilibiliHarvestBucket.NeedsReview => UiText.Get("封面相似度中等，请核对候选后再勾选。"),
            BilibiliHarvestBucket.SuspectedFakeCloudOnly => UiText.Get("未提供工坊 ID，仅检测到网盘链接，已跳过自动订阅。"),
            BilibiliHarvestBucket.SuspectedCompilation => UiText.Get("包含多个壁纸合集信息，默认不清理。"),
            BilibiliHarvestBucket.Unmatched => UiText.Get("未找到匹配项，可修改关键词重搜或导出 JSON。"),
            _ => UiText.Get("非壁纸视频，不参与订阅或清理。")
        };

        if (bucket != BilibiliHarvestBucket.IgnoredNonWallpaper)
        {
            var checkAllBtn = new Button
            {
                Content = UiText.Get("本页全选清理"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 11.5,
                CornerRadius = new CornerRadius(6)
            };
            checkAllBtn.Click += (_, _) =>
            {
                _coordinator.SetCleanupForBucket(bucket, true);
                RenderActiveTab();
                UpdateFooterSummary();
            };

            var uncheckAllBtn = new Button
            {
                Content = UiText.Get("本页取消清理"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 11.5,
                CornerRadius = new CornerRadius(6)
            };
            uncheckAllBtn.Click += (_, _) =>
            {
                _coordinator.SetCleanupForBucket(bucket, false);
                RenderActiveTab();
                UpdateFooterSummary();
            };

            TabContextActionsHost.Children.Add(checkAllBtn);
            TabContextActionsHost.Children.Add(uncheckAllBtn);
        }

        if (bucket is BilibiliHarvestBucket.Unmatched or BilibiliHarvestBucket.NeedsReview)
        {
            var sendAiBtn = new Button
            {
                Content = UiText.Get("导出本页给 AI"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 11.5,
                CornerRadius = new CornerRadius(6)
            };
            sendAiBtn.Click += async (_, _) =>
            {
                var targetVideos = _coordinator.Items.Where(i => i.Bucket == bucket).Select(i => i.Video).ToArray();
                if (targetVideos.Length == 0) return;
                string json = BilibiliAiBridge.ExportPendingForAiJson(targetVideos);
                string? saved = await SaveJsonWithPickerAsync($"bilibili-{bucket}-{DateTime.Now:yyyyMMdd-HHmm}.json", json);
                if (saved is not null && !_isClosed)
                {
                    CopyTextToClipboard(BilibiliAiBridge.GenerateAiAgentPrompt(saved));
                    _options.ShowToast(UiText.Get("已导出并复制提示词"), Path.GetFileName(saved));
                }
            };
            TabContextActionsHost.Children.Add(sendAiBtn);
        }
    }

    private Border BuildVerificationCard(BilibiliHarvestItem item, CancellationToken ct)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            Background = _cardBrush,
            BorderBrush = item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                ? new SolidColorBrush(Color.FromArgb(140, 220, 38, 38))
                : ThemeService.Brush("BorderBrush"),
            BorderThickness = new Thickness(1)
        };

        var rootGrid = new Grid { ColumnSpacing = 14 };
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: Bilibili Video
        rootGrid.Children.Add(BuildBilibiliLeftPane(item, ct));

        // Center divider
        var divider = new Border
        {
            Width = 1,
            Margin = new Thickness(0, 4, 0, 4),
            Background = ThemeService.Brush("BorderBrush")
        };
        Grid.SetColumn(divider, 1);
        rootGrid.Children.Add(divider);

        // Right: Matched Workshop Candidate + Switches
        var rightPane = BuildWorkshopRightPane(item, ct);
        Grid.SetColumn(rightPane, 2);
        rootGrid.Children.Add(rightPane);

        card.Child = rootGrid;
        return card;
    }

    private Grid BuildBilibiliLeftPane(BilibiliHarvestItem item, CancellationToken ct)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        _renderedImages.Add(coverImg);
        var coverFrame = new Border
        {
            Width = 160,
            Height = 100,
            CornerRadius = new CornerRadius(8),
            Background = _cardSubtleBrush,
            Child = coverImg,
            VerticalAlignment = VerticalAlignment.Top
        };
        grid.Children.Add(coverFrame);
        _ = AttachImageAsync(coverImg, item.CoverImageBytes, item.Video.CoverUrl, isBiliCover: true, ct);

        var info = new StackPanel { Spacing = 5 };
        Grid.SetColumn(info, 1);

        var titleBtn = CreateLinkButton(
            string.IsNullOrWhiteSpace(item.Video.Title) ? item.Key : item.Video.Title,
            item.Video.VideoUrl,
            bold: true);
        info.Children.Add(titleBtn);

        // Source + Match-tier pills
        var pills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        pills.Children.Add(CreatePill(item.Video.SourceName, null));
        pills.Children.Add(CreatePill(FormatMatchTierBadge(item), GetMatchTierAccent(item)));
        if (item.SubscribedInSession)
            pills.Children.Add(CreatePill(UiText.Get("已订阅"), Color.FromArgb(255, 22, 163, 74)));
        if (item.CleanedInSession)
            pills.Children.Add(CreatePill(UiText.Get("已清理"), Color.FromArgb(255, 14, 165, 233)));
        info.Children.Add(pills);

        if (!string.IsNullOrWhiteSpace(item.StatusNote))
        {
            info.Children.Add(new TextBlock
            {
                Text = item.StatusNote,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
        }

        // Fake / Cloud-Only warning links
        if (item.FakeShare.HasCloudBait)
        {
            var warningStack = new StackPanel { Spacing = 4, Margin = new Thickness(0, 2, 0, 0) };
            warningStack.Children.Add(CreatePill(
                UiText.Get("仅网盘链接"),
                Color.FromArgb(255, 220, 38, 38)));

            if (item.FakeShare.CloudLinks.Length > 0)
            {
                bool showAll = _expandedFakeLinks.Contains(item.Key);
                var linksToShow = showAll ? item.FakeShare.CloudLinks : item.FakeShare.CloudLinks.Take(2).ToArray();
                foreach (string cloudUrl in linksToShow)
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                    row.Children.Add(CreateLinkButton(TruncateUrl(cloudUrl), cloudUrl, bold: false, maxFontSize: 11));
                    var copyBtn = new Button
                    {
                        Content = new FontIcon { Glyph = "\uE8C8", FontSize = 11 },
                        Width = 24,
                        Height = 24,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(5)
                    };
                    ToolTipService.SetToolTip(copyBtn, UiText.Get("复制网盘链接"));
                    copyBtn.Click += (_, _) =>
                    {
                        CopyTextToClipboard(cloudUrl);
                        UiSoundService.Shared.Play(UiSoundCue.Tap);
                        _options.ShowToast(UiText.Get("已复制链接"), TruncateUrl(cloudUrl));
                    };
                    row.Children.Add(copyBtn);
                    warningStack.Children.Add(row);
                }

                if (!showAll && item.FakeShare.CloudLinks.Length > 2)
                {
                    var moreBtn = new HyperlinkButton
                    {
                        Content = UiText.Format($"展开全部 {item.FakeShare.CloudLinks.Length} 条链接"),
                        Padding = new Thickness(0),
                        FontSize = 11
                    };
                    moreBtn.Click += (_, _) =>
                    {
                        _expandedFakeLinks.Add(item.Key);
                        RenderActiveTab();
                    };
                    warningStack.Children.Add(moreBtn);
                }
            }
            info.Children.Add(warningStack);
        }

        grid.Children.Add(info);
        return grid;
    }

    private StackPanel BuildWorkshopRightPane(BilibiliHarvestItem item, CancellationToken ct)
    {
        var stack = new StackPanel { Spacing = 6 };

        if (item.Candidates.Count > 0)
        {
            int idx = _activeCandidateIndex.TryGetValue(item.Key, out int savedIdx)
                ? Math.Clamp(savedIdx, 0, item.Candidates.Count - 1)
                : 0;
            _activeCandidateIndex[item.Key] = idx;
            var ranked = item.Candidates[idx];
            var ws = ranked.Item;

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var wsImg = new Image { Stretch = Stretch.UniformToFill };
            _renderedImages.Add(wsImg);
            var wsFrame = new Border
            {
                Width = 160,
                Height = 100,
                CornerRadius = new CornerRadius(8),
                Background = _cardSubtleBrush,
                Child = wsImg,
                VerticalAlignment = VerticalAlignment.Top
            };
            row.Children.Add(wsFrame);

            _coordinator.TryGetCachedPreviewBytes(ws.Id, out byte[]? cachedBytes);
            string resizedUrl = WorkshopSubscriptions.BuildResizedPreviewUrl(ws.PreviewUrl, 320, 200);
            _ = AttachImageAsync(wsImg, cachedBytes, string.IsNullOrEmpty(resizedUrl) ? ws.PreviewUrl : resizedUrl, isBiliCover: false, ct);

            var wsInfo = new StackPanel { Spacing = 5 };
            Grid.SetColumn(wsInfo, 1);

            wsInfo.Children.Add(CreateLinkButton(
                string.IsNullOrWhiteSpace(ws.Title) ? $"Workshop {ws.Id}" : ws.Title,
                $"https://steamcommunity.com/sharedfiles/filedetails/?id={ws.Id}",
                bold: true));

            var metaPills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (!string.IsNullOrWhiteSpace(ws.WallpaperType))
                metaPills.Children.Add(CreatePill(ws.WallpaperType, null));
            if (ws.FileSizeBytes > 0)
                metaPills.Children.Add(CreatePill(FormatFileSize((ulong)ws.FileSizeBytes), null));
            if (item.IsDirectIdHighConfidence)
            {
                metaPills.Children.Add(CreatePill(UiText.Get("ID 精确"), Color.FromArgb(255, 22, 163, 74)));
            }
            else if (ranked.VisualScore is { } vScore)
            {
                int pct = Math.Clamp((int)MathF.Round(vScore * 100f), 0, 100);
                Color c = pct >= 78 ? Color.FromArgb(255, 22, 163, 74)
                    : pct >= 55 ? Color.FromArgb(255, 217, 119, 6)
                    : Color.FromArgb(255, 107, 114, 128);
                metaPills.Children.Add(CreatePill(UiText.Format($"视觉 {pct}%"), c));
            }
            wsInfo.Children.Add(metaPills);

            // Candidate Switcher when multiple candidates exist
            if (item.Candidates.Count > 1)
            {
                var switcher = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var prevBtn = new Button
                {
                    Content = "◀",
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    FontSize = 11,
                    CornerRadius = new CornerRadius(6)
                };
                var nextBtn = new Button
                {
                    Content = UiText.Format($"换一个候选 {idx + 1}/{item.Candidates.Count} ▶"),
                    Height = 26,
                    Padding = new Thickness(9, 0, 9, 0),
                    FontSize = 11,
                    CornerRadius = new CornerRadius(6)
                };

                void SwitchTo(int newIdx)
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    _activeCandidateIndex[item.Key] = newIdx;
                    if (item.ShouldSubscribe && item.Bucket != BilibiliHarvestBucket.SuspectedFakeCloudOnly)
                        _coordinator.SelectCandidate(item, item.Candidates[newIdx].Item.Id);
                    RenderActiveTab();
                    UpdateFooterSummary();
                }

                prevBtn.Click += (_, _) => SwitchTo((idx - 1 + item.Candidates.Count) % item.Candidates.Count);
                nextBtn.Click += (_, _) => SwitchTo((idx + 1) % item.Candidates.Count);
                switcher.Children.Add(prevBtn);
                switcher.Children.Add(nextBtn);
                wsInfo.Children.Add(switcher);
            }

            // Independent subscribe & cleanup checkboxes
            var checks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 2, 0, 0) };
            bool isOwned = _options.IsOwnedLocally(ws.Id) || ws.IsInstalledOnSteam || ws.IsSubscribedOnSteam;
            bool subAllowed = !isOwned
                && item.Bucket is not (BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedFakeCloudOnly)
                && _coordinator.ActiveFilter.Allows(ws);

            var subCheck = new CheckBox
            {
                Content = isOwned ? UiText.Get("已在本地库") : UiText.Get("订阅壁纸"),
                IsChecked = isOwned || item.ShouldSubscribe,
                IsEnabled = subAllowed,
                MinWidth = 0,
                FontSize = 12
            };
            subCheck.Click += (_, _) =>
            {
                bool on = subCheck.IsChecked == true;
                if (item.SelectedWorkshopIds.Count <= 1)
                {
                    _coordinator.SelectCandidate(item, on ? ws.Id : null);
                }
                else
                {
                    item.ShouldSubscribe = on;
                }
                UpdateFooterSummary();
            };
            checks.Children.Add(subCheck);

            if (item.CanCleanOnBilibili)
            {
                var cleanCheck = new CheckBox
                {
                    Content = UiText.Get("成功后移出稍后再看/收藏夹"),
                    IsChecked = item.ShouldCleanup,
                    MinWidth = 0,
                    FontSize = 12
                };
                cleanCheck.Click += (_, _) =>
                {
                    _coordinator.SetItemCleanup(item, cleanCheck.IsChecked == true);
                    UpdateFooterSummary();
                };
                checks.Children.Add(cleanCheck);
            }
            wsInfo.Children.Add(checks);

            row.Children.Add(wsInfo);
            stack.Children.Add(row);
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper
                    ? UiText.Get("已自动跳过，不参与匹配或清理")
                    : UiText.Get("暂无创意工坊匹配候选"),
                FontSize = 12.5,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });

            if (item.CanCleanOnBilibili)
            {
                var cleanCheck = new CheckBox
                {
                    Content = item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                        ? UiText.Get("移出此视频")
                        : UiText.Get("成功后移出稍后再看/收藏夹"),
                    IsChecked = item.ShouldCleanup,
                    MinWidth = 0,
                    FontSize = 12
                };
                cleanCheck.Click += (_, _) =>
                {
                    _coordinator.SetItemCleanup(item, cleanCheck.IsChecked == true);
                    UpdateFooterSummary();
                };
                stack.Children.Add(cleanCheck);
            }
        }

        // Inline manual re-search bar for NeedsReview / Unmatched / SuspectedCompilation
        if (item.Bucket is BilibiliHarvestBucket.NeedsReview or BilibiliHarvestBucket.Unmatched or BilibiliHarvestBucket.SuspectedCompilation)
        {
            var searchRow = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 2, 0, 0) };
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var queryBox = new TextBox
            {
                PlaceholderText = UiText.Get("输入工坊 ID 或关键词手动重搜…"),
                Text = item.CleanedTitle.CleanedQuery,
                FontSize = 12,
                Height = 30
            };
            var searchBtn = new Button
            {
                Content = UiText.Get("重搜"),
                Height = 30,
                Padding = new Thickness(12, 0, 12, 0),
                FontSize = 12,
                CornerRadius = new CornerRadius(6)
            };
            Grid.SetColumn(searchBtn, 1);

            searchBtn.Click += async (_, _) =>
            {
                string q = queryBox.Text.Trim();
                if (q.Length == 0 || _isScanning || _isExecuting) return;
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                searchBtn.IsEnabled = false;
                try
                {
                    await _coordinator.ReSearchItemAsync(item, q, BuildHarvestOptions(isDryRun: true), _windowCts.Token);
                    if (_isClosed) return;
                    _activeCandidateIndex[item.Key] = 0;
                    RebuildTabs();
                    RenderActiveTab();
                    UpdateSummaryAndFooter();
                }
                catch (OperationCanceledException) when (_windowCts.IsCancellationRequested || _isClosed) { }
                catch (Exception ex)
                {
                    if (!_isClosed)
                        _options.ShowToast(UiText.Get("重搜失败"), ex.Message);
                }
                finally
                {
                    if (!_isClosed) searchBtn.IsEnabled = true;
                }
            };

            searchRow.Children.Add(queryBox);
            searchRow.Children.Add(searchBtn);
            stack.Children.Add(searchRow);
        }

        return stack;
    }

    private void RenderHistoryTab()
    {
        var entries = _coordinator.HistoryStore.LoadEntries();
        if (entries.Count == 0)
        {
            TabContextBar.Visibility = Visibility.Collapsed;
            CardsScrollViewer.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Visible;
            EmptyStateTitle.Text = UiText.Get("暂无清理历史");
            EmptyStateSubtitle.Text = UiText.Get("所有被移出「稍后再看」或收藏夹的视频都会记录在这里，方便随时点击 BV 链接找回。");
            return;
        }

        TabContextBar.Visibility = Visibility.Visible;
        TabContextHintText.Text = UiText.Format($"共记录 {entries.Count} 条已清理视频（本地保存在 bilibili-harvest-history.json）。点击任意 BV 链接可在浏览器打开并恢复收藏。");

        var clearBtn = new Button
        {
            Content = UiText.Get("清空历史"),
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 11.5,
            CornerRadius = new CornerRadius(6)
        };
        clearBtn.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            _coordinator.HistoryStore.ClearHistory();
            RebuildTabs();
            RenderActiveTab();
        };
        TabContextActionsHost.Children.Add(clearBtn);

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        CardsScrollViewer.Visibility = Visibility.Visible;

        int showHistoryCount = Math.Min(entries.Count, _visibleHistoryLimit);
        foreach (var entry in entries.Take(showHistoryCount))
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 9, 12, 9),
                Background = _cardBrush,
                BorderBrush = ThemeService.Brush("BorderBrush"),
                BorderThickness = new Thickness(1)
            };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3 };
            left.Children.Add(CreateLinkButton(
                string.IsNullOrWhiteSpace(entry.Title) ? entry.Bvid : $"{entry.Title} ({entry.Bvid})",
                entry.VideoUrl,
                bold: true));

            var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            meta.Children.Add(CreatePill(entry.SourceName, null));
            meta.Children.Add(CreatePill(entry.Action, Color.FromArgb(255, 14, 165, 233)));
            if (entry.SubscribedWorkshopIds.Length > 0)
            {
                meta.Children.Add(new TextBlock
                {
                    Text = UiText.Format($"工坊 ID：{string.Join(", ", entry.SubscribedWorkshopIds)}"),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ThemeService.Brush("TextSecondaryBrush")
                });
            }
            left.Children.Add(meta);

            var timeText = new TextBlock
            {
                Text = entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            };
            Grid.SetColumn(timeText, 1);

            grid.Children.Add(left);
            grid.Children.Add(timeText);
            row.Child = grid;
            CardsListHost.Children.Add(row);
        }

        if (entries.Count > showHistoryCount)
        {
            var expandRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 8)
            };
            var loadMore = new Button
            {
                Content = UiText.Format($"显示更多（剩余 {entries.Count - showHistoryCount} 条）"),
                Padding = new Thickness(16, 7, 16, 7),
                CornerRadius = new CornerRadius(8)
            };
            loadMore.Click += (_, _) =>
            {
                _visibleHistoryLimit += 200;
                RenderActiveTab();
            };
            var showAll = new Button
            {
                Content = UiText.Format($"显示全部（共 {entries.Count} 条）"),
                Padding = new Thickness(16, 7, 16, 7),
                CornerRadius = new CornerRadius(8)
            };
            showAll.Click += (_, _) =>
            {
                _visibleHistoryLimit = entries.Count;
                RenderActiveTab();
            };
            expandRow.Children.Add(loadMore);
            expandRow.Children.Add(showAll);
            CardsListHost.Children.Add(expandRow);
        }
    }

    private async Task AttachImageAsync(
        Image target,
        byte[]? preloadedBytes,
        string? url,
        bool isBiliCover,
        CancellationToken ct)
    {
        try
        {
            byte[]? bytes = preloadedBytes;
            if (bytes is not { Length: > 0 } && !string.IsNullOrWhiteSpace(url))
            {
                bytes = isBiliCover
                    ? await _apiClient.DownloadCoverBytesAsync(url, ct)
                    : await _options.DownloadPreviewBytesAsync(url, ct);
            }

            if (_isClosed || ct.IsCancellationRequested || bytes is not { Length: > 0 })
                return;

            var bmp = new BitmapImage
            {
                DecodePixelWidth = CoverDecodeWidth,
                DecodePixelType = DecodePixelType.Physical,
                AutoPlay = false
            };

            if (IsGifBytes(bytes))
            {
                var ras = new InMemoryRandomAccessStream();
                await ras.WriteAsync(bytes.AsBuffer());
                await ras.FlushAsync();
                ras.Seek(0);
                if (_isClosed || ct.IsCancellationRequested)
                {
                    ras.Dispose();
                    return;
                }
                _retainedStreams.Add(ras);
                await bmp.SetSourceAsync(ras);
            }
            else
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var ras = ms.AsRandomAccessStream();
                await bmp.SetSourceAsync(ras);
            }

            if (!_isClosed && !ct.IsCancellationRequested)
                target.Source = bmp;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Harvest card image decode skipped: {ex.GetType().Name}");
        }
    }

    private void ClearRenderedImages()
    {
        CancelRenderCts();
        foreach (var img in _renderedImages)
        {
            try { img.Source = null; }
            catch (Exception) { }
        }
        _renderedImages.Clear();

        foreach (var ras in _retainedStreams)
        {
            try { ras.Dispose(); }
            catch (ObjectDisposedException) { }
        }
        _retainedStreams.Clear();
    }

    private void CancelRenderCts()
    {
        if (_renderCts is not null)
        {
            try { _renderCts.Cancel(); } catch (ObjectDisposedException) { }
            _renderCts.Dispose();
            _renderCts = null;
        }
    }

    private static string FormatMatchTierBadge(BilibiliHarvestItem item) => item.MatchedTier switch
    {
        BilibiliMatchTier.Tier1DirectId => UiText.Get("工坊ID直出"),
        BilibiliMatchTier.Tier2CleanedTitle when item.Candidates.Count > 0 && item.Candidates[0].VisualScore is { } vs =>
            UiText.Format($"视觉匹配 {Math.Clamp((int)MathF.Round(vs * 100f), 0, 100)}%"),
        BilibiliMatchTier.Tier3AliasRecall => UiText.Get("跨语言别名召回"),
        BilibiliMatchTier.Tier4CoverOcr => UiText.Get("封面OCR"),
        BilibiliMatchTier.AiHint => UiText.Get("AI 导入"),
        _ => item.FakeShare.HasCloudBait ? UiText.Get("仅网盘链接") : UiText.Get("未命中")
    };

    private static Color? GetMatchTierAccent(BilibiliHarvestItem item) => item.MatchedTier switch
    {
        BilibiliMatchTier.Tier1DirectId => Color.FromArgb(255, 22, 163, 74),
        BilibiliMatchTier.Tier2CleanedTitle => Color.FromArgb(255, 14, 165, 233),
        BilibiliMatchTier.Tier3AliasRecall => Color.FromArgb(255, 124, 58, 237),
        BilibiliMatchTier.Tier4CoverOcr => Color.FromArgb(255, 217, 119, 6),
        BilibiliMatchTier.AiHint => Color.FromArgb(255, 37, 99, 235),
        _ => item.FakeShare.HasCloudBait ? Color.FromArgb(255, 220, 38, 38) : null
    };

    private Border CreatePill(string text, Color? accent)
    {
        (SolidColorBrush Bg, SolidColorBrush Border, SolidColorBrush Fg)? pair = accent is { } a ? GetAccentBrushes(a) : null;
        return new Border
        {
            Padding = new Thickness(7, 2, 7, 2),
            CornerRadius = new CornerRadius(6),
            Background = pair?.Bg ?? _cardSubtleBrush,
            BorderBrush = pair?.Border ?? ThemeService.Brush("BorderBrush"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = accent is not null ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = pair?.Fg ?? ThemeService.Brush("TextSecondaryBrush")
            }
        };
    }

    private HyperlinkButton CreateLinkButton(string text, string? url, bool bold, double maxFontSize = 12.5)
    {
        var btn = new HyperlinkButton
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = maxFontSize,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis
            },
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left
        };

        if (!string.IsNullOrWhiteSpace(url)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            ToolTipService.SetToolTip(btn, url);
            btn.Click += async (_, _) =>
            {
                try { await Launcher.LaunchUriAsync(uri); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Link launch skipped: {ex.Message}"); }
            };
        }
        else
        {
            btn.IsEnabled = false;
        }
        return btn;
    }

    private static string TruncateUrl(string url) =>
        url.Length <= 46 ? url : url[..43] + "…";

    private static string FormatFileSize(ulong bytes)
    {
        if (bytes >= 1024UL * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.0} GB";
        if (bytes >= 1024UL * 1024)
            return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        return $"{Math.Max(1UL, bytes / 1024UL)} KB";
    }

    private static bool IsGifBytes(byte[] data) =>
        data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
        && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a';
}
