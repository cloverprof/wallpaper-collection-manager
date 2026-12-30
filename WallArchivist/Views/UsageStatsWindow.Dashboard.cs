using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal sealed partial class UsageStatsWindow
{
    private const double LeaderboardMetricColWidth = 108;

    private Grid? _kpiGrid;
    private Border[]? _kpiCards;
    private bool? _kpiTwoByTwo;
    private bool? _leaderboardWide;

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || e.NewSize.Width <= 0) return;
        ApplyKpiGridLayout(e.NewSize.Width);
        UpdateHeaderActionsRightMargin();
        _tourChrome.UpdateCompactMode(e.NewSize.Width < 820);
        double wideBreakpoint = UsageStatsFormatters.ResolveLeaderboardWideBreakpoint(
            UiText.IsEnglish,
            _monitors.Count > 1,
            LeaderboardMetricColWidth);
        if (_activeTab == UsageStatsTab.Overview
            && _leaderboardWide is bool prevWide
            && (e.NewSize.Width >= wideBreakpoint) != prevWide)
        {
            RenderActiveTab(keepScroll: true);
        }
    }

    private void ApplyKpiGridLayout(double windowWidth)
    {
        if (_kpiGrid is null || _kpiCards is not { Length: 4 }) return;
        bool twoByTwo = windowWidth < 840;
        if (_kpiTwoByTwo == twoByTwo) return;
        _kpiTwoByTwo = twoByTwo;

        _kpiGrid.ColumnDefinitions.Clear();
        _kpiGrid.RowDefinitions.Clear();
        if (twoByTwo)
        {
            _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < 4; i++)
            {
                Grid.SetRow(_kpiCards[i], i / 2);
                Grid.SetColumn(_kpiCards[i], i % 2);
            }
        }
        else
        {
            for (int i = 0; i < 4; i++)
                _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < 4; i++)
            {
                Grid.SetRow(_kpiCards[i], 0);
                Grid.SetColumn(_kpiCards[i], i);
            }
        }
    }

    private void RenderOverviewTab()
    {
        if (_insights is not { } ins)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE9D9", UiText.Get("暂无统计数据"),
                UiText.Get("切换壁纸后，这里会记录使用时长、挂图时长和常用排行。")));
            return;
        }

        var token = BeginDecodeScope(out int gen);

        // 1. Summary KPI Strip (4 top cards — 1x4 >= 840 DIP, 2x2 < 840 DIP)
        var kpiGrid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };

        var activeCard = BuildKpiCard(
            "\uE7E8",
            UiText.Get("亮屏使用总时长"),
            UsageStatsFormatters.FormatDurationCompact(ins.TotalActiveScreenSeconds),
            UiText.Get("仅在解锁亮屏时累计"),
            _accentBrush);

        var spanCard = BuildKpiCard(
            "\uE787",
            UiText.Get("壁纸显示总时长"),
            UsageStatsFormatters.FormatDurationCompact(ins.TotalCalendarSpanSeconds),
            UiText.Get("重启后继续累计"),
            _warningBrush);

        var switchCard = BuildKpiCard(
            "\uE8AB",
            UiText.Get("累计切换次数"),
            UiText.Format($"{ins.TotalSwitches:N0} 次"),
            UiText.Format($"已使用 {ins.DistinctUsedCount:N0} / {ins.LibraryTotalCount:N0} 张"),
            _successBrush);

        var unusedCard = BuildKpiCard(
            "\uE734",
            UiText.Get("尚未使用"),
            UiText.Format($"{ins.NeverUsedCount:N0} 张"),
            ins.NeverUsedCount > 0 ? UiText.Get("查看列表") : UiText.Get("已全部使用"),
            ins.NeverUsedCount > 0 ? _warningBrush : _successBrush);
        if (ins.NeverUsedCount > 0)
        {
            unusedCard.PointerPressed += (_, _) =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                SelectTab(UsageStatsTab.Unused);
            };
        }

        Border[] cards = [activeCard, spanCard, switchCard, unusedCard];
        foreach (var card in cards)
            kpiGrid.Children.Add(card);

        _kpiGrid = kpiGrid;
        _kpiCards = cards;
        _kpiTwoByTwo = null;
        ApplyKpiGridLayout(_root.ActualWidth > 0 ? _root.ActualWidth : DefaultWidthDip);

        _contentHost.Children.Add(kpiGrid);

        // 2. Currently Active Wallpaper + Longest Streak Record Strip
        var heroGrid = new Grid { ColumnSpacing = 10 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        heroGrid.Children.Add(BuildCurrentWallpaperCard(ins, gen, token));
        var recordCard = BuildLongestStreakCard(ins);
        Grid.SetColumn(recordCard, 1);
        heroGrid.Children.Add(recordCard);
        _contentHost.Children.Add(heroGrid);

        // 3. Leaderboard Header + Sort Pills
        var ranked = ins.GetRanked(_rankBy);
        bool hasMeaningfulRanking = HasMeaningfulRankingData(ins, ranked);

        var lbHeader = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 4, 0, 0) };
        lbHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lbHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lbTitleText = new TextBlock
        {
            Text = UiText.Get("常用壁纸排行"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush
        };
        RegisterScrolledShadowTarget(lbTitleText);
        var lbTitleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = "\uE735", FontSize = 15, Foreground = _goldBrush },
                lbTitleText
            }
        };
        var lbTitlePlate = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 10, 3),
            Background = _sectionHeaderBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = lbTitleStack
        };
        lbHeader.Children.Add(lbTitlePlate);

        if (hasMeaningfulRanking)
        {
            UsageRankBy[] rankModes = [UsageRankBy.Composite, UsageRankBy.ActiveScreen, UsageRankBy.CalendarSpan, UsageRankBy.Switches];
            SegmentedOption[] rankOptions =
            [
                new(UsageStatsFormatters.FormatRankBy(UsageRankBy.Composite)),
                new(UsageStatsFormatters.FormatRankBy(UsageRankBy.ActiveScreen)),
                new(UsageStatsFormatters.FormatRankBy(UsageRankBy.CalendarSpan)),
                new(UsageStatsFormatters.FormatRankBy(UsageRankBy.Switches))
            ];
            int activeRankIdx = Array.IndexOf(rankModes, _rankBy);
            var sortStrip = new SegmentedIconStrip(
                rankOptions,
                activeRankIdx >= 0 ? activeRankIdx : 0,
                _glassBrushes,
                UiText.Get("排行榜排序"))
            {
                MinWidth = 312
            };
            sortStrip.SelectionChanged += idx =>
            {
                var chosen = rankModes[idx];
                if (_rankBy == chosen) return;
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                _rankBy = chosen;
                _insights = _options.BuildInsights(_rankBy);
                RenderActiveTab(keepScroll: true);
            };
            Grid.SetColumn(sortStrip, 1);
            lbHeader.Children.Add(sortStrip);
        }
        _contentHost.Children.Add(lbHeader);

        // 4. Ranked Rows (calm tracking-active warming-up card until >=2 wallpapers have meaningful usage)
        if (ranked.Count == 0)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE735", UiText.Get("暂无排行记录"),
                UiText.Get("切换几张壁纸后，这里会显示使用排行。")));
            return;
        }

        if (!hasMeaningfulRanking)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE823", UiText.Get("正在记录你的壁纸使用习惯"),
                UiText.Get("目前已开始后台计时，累计使用至少 2 张壁纸（各满 1 分钟）后将自动生成常用排行。")));
            return;
        }

        double maxMetric = ranked.Max(item => MetricValue(item, _rankBy));
        bool multiMonitor = _monitors.Count > 1;
        double wideBreakpoint = UsageStatsFormatters.ResolveLeaderboardWideBreakpoint(
            UiText.IsEnglish,
            multiMonitor,
            LeaderboardMetricColWidth);
        bool wideCols = (_root.ActualWidth > 0 ? _root.ActualWidth : DefaultWidthDip) >= wideBreakpoint;
        _leaderboardWide = wideCols;
        double actionsColWidth = UsageStatsFormatters.ComputeLeaderboardActionsColumnWidth(UiText.IsEnglish, multiMonitor);
        if (wideCols)
            _contentHost.Children.Add(BuildLeaderboardColumnHeaderRow(actionsColWidth));

        int limit = Math.Min(30, ranked.Count);
        for (int i = 0; i < limit; i++)
        {
            _contentHost.Children.Add(BuildLeaderboardRow(ranked[i], i + 1, maxMetric, gen, token, wideCols, actionsColWidth));
        }

        if (ranked.Count > limit)
        {
            var footCount = new TextBlock
            {
                Text = UiText.Format($"已展示 Top {limit} / 共 {ranked.Count:N0} 张有记录的壁纸"),
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            };
            Typography.SetNumeralAlignment(footCount, FontNumeralAlignment.Tabular);
            _contentHost.Children.Add(footCount);
        }
    }

    private Border BuildKpiCard(string glyph, string label, string value, string sub, SolidColorBrush accent)
    {
        var stack = new StackPanel { Spacing = 5 };
        var topRow = new Grid { ColumnSpacing = 6 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 13,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center
        };
        var titleBlock = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(titleBlock, 1);
        topRow.Children.Add(icon);
        topRow.Children.Add(titleBlock);
        stack.Children.Add(topRow);

        var valueBlock = new TextBlock
        {
            Text = value,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            LineHeight = 24,
            CharacterSpacing = -15,
            Foreground = _textPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Typography.SetNumeralAlignment(valueBlock, FontNumeralAlignment.Tabular);
        stack.Children.Add(valueBlock);

        var subBlock = new TextBlock
        {
            Text = sub,
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Typography.SetNumeralAlignment(subBlock, FontNumeralAlignment.Tabular);
        stack.Children.Add(subBlock);
        var card = CreateCard(stack, new Thickness(14, 12, 14, 12));
        card.VerticalAlignment = VerticalAlignment.Stretch;
        card.MinHeight = 108;
        return card;
    }

    private Border BuildCurrentWallpaperCard(WallpaperUsageInsights ins, int gen, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(ins.CurrentActiveWallpaperKey))
        {
            var empty = new StackPanel
            {
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = UiText.Get("当前桌面壁纸"), FontSize = 12, Foreground = _textSecondaryBrush },
                    new TextBlock { Text = UiText.Get("等待首次壁纸切换或桌面检测"), FontSize = 14, FontWeight = FontWeights.Medium, Foreground = _textPrimaryBrush }
                }
            };
            return CreateCard(empty, new Thickness(14, 12, 14, 12), subtle: true);
        }

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(BuildThumbnailBox(ins.CurrentActiveWallpaper, 48, 48, gen, token));

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var eyebrow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = UiText.Get("当前桌面壁纸"), FontSize = 12, Foreground = _textSecondaryBrush },
                new Border
                {
                    CornerRadius = new CornerRadius(4),
                    BorderBrush = _borderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6, 1, 6, 1),
                    Background = _cardSubtleBrush,
                    Child = new TextBlock
                    {
                        Text = ins.IsCurrentlyViewing ? UiText.Get("进行中") : UiText.Get("已暂停"),
                        FontSize = 12,
                        FontWeight = FontWeights.Medium,
                        Foreground = _textSecondaryBrush
                    }
                }
            }
        };
        info.Children.Add(eyebrow);
        info.Children.Add(new TextBlock
        {
            Text = ins.CurrentActiveTitle ?? ins.CurrentActiveWallpaperKey,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        });
        var streakText = new TextBlock
        {
            Text = UiText.Format($"本次连续挂图 {UsageStatsFormatters.FormatDurationCompact(ins.CurrentStreakSeconds)} · 亮屏 {UsageStatsFormatters.FormatDurationCompact(ins.CurrentSessionActiveSeconds)}"),
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(streakText, FontNumeralAlignment.Tabular);
        info.Children.Add(streakText);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        if (ins.CurrentActiveWallpaper is { } currentWp)
        {
            var locate = BuildLocateButton(currentWp);
            locate.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(locate, 2);
            grid.Children.Add(locate);
        }

        return CreateCard(grid, new Thickness(12, 10, 12, 10), borderOverride: _borderStrongBrush);
    }

    private Border BuildLongestStreakCard(WallpaperUsageInsights ins)
    {
        var stack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new FontIcon { Glyph = "\uE7C1", FontSize = 13, Foreground = _goldBrush },
                new TextBlock { Text = UiText.Get("最长连续使用"), FontSize = 12, Foreground = _textSecondaryBrush }
            }
        });
        if (ins.LongestStreakSeconds > 0 && !string.IsNullOrWhiteSpace(ins.LongestStreakTitle))
        {
            var longestValue = new TextBlock
            {
                Text = UsageStatsFormatters.FormatDurationCompact(ins.LongestStreakSeconds),
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                CharacterSpacing = -10,
                Foreground = _textPrimaryBrush
            };
            Typography.SetNumeralAlignment(longestValue, FontNumeralAlignment.Tabular);
            stack.Children.Add(longestValue);
            stack.Children.Add(new TextBlock
            {
                Text = ins.LongestStreakTitle,
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            });
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = UiText.Get("等待记录刷新"),
                FontSize = 14,
                Foreground = _textSecondaryBrush
            });
        }
        return CreateCard(stack, new Thickness(14, 10, 14, 10), subtle: true);
    }

    private Grid BuildLeaderboardColumnHeaderRow(double actionsColWidth)
    {
        var header = new Grid
        {
            ColumnSpacing = 10,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, -4, 0, -4)
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LeaderboardMetricColWidth) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LeaderboardMetricColWidth) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LeaderboardMetricColWidth) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(actionsColWidth) });

        TextBlock MakeHeader(string text) => new()
        {
            Text = text,
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            TextAlignment = TextAlignment.Right,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        var activeHeader = MakeHeader(UiText.IsEnglish ? "Active" : "亮屏");
        Grid.SetColumn(activeHeader, 3);
        header.Children.Add(activeHeader);

        var spanHeader = MakeHeader(UiText.IsEnglish ? "Total" : "显示");
        Grid.SetColumn(spanHeader, 4);
        header.Children.Add(spanHeader);

        var switchHeader = MakeHeader(UiText.IsEnglish ? "Switches" : "切换");
        Grid.SetColumn(switchHeader, 5);
        header.Children.Add(switchHeader);

        return header;
    }

    private TextBlock BuildMetricRunTextBlock(UsageStatsFormatters.MetricPart[] parts, TextAlignment alignment = TextAlignment.Right)
    {
        var tb = new TextBlock
        {
            FontSize = 13,
            TextAlignment = alignment,
            HorizontalAlignment = alignment == TextAlignment.Right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.Clip
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            tb.Inlines.Add(new Run
            {
                Text = part.Text,
                Foreground = part.IsNumber ? _textPrimaryBrush : _textSecondaryBrush,
                FontWeight = part.IsNumber ? FontWeights.Medium : FontWeights.Normal
            });
        }
        return tb;
    }

    private Border BuildLeaderboardRow(
        WallpaperUsageRankItem item,
        int rank,
        double maxMetric,
        int gen,
        CancellationToken token,
        bool wideCols,
        double actionsColWidth)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) }); // Rank medal
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) }); // Thumbnail
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Details
        if (wideCols)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LeaderboardMetricColWidth) }); // Active
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LeaderboardMetricColWidth) }); // Total span
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LeaderboardMetricColWidth) }); // Switches
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(actionsColWidth) }); // Actions
        }
        else
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Actions
        }

        // Rank badge
        var (badgeBg, badgeFg) = rank switch
        {
            1 => (_goldSoftBrush, _goldBrush),
            2 => (_silverSoftBrush, _silverBrush),
            3 => (_bronzeSoftBrush, _bronzeBrush),
            _ => (_cardSubtleBrush, _textSecondaryBrush)
        };
        var rankText = new TextBlock
        {
            Text = $"#{rank}",
            FontSize = rank <= 9 ? 13 : 12,
            FontWeight = FontWeights.Bold,
            Foreground = badgeFg,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(rankText, FontNumeralAlignment.Tabular);
        var rankBadge = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(4),
            Background = badgeBg,
            BorderBrush = rank <= 3 ? badgeFg : _borderBrush,
            BorderThickness = new Thickness(rank <= 3 ? 1 : 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = rankText
        };
        row.Children.Add(rankBadge);

        // Thumbnail
        var thumb = BuildThumbnailBox(item.Wallpaper, 48, 48, gen, token);
        Grid.SetColumn(thumb, 1);
        row.Children.Add(thumb);

        // Title + attribution (line 2) + progress bar
        var details = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new Grid { ColumnSpacing = 7 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true
        });
        if (item.IsCurrentlyActive)
        {
            var activeBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderBrush = _borderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 1, 6, 1),
                Background = _cardSubtleBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = UiText.Get("当前使用中"), FontSize = 12, Foreground = _textSecondaryBrush, FontWeight = FontWeights.Medium }
            };
            Grid.SetColumn(activeBadge, 1);
            titleRow.Children.Add(activeBadge);
        }
        details.Children.Add(titleRow);

        string tagsLine = UsageStatsFormatters.FormatLeaderboardTags(item.Works, item.Characters);
        if (!string.IsNullOrWhiteSpace(tagsLine))
        {
            details.Children.Add(new TextBlock
            {
                Text = tagsLine,
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            });
        }

        var activeParts = UsageStatsFormatters.BuildDurationParts(item.ActiveScreenSeconds);
        var spanParts = UsageStatsFormatters.BuildDurationParts(item.CalendarSpanSeconds);
        var switchParts = UsageStatsFormatters.BuildSwitchCountParts(item.SwitchCount);

        if (!wideCols)
        {
            var compactMetrics = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            compactMetrics.Children.Add(BuildMetricRunTextBlock(activeParts, TextAlignment.Left));
            compactMetrics.Children.Add(BuildMetricRunTextBlock(spanParts, TextAlignment.Left));
            compactMetrics.Children.Add(BuildMetricRunTextBlock(switchParts, TextAlignment.Left));
            details.Children.Add(compactMetrics);
        }

        double ratio = maxMetric > 0 ? Math.Clamp(MetricValue(item, _rankBy) / maxMetric, 0.02, 1.0) : 0.02;
        details.Children.Add(BuildProgressBar(ratio, rank == 1 ? _goldBrush : _accentBrush));

        Grid.SetColumn(details, 2);
        row.Children.Add(details);

        if (wideCols)
        {
            var activeText = BuildMetricRunTextBlock(activeParts);
            Grid.SetColumn(activeText, 3);
            row.Children.Add(activeText);

            var spanText = BuildMetricRunTextBlock(spanParts);
            Grid.SetColumn(spanText, 4);
            row.Children.Add(spanText);

            var switchText = BuildMetricRunTextBlock(switchParts);
            Grid.SetColumn(switchText, 5);
            row.Children.Add(switchText);
        }

        // Actions
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (item.Wallpaper is { } wp)
        {
            actions.Children.Add(BuildApplyActionButton(wp));
            actions.Children.Add(BuildLocateButton(wp));
        }
        else
        {
            actions.Children.Add(new TextBlock
            {
                Text = UiText.Get("不在当前库"),
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        Grid.SetColumn(actions, wideCols ? 6 : 3);
        row.Children.Add(actions);

        return CreateCard(row, new Thickness(12, 9, 12, 9), borderOverride: rank == 1 ? _goldBorderBrush : null);
    }

    private void RenderFacetsTab()
    {
        if (_insights is not { } ins)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE8EC", UiText.Get("暂无作品与角色偏好数据"),
                UiText.Get("使用壁纸并完成分类后，这里会统计最常使用的作品与角色。")));
            return;
        }

        var columns = new Grid { ColumnSpacing = 12 };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        columns.Children.Add(BuildFacetColumn(
            "\uE8B7",
            UiText.Get("常用作品"),
            ins.FavoriteWorks,
            UiText.Get("暂无已归类作品的使用记录。"),
            _accentBrush));

        var charCol = BuildFacetColumn(
            "\uE77B",
            UiText.Get("常用角色"),
            ins.FavoriteCharacters,
            UiText.Get("暂无已归类角色的使用记录。"),
            _successBrush);
        Grid.SetColumn(charCol, 1);
        columns.Children.Add(charCol);

        _contentHost.Children.Add(columns);
    }

    private Border BuildFacetColumn(string glyph, string title, IReadOnlyList<FacetUsageSummary> facets, string emptyText, SolidColorBrush barBrush)
    {
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            Children =
            {
                new FontIcon { Glyph = glyph, FontSize = 14, Foreground = barBrush },
                new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush }
            }
        });

        if (facets.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = emptyText,
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                Margin = new Thickness(0, 8, 0, 8)
            });
            return CreateCard(body);
        }

        double maxScore = facets.Max(f => Math.Max(f.TotalActiveScreenSeconds, f.CompositeScore * 100));
        int count = Math.Min(18, facets.Count);
        for (int i = 0; i < count; i++)
        {
            var f = facets[i];
            double value = Math.Max(f.TotalActiveScreenSeconds, f.CompositeScore * 100);
            double ratio = maxScore > 0 ? Math.Clamp(value / maxScore, 0.03, 1.0) : 0.03;

            var item = new StackPanel { Spacing = 3 };
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            line.Children.Add(new TextBlock
            {
                Text = $"{i + 1}. {f.Name}",
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = _textPrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            });
            var right = new TextBlock
            {
                Text = UiText.Format($"{UsageStatsFormatters.FormatDurationShort(f.TotalActiveScreenSeconds)} · {f.TotalSwitchCount:N0} 次"),
                FontSize = 12,
                Foreground = _textSecondaryBrush
            };
            Typography.SetNumeralAlignment(right, FontNumeralAlignment.Tabular);
            Grid.SetColumn(right, 1);
            line.Children.Add(right);

            item.Children.Add(line);
            item.Children.Add(BuildProgressBar(ratio, barBrush, height: 3));

            string meta = UiText.Format($"涉及 {f.WallpaperCount:N0} 张 · 挂图跨度 {UsageStatsFormatters.FormatDurationShort(f.TotalCalendarSpanSeconds)}");
            if (!string.IsNullOrWhiteSpace(f.TopWallpaperTitle))
                meta += UiText.Format($" · 代表：{f.TopWallpaperTitle}");
            var metaText = new TextBlock
            {
                Text = meta,
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);
            item.Children.Add(metaText);

            body.Children.Add(item);
        }

        return CreateCard(body);
    }

    private void RenderTimelineTab()
    {
        if (_insights is not { } ins || ins.RecentSessions.Count == 0)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE81C", UiText.Get("暂无切换时间线"),
                UiText.Get("每次切换壁纸后，结束的一段挂图周期会按时间倒序记录在这里。")));
            return;
        }

        var token = BeginDecodeScope(out int gen);
        var wpByKey = ins.RankedWallpapers
            .Where(r => r.Wallpaper is not null)
            .GroupBy(r => r.WallpaperKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Wallpaper!, StringComparer.OrdinalIgnoreCase);

        var timelineCountText = new TextBlock
        {
            Text = UiText.Format($"最近 {ins.RecentSessions.Count:N0} 段挂图记录（最多保留 {WallpaperUsageTracker.MaxRecentSessions:N0} 条）"),
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(timelineCountText, FontNumeralAlignment.Tabular);
        RegisterScrolledShadowTarget(timelineCountText);
        _contentHost.Children.Add(timelineCountText);

        foreach (var session in ins.RecentSessions)
        {
            wpByKey.TryGetValue(session.WallpaperKey, out var wp);
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(BuildThumbnailBox(wp, 48, 48, gen, token));

            var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            top.Children.Add(new TextBlock
            {
                Text = wp?.DisplayName ?? session.TitleSnapshot ?? session.WallpaperKey,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textPrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 420,
                IsTextSelectionEnabled = true
            });
            top.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderBrush = _borderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 1, 6, 1),
                Background = _cardSubtleBrush,
                Child = new TextBlock
                {
                    Text = UsageStatsFormatters.FormatSwitchSource(session.Source),
                    FontSize = 12,
                    Foreground = _textSecondaryBrush
                }
            });
            info.Children.Add(top);

            string startStr = session.StartUtc.ToLocalTime().ToString("MM-dd HH:mm");
            string endStr = session.EndUtc.ToLocalTime().ToString("MM-dd HH:mm");
            var timelineMeta = new TextBlock
            {
                Text = $"{startStr} → {endStr}  ·  "
                    + UiText.Format($"挂图 {UsageStatsFormatters.FormatDurationCompact(session.CalendarSpanSeconds)} · 亮屏 {UsageStatsFormatters.FormatDurationCompact(session.ActiveScreenSeconds)}"),
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            Typography.SetNumeralAlignment(timelineMeta, FontNumeralAlignment.Tabular);
            info.Children.Add(timelineMeta);
            Grid.SetColumn(info, 1);
            row.Children.Add(info);

            if (wp is not null)
            {
                var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                btns.Children.Add(BuildApplyActionButton(wp));
                btns.Children.Add(BuildLocateButton(wp));
                Grid.SetColumn(btns, 2);
                row.Children.Add(btns);
            }

            _contentHost.Children.Add(CreateCard(row, new Thickness(10, 8, 10, 8)));
        }
    }

    private void RenderUnusedTab()
    {
        if (_insights is not { } ins)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE734", UiText.Get("暂无数据"),
                UiText.Get("加载壁纸库后可在此查看尚未使用过的壁纸。")));
            return;
        }

        if (ins.NeverUsedWallpapers.Count == 0)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE735", UiText.Get("已全部使用"),
                UiText.Get("当前壁纸库中的每一张壁纸均有使用记录。")));
            return;
        }

        var token = BeginDecodeScope(out int gen);

        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        header.Children.Add(new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = UiText.Format($"尚未使用：{ins.NeverUsedWallpapers.Count:N0} 张"),
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _textPrimaryBrush
                },
                new TextBlock
                {
                    Text = UiText.Get("暂无使用记录的壁纸。"),
                    FontSize = 12,
                    Foreground = _textSecondaryBrush
                }
            }
        });

        var randomBtn = new Button
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 7, 14, 7),
            Background = _accentSoftBrush,
            BorderBrush = _borderStrongBrush,
            BorderThickness = new Thickness(1),
            Foreground = _textPrimaryBrush,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE8B1", FontSize = 13, Foreground = _accentBrush },
                    new TextBlock { Text = UiText.Get("随机切换"), FontSize = 13, FontWeight = FontWeights.Medium }
                }
            }
        };
        randomBtn.Click += (_, _) =>
        {
            if (ins.NeverUsedWallpapers.Count == 0) return;
            var pick = ins.NeverUsedWallpapers[_random.Next(ins.NeverUsedWallpapers.Count)];
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            _options.ApplyWallpaper(pick, -1);
            _options.NotifyToast?.Invoke(UiText.Get("已切换壁纸"), pick.DisplayName);
        };
        Grid.SetColumn(randomBtn, 1);
        header.Children.Add(randomBtn);

        _contentHost.Children.Add(CreateCard(header, new Thickness(14, 10, 14, 10), borderOverride: _borderStrongBrush));

        int limit = Math.Min(60, ins.NeverUsedWallpapers.Count);
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < limit; i++)
        {
            var wp = ins.NeverUsedWallpapers[i];
            int rowIdx = i / 2;
            if (i % 2 == 0)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var cardRow = new Grid { ColumnSpacing = 10 };
            cardRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cardRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            cardRow.Children.Add(BuildThumbnailBox(wp, 48, 48, gen, token));

            var info = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = wp.DisplayName,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textPrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            });
            info.Children.Add(new TextBlock
            {
                Text = UsageStatsFormatters.FormatWallpaperType(wp.WallpaperType)
                    + (CardLayoutSpec.FormatRatingText(wp.EffectiveArchiveRating) is { Length: > 0 } badge ? $" · {badge}" : ""),
                FontSize = 12,
                Foreground = _textSecondaryBrush
            });
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            btns.Children.Add(BuildApplyActionButton(wp));
            btns.Children.Add(BuildLocateButton(wp));
            info.Children.Add(btns);

            Grid.SetColumn(info, 1);
            cardRow.Children.Add(info);

            var card = CreateCard(cardRow, new Thickness(9, 8, 9, 8), subtle: true);
            Grid.SetRow(card, rowIdx);
            Grid.SetColumn(card, i % 2);
            grid.Children.Add(card);
        }

        _contentHost.Children.Add(grid);
        if (ins.NeverUsedWallpapers.Count > limit)
        {
            var unusedFoot = new TextBlock
            {
                Text = UiText.Format($"已展示前 {limit} 张 / 共 {ins.NeverUsedWallpapers.Count:N0} 张从未挂过的壁纸"),
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Typography.SetNumeralAlignment(unusedFoot, FontNumeralAlignment.Tabular);
            RegisterScrolledShadowTarget(unusedFoot);
            _contentHost.Children.Add(unusedFoot);
        }
    }

    private Border BuildProgressBar(double ratio, SolidColorBrush fill, double height = 3)
    {
        double radius = height * 0.5;
        var track = new Grid
        {
            Height = height,
            CornerRadius = new CornerRadius(radius),
            Background = _trackBrush
        };
        var bar = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = fill,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        track.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0)
                bar.Width = Math.Max(4, e.NewSize.Width * Math.Clamp(ratio, 0, 1));
        };
        track.Children.Add(bar);
        return new Border { Child = track };
    }

    private Border BuildEmptyState(string glyph, string title, string subtitle)
    {
        var stack = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 36, 24, 36),
            Children =
            {
                new FontIcon { Glyph = glyph, FontSize = 32, Foreground = _textSecondaryBrush, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, LineHeight = 21, Foreground = _textPrimaryBrush, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = subtitle, FontSize = 12, LineHeight = 18, Foreground = _textSecondaryBrush, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 420 }
            }
        };
        return CreateCard(stack, subtle: true);
    }

    internal static bool HasMeaningfulRankingData(WallpaperUsageInsights ins, IReadOnlyList<WallpaperUsageRankItem> ranked)
    {
        if (ins.TotalActiveScreenSeconds < 60)
            return false;

        int meaningfulCount = 0;
        for (int i = 0; i < ranked.Count; i++)
        {
            if (ranked[i].ActiveScreenSeconds >= 60 || ranked[i].CalendarSpanSeconds >= 60)
            {
                meaningfulCount++;
                if (meaningfulCount >= 2)
                    return true;
            }
        }
        return false;
    }

    private static double MetricValue(WallpaperUsageRankItem item, UsageRankBy rankBy) => rankBy switch
    {
        UsageRankBy.ActiveScreen => item.ActiveScreenSeconds,
        UsageRankBy.CalendarSpan => item.CalendarSpanSeconds,
        UsageRankBy.Switches => item.SwitchCount,
        _ => item.CompositeScore
    };
}
