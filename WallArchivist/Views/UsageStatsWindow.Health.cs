using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal sealed partial class UsageStatsWindow
{
    private LibraryHealthReport? _healthReport;
    private bool _healthScanning;
    private string? _healthError;
    private int _healthSectionIndex = -1;
    private CancellationTokenSource? _healthCts;
    private LibraryHealthScanProgress? _healthScanProgress;
    private TextBlock? _healthLoadingText;

    private string FormatHealthScanStatus() =>
        _healthScanProgress is { Total: > 0 } p
            ? UiText.Format($"正在只读扫描壁纸库与本地配置 ({p.Completed:N0} / {p.Total:N0})…")
            : UiText.Get("正在只读扫描壁纸库与本地配置…");

    private void CancelHealthScan()
    {
        var cts = _healthCts;
        _healthCts = null;
        _healthScanning = false;
        _healthScanProgress = null;
        _healthLoadingText = null;
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private void StartHealthScan(bool force)
    {
        if (_isClosed || _options.ScanLibraryHealthAsync is null) return;
        if (_healthScanning) return;
        if (!force && _healthReport is not null) return;

        CancelHealthScan();
        _healthScanning = true;
        _healthError = null;
        _healthScanProgress = null;
        var cts = new CancellationTokenSource();
        _healthCts = cts;

        if (_activeTab == UsageStatsTab.Health)
            RenderActiveTab(keepScroll: false);

        _ = RunHealthScanAsync(cts);
    }

    private async Task RunHealthScanAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            if (_options.ScanLibraryHealthAsync is null) return;
            var progress = new Progress<LibraryHealthScanProgress>(update =>
            {
                if (_isClosed || token.IsCancellationRequested || !ReferenceEquals(_healthCts, cts)) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosed || token.IsCancellationRequested || !ReferenceEquals(_healthCts, cts)) return;
                    _healthScanProgress = update;
                    string status = FormatHealthScanStatus();
                    if (_healthLoadingText is not null)
                        _healthLoadingText.Text = status;
                    if (_activeTab == UsageStatsTab.Health)
                        _statusText.Text = status;
                });
            });

            var report = await _options.ScanLibraryHealthAsync(progress, token);
            if (token.IsCancellationRequested || _isClosed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || token.IsCancellationRequested || !ReferenceEquals(_healthCts, cts)) return;
                _healthReport = report;
                _healthScanning = false;
                _healthScanProgress = null;
                _healthError = null;
                if (_healthSectionIndex < 0)
                {
                    _healthSectionIndex = report.CorruptProjects.Length > 0 ? 1
                        : report.MissingPreviews.Length > 0 ? 2
                        : report.OrphanedRecords.Length > 0 ? 3
                        : 0;
                }
                if (_activeTab == UsageStatsTab.Health)
                    RenderActiveTab(keepScroll: false);
            });
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed && ReferenceEquals(_healthCts, cts))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosed || !ReferenceEquals(_healthCts, cts)) return;
                    _healthScanning = false;
                    _healthScanProgress = null;
                });
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_isClosed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || !ReferenceEquals(_healthCts, cts)) return;
                _healthScanning = false;
                _healthScanProgress = null;
                _healthError = ex.Message;
                if (_activeTab == UsageStatsTab.Health)
                    RenderActiveTab(keepScroll: false);
            });
        }
    }

    private void RenderHealthTab()
    {
        if (_options.ScanLibraryHealthAsync is null)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE9D5", UiText.Get("维护与体检"),
                UiText.Get("壁纸库扫描服务尚未初始化。")));
            return;
        }

        if (_healthScanning && _healthReport is null)
        {
            _healthLoadingText = new TextBlock
            {
                Text = FormatHealthScanStatus(),
                FontSize = 14,
                LineHeight = 20,
                Foreground = _textPrimaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Typography.SetNumeralAlignment(_healthLoadingText, FontNumeralAlignment.Tabular);
            var loadingStack = new StackPanel
            {
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 48),
                Children =
                {
                    new ProgressRing { IsActive = true, Width = 34, Height = 34, Foreground = _accentBrush },
                    _healthLoadingText
                }
            };
            _contentHost.Children.Add(CreateCard(loadingStack, new Thickness(24)));
            return;
        }

        if (_healthReport is null)
        {
            if (!string.IsNullOrWhiteSpace(_healthError))
            {
                var errCard = BuildEmptyState("\uE783", UiText.Get("巡检失败"), _healthError);
                _contentHost.Children.Add(errCard);
                return;
            }
            StartHealthScan(force: false);
            return;
        }

        var report = _healthReport;
        string totalSize = report.TotalLibraryBytes > 0 ? MetricFormat.Size(report.TotalLibraryBytes).FullText : "0 B";
        string weStatus = report.WallpaperEngineDetected ? UiText.Get("已检测到 WE") : UiText.Get("未检测到 WE");

        // 1. 4-Card Health KPI Strip (1x4 >= 840 DIP, 2x2 < 840 DIP)
        var kpiGrid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        var sizeCard = BuildKpiCard(
            "\uEDA2",
            UiText.Get("壁纸库总占用"),
            totalSize,
            UiText.Format($"共 {report.TotalWallpapers:N0} 张 · {weStatus}"),
            _accentBrush);
        sizeCard.PointerPressed += (_, _) => SelectHealthSection(0);

        var corruptCard = BuildKpiCard(
            "\uE7BA",
            UiText.Get("残缺目录"),
            UiText.Format($"{report.CorruptProjects.Length:N0} 项"),
            report.CorruptProjects.Length > 0 ? UiText.Get("缺少 project.json 或异常") : UiText.Get("结构完整"),
            report.CorruptProjects.Length > 0 ? _dangerBrush : _successBrush);
        corruptCard.PointerPressed += (_, _) => SelectHealthSection(1);

        var previewCard = BuildKpiCard(
            "\uEB9F",
            UiText.Get("缺失预览"),
            UiText.Format($"{report.MissingPreviews.Length:N0} 项"),
            report.MissingPreviews.Length > 0 ? UiText.Get("缺少可读预览图") : UiText.Get("预览完整"),
            report.MissingPreviews.Length > 0 ? _warningBrush : _successBrush);
        previewCard.PointerPressed += (_, _) => SelectHealthSection(2);

        var orphanCard = BuildKpiCard(
            "\uE74D",
            UiText.Get("孤立配置"),
            UiText.Format($"{report.OrphanedRecords.Length:N0} 条"),
            report.OrphanedRecords.Length > 0 ? UiText.Get("可安全一键清理") : UiText.Get("配置整洁"),
            report.OrphanedRecords.Length > 0 ? _warningBrush : _successBrush);
        orphanCard.PointerPressed += (_, _) => SelectHealthSection(3);

        Border[] kpiCards = [sizeCard, corruptCard, previewCard, orphanCard];
        for (int i = 0; i < kpiCards.Length; i++)
        {
            int targetSection = i;
            var card = kpiCards[i];
            card.IsTabStop = true;
            card.UseSystemFocusVisuals = true;
            card.PointerEntered += (_, _) => card.BorderBrush = _borderStrongBrush;
            card.PointerExited += (_, _) => card.BorderBrush = _borderBrush;
            card.KeyDown += (_, ke) =>
            {
                if (ke.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
                {
                    ke.Handled = true;
                    SelectHealthSection(targetSection);
                }
            };
            kpiGrid.Children.Add(card);
        }
        _kpiGrid = kpiGrid;
        _kpiCards = kpiCards;
        _kpiTwoByTwo = null;
        ApplyKpiGridLayout(_root.ActualWidth > 0 ? _root.ActualWidth : DefaultWidthDip);
        _contentHost.Children.Add(kpiGrid);

        // 2. Type breakdown + Studio V2 SegmentedIconStrip section selector + rescan button
        var toolbarGrid = new Grid { ColumnSpacing = 10 };
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        SegmentedOption[] sectionOptions =
        [
            new(UiText.Format($"体积排行 Top {report.LargestWallpapers.Length:N0}")),
            new(UiText.Format($"残缺目录 ({report.CorruptProjects.Length:N0})")),
            new(UiText.Format($"缺失预览 ({report.MissingPreviews.Length:N0})")),
            new(UiText.Format($"孤立配置 ({report.OrphanedRecords.Length:N0})"))
        ];
        int activeSec = Math.Clamp(_healthSectionIndex < 0 ? 0 : _healthSectionIndex, 0, 3);
        var sectionStrip = new SegmentedIconStrip(sectionOptions, activeSec, _glassBrushes, UiText.Get("体检分类"))
        {
            MinWidth = 420
        };
        sectionStrip.SelectionChanged += idx => SelectHealthSection(idx);
        toolbarGrid.Children.Add(sectionStrip);

        if (report.SizeByType.Length > 0)
        {
            var typeParts = report.SizeByType.Take(4)
                .Select(t => $"{HealthTypeLabel(t.WallpaperType)} {t.Count:N0} ({MetricFormat.Size(t.Bytes).FullText})");
            var typeText = new TextBlock
            {
                Text = string.Join(" · ", typeParts),
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            Typography.SetNumeralAlignment(typeText, FontNumeralAlignment.Tabular);
            ToolTipService.SetToolTip(typeText, typeText.Text);
            RegisterScrolledShadowTarget(typeText);
            Grid.SetColumn(typeText, 1);
            toolbarGrid.Children.Add(typeText);
        }

        var rescanBtn = new Button
        {
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = !_healthScanning,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                    new TextBlock { Text = _healthScanning ? UiText.Get("扫描中…") : UiText.Get("重新扫描"), FontSize = 12 }
                }
            }
        };
        if (Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var rescanStyleObj) == true && rescanStyleObj is Style rescanStyle)
            rescanBtn.Style = rescanStyle;
        rescanBtn.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            StartHealthScan(force: true);
        };
        Grid.SetColumn(rescanBtn, 2);
        toolbarGrid.Children.Add(rescanBtn);
        _contentHost.Children.Add(toolbarGrid);

        // 3. Active section body
        var listPanel = new StackPanel { Spacing = 6 };
        switch (activeSec)
        {
            case 0:
                if (report.LargestWallpapers.Length == 0)
                {
                    listPanel.Children.Add(new TextBlock { Text = UiText.Get("暂无体积统计数据。"), FontSize = 13, Foreground = _textSecondaryBrush });
                }
                else
                {
                    long maxBytes = report.LargestWallpapers.Max(x => x.Bytes);
                    foreach (var item in report.LargestWallpapers)
                    {
                        double? ratio = maxBytes > 0 ? Math.Clamp(item.Bytes / (double)maxBytes, 0.03, 1.0) : null;
                        listPanel.Children.Add(BuildHealthItemRow(
                            item.Title,
                            HealthTypeLabel(item.WallpaperType),
                            item.ProjectJsonPath,
                            item.WorkshopId,
                            rightMetric: MetricFormat.Size(item.Bytes).FullText,
                            proportionRatio: ratio));
                    }
                }
                _contentHost.Children.Add(CreateCard(listPanel));
                break;

            case 1:
                if (report.CorruptProjects.Length == 0)
                {
                    listPanel.Children.Add(new TextBlock { Text = UiText.Get("未发现损坏或缺少 project.json 的工坊目录。"), FontSize = 13, Foreground = _textSecondaryBrush });
                }
                else
                {
                    foreach (var item in report.CorruptProjects)
                        listPanel.Children.Add(BuildHealthItemRow(item.Title, item.Detail, item.LocalPath, item.WorkshopId));
                }
                _contentHost.Children.Add(CreateCard(listPanel));
                break;

            case 2:
                if (report.MissingPreviews.Length == 0)
                {
                    listPanel.Children.Add(new TextBlock { Text = UiText.Get("所有已加载壁纸都有可读的预览图文件。"), FontSize = 13, Foreground = _textSecondaryBrush });
                }
                else
                {
                    foreach (var item in report.MissingPreviews)
                        listPanel.Children.Add(BuildHealthItemRow(item.Title, item.Detail, item.LocalPath, item.WorkshopId));
                }
                _contentHost.Children.Add(CreateCard(listPanel));
                break;

            case 3:
                RenderHealthOrphansCard(report);
                break;
        }
    }

    private void SelectHealthSection(int index)
    {
        if (_healthSectionIndex == index) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _healthSectionIndex = index;
        RenderActiveTab(keepScroll: false);
    }

    private void RenderHealthOrphansCard(LibraryHealthReport report)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = UiText.Get("只清理配置 JSON 中的失效条目并自动留 .previous 备份，绝不删除任何壁纸文件。"),
            FontSize = 13,
            LineHeight = 20,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.Wrap
        });

        if (report.OrphanedRecords.Length == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = UiText.Get("没有发现孤立的本地配置记录。"),
                FontSize = 13,
                Foreground = _textSecondaryBrush
            });
            _contentHost.Children.Add(CreateCard(panel));
            return;
        }

        var orphanList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Multiple,
            MaxHeight = 300
        };
        foreach (var rec in report.OrphanedRecords)
        {
            orphanList.Items.Add(new ListViewItem
            {
                Content = new TextBlock
                {
                    Text = rec.Label,
                    FontSize = 13,
                    Foreground = _textPrimaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                Tag = rec
            });
        }

        var selectAllBtn = new Button
        {
            Content = UiText.Get("全选"),
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 0, 12, 0)
        };
        if (Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var selAllObj) == true && selAllObj is Style selAllStyle)
            selectAllBtn.Style = selAllStyle;
        selectAllBtn.Click += (_, _) => orphanList.SelectAll();

        var cleanBtn = new Button
        {
            Content = UiText.Get("安全清理已勾选的孤立配置"),
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 0, 14, 0),
            IsEnabled = false
        };
        if (Application.Current?.Resources.TryGetValue("GlassPrimaryButtonStyle", out var styleObj) == true && styleObj is Style accentStyle)
            cleanBtn.Style = accentStyle;

        orphanList.SelectionChanged += (_, _) => cleanBtn.IsEnabled = orphanList.SelectedItems.Count > 0;

        cleanBtn.Click += async (_, _) =>
        {
            var chosen = orphanList.SelectedItems.OfType<ListViewItem>()
                .Select(i => i.Tag).OfType<OrphanConfigRecord>().ToArray();
            if (chosen.Length == 0) return;
            cleanBtn.IsEnabled = false;
            bool rebuilt = false;
            try
            {
                int cleaned = await Task.Run(() => LibraryHealthScanner.CleanupOrphanRecords(LocalDataPaths.ProfileDirectory, chosen));
                if (cleaned > 0 && !_isClosed)
                {
                    _options.NotifyToast?.Invoke(
                        UiText.Get("孤立配置已清理"),
                        UiText.Format($"已安全清理 {cleaned:N0} 条孤立配置记录（已保留 .previous 备份）。"));
                    if (_options.ReloadAfterHealthCleanupAsync is not null)
                        await _options.ReloadAfterHealthCleanupAsync();
                    if (!_isClosed && !_isHidden)
                    {
                        rebuilt = true;
                        StartHealthScan(force: true);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_isClosed)
                    _options.NotifyToast?.Invoke(UiText.Get("清理失败"), ex.Message);
            }
            finally
            {
                if (!rebuilt && !_isClosed && !_isHidden)
                    cleanBtn.IsEnabled = orphanList.SelectedItems.Count > 0;
            }
        };

        var actionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { selectAllBtn, cleanBtn }
        };

        panel.Children.Add(orphanList);
        panel.Children.Add(actionsRow);
        _contentHost.Children.Add(CreateCard(panel));
    }

    private Border BuildHealthItemRow(
        string title,
        string detail,
        string? localPath,
        string? workshopId,
        string? rightMetric = null,
        double? proportionRatio = null)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var topLine = new Grid { ColumnSpacing = 8 };
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            IsTextSelectionEnabled = true
        };
        ToolTipService.SetToolTip(titleBlock, title);
        topLine.Children.Add(titleBlock);
        if (!string.IsNullOrWhiteSpace(rightMetric))
        {
            var metricBlock = new TextBlock
            {
                Text = rightMetric,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textPrimaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
                IsTextSelectionEnabled = true
            };
            Typography.SetNumeralAlignment(metricBlock, FontNumeralAlignment.Tabular);
            Grid.SetColumn(metricBlock, 1);
            topLine.Children.Add(metricBlock);
        }
        info.Children.Add(topLine);

        if (proportionRatio is { } ratio)
            info.Children.Add(BuildProgressBar(ratio, _accentBrush, height: 3));

        var detailBlock = new TextBlock
        {
            Text = detail,
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(detailBlock, FontNumeralAlignment.Tabular);
        info.Children.Add(detailBlock);
        row.Children.Add(info);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            var openDir = new Button
            {
                Content = UiText.Get("本地目录"),
                Height = 32,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 0, 12, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12
            };
            if (Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var dirStyleObj) == true && dirStyleObj is Style dirStyle)
                openDir.Style = dirStyle;
            string target = localPath;
            openDir.Click += (_, _) => OpenHealthTargetLocation(target);
            actions.Children.Add(openDir);
        }
        if (ClassificationReviewQueue.IsWorkshopId(workshopId))
        {
            var ws = new HyperlinkButton
            {
                Content = UiText.Get("工坊页面"),
                Foreground = _accentBrush,
                Padding = new Thickness(6, 2, 6, 2),
                FontSize = 12,
                NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}")
            };
            actions.Children.Add(ws);
        }
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);

        return new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = _cardSubtleBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Child = row
        };
    }

    internal static void OpenHealthTargetLocation(string target)
    {
        ShellOpenHelper.TryOpenFolderOrSelectFile(target, out _);
    }

    internal static string HealthTypeLabel(string type) => type.Trim().ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "preset" => UiText.Get("预设"),
        "image" => UiText.Get("图片"),
        _ => UiText.Get("其他")
    };
}
