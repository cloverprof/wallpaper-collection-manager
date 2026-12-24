using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private const int CoverDecodeWidth = 320;

    private static readonly BilibiliTabKey[] TabOrder =
    [
        BilibiliTabKey.HighConfidence,
        BilibiliTabKey.AlreadyOwned,
        BilibiliTabKey.NeedsReview,
        BilibiliTabKey.SuspectedFakeCloudOnly,
        BilibiliTabKey.SuspectedCompilation,
        BilibiliTabKey.Unmatched,
        BilibiliTabKey.IgnoredNonWallpaper,
        BilibiliTabKey.History
    ];

    private sealed class TabControls
    {
        public required Button Button { get; init; }
        public required TextBlock LabelText { get; init; }
        public required TextBlock CountText { get; init; }
        public required Border AccentLine { get; init; }
    }

    private sealed class ImageSlot
    {
        public required Image Image { get; init; }
        public required Border Frame { get; init; }
        public TextBlock? Badge { get; init; }
        public TextBlock? Placeholder { get; init; }
        public CancellationTokenSource? Cts { get; set; }
        public int Generation { get; set; }
        public string? BoundKey { get; set; }

        public void CancelAndClear()
        {
            Generation++;
            BoundKey = null;
            if (Cts is not null)
            {
                try { Cts.Cancel(); } catch (ObjectDisposedException) { }
                Cts.Dispose();
                Cts = null;
            }
            try { Image.Source = null; } catch (Exception) { }
            if (Placeholder is not null)
                Placeholder.Visibility = Visibility.Visible;
        }
    }

    private sealed class RowController
    {
        public required string TemplateId { get; init; }
        public required Border RootBorder { get; init; }
        public BilibiliHarvestItem? BoundItem { get; set; }
        public BilibiliCleanupHistoryEntry? BoundHistory { get; set; }

        // Cover slots
        public ImageSlot? BiliCover { get; set; }

        public readonly List<ImageSlot> ExtraImageSlots = [];

        // Titles
        public HyperlinkButton? BiliTitleBtn { get; set; }
        public TextBlock? BiliTitleText { get; set; }
        public TextBlock? BiliSourceTag { get; set; }
        public readonly List<CandidateCell> Cells = [];
        public TextBlock? Warning { get; set; }
        public TextBlock? Summary { get; set; }
        public CompilationGroup? Group { get; set; }
        public CandidatePage? Page;
        public ComparisonRowLayout? LastLayout { get; set; }
        public Action<bool>? ArrangeAction { get; set; }
        public bool DeferredFetch;
        public bool InViewport { get; set; }
        public CheckBox? CleanupCheck { get; set; }

        // Expandable / Variant areas
        public StackPanel? ExpansionHost { get; set; }
        public Button? ExpandToggleBtn { get; set; }
        public StackPanel? CloudLinksHost { get; set; }
        public TextBox? SearchQueryBox { get; set; }
        public Button? SearchRunBtn { get; set; }
        public Button? ToggleCandidatePreviewBtn { get; set; }
        public Border? EmbeddedCandidateHost { get; set; }
        public TextBlock? StatusLineText { get; set; }
        public TextBlock? IgnoredBadgeText { get; set; }
        public HyperlinkButton? OpenExternalBtn { get; set; }

        // History row fields
        public TextBlock? HistoryTimeText { get; set; }
        public TextBlock? HistorySourceText { get; set; }
        public TextBlock? HistoryActionText { get; set; }
        public Button? HistoryIdsBtn { get; set; }
        public TextBlock? HistoryIdsText { get; set; }
        public StackPanel? HistoryExpandedIdsHost { get; set; }

        public void Recycle()
        {
            BoundItem = null;
            BoundHistory = null;
            BiliCover?.CancelAndClear();
            Group = null;
            Page?.Clear();
            InViewport = DeferredFetch = false;
            foreach (var cell in Cells) cell.Clear();
            foreach (var slot in ExtraImageSlots)
                slot.CancelAndClear();
            ExtraImageSlots.Clear();
            if (ExpansionHost is not null)
            {
                ExpansionHost.Children.Clear();
                ExpansionHost.Visibility = Visibility.Collapsed;
            }
            if (EmbeddedCandidateHost is not null)
            {
                EmbeddedCandidateHost.Child = null;
                EmbeddedCandidateHost.Visibility = Visibility.Collapsed;
            }
            if (CloudLinksHost is not null)
                CloudLinksHost.Children.Clear();
            if (HistoryExpandedIdsHost is not null)
            {
                HistoryExpandedIdsHost.Children.Clear();
                HistoryExpandedIdsHost.Visibility = Visibility.Collapsed;
            }
            if (SearchRunBtn is not null)
                SearchRunBtn.IsEnabled = true;
        }
    }

    private sealed class HarvestRowFactory : IElementFactory
    {
        private readonly BilibiliHarvestWindow _owner;
        private readonly Dictionary<string, Stack<UIElement>> _pools = new(StringComparer.Ordinal);

        public HarvestRowFactory(BilibiliHarvestWindow owner) => _owner = owner;

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            string templateId = ResolveTemplateId(args.Data);

            if (!_pools.TryGetValue(templateId, out var pool))
            {
                pool = new Stack<UIElement>();
                _pools[templateId] = pool;
            }

            UIElement element;
            if (pool.Count > 0)
            {
                element = pool.Pop();
            }
            else
            {
                var created = templateId switch
                {
                    "Compilation" => _owner.CreateSummaryRow(),
                    "Group" => _owner.CreateGroupRow(),
                    "Single" => _owner.CreateSingleRow(),
                    "SourceOnly" => _owner.CreateSourceOnlyRow(),
                    "History" => _owner.CreateHistoryRow(),
                    "Ignored" => _owner.CreateIgnoredRow(),
                    _ => _owner.CreateMatrix()
                };
                created.RootBorder.Tag = created;
                element = created.RootBorder;
            }

            var ctrl = (RowController)((FrameworkElement)element).Tag;
            _owner._realizedControllers.Add(ctrl);

            if (args.Data is BilibiliCleanupHistoryEntry historyEntry)
                _owner.BindHistoryRow(ctrl, historyEntry);
            else if (args.Data is BilibiliHarvestItem harvestItem)
                _owner.BindItemRow(ctrl, harvestItem);

            else if (args.Data is CompilationGroup group)
            {
                ctrl.Group = group;
                _owner.BindItemRow(ctrl, group.Item);
            }
            return element;
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is not FrameworkElement fe || fe.Tag is not RowController ctrl)
                return;

            ctrl.Recycle();
            _owner._realizedControllers.Remove(ctrl);

            if (!_pools.TryGetValue(ctrl.TemplateId, out var pool))
            {
                pool = new Stack<UIElement>();
                _pools[ctrl.TemplateId] = pool;
            }
            int limit = ctrl.TemplateId switch
            {
                "Single" => 10, "Ignored" => 16, "Matrix" => 4, "Group" or "Compilation" => 3, _ => 6
            };
            if (!_owner._isClosed && pool.Count < limit && _pools.Values.Sum(p => p.Count) < 40)
                pool.Push(fe);
        }

        public void ClearPools() => _pools.Clear();
    }

    private readonly Dictionary<BilibiliTabKey, TabControls> _tabControls = new();
    private readonly ObservableCollection<object> _activeRows = [];
    private readonly HashSet<RowController> _realizedControllers = [];
    private HarvestRowFactory? _rowFactory;

    private void InitializeCardsRepeater()
    {
        _rowFactory = new HarvestRowFactory(this);
        CardsRepeater.ItemTemplate = _rowFactory;
        CardsRepeater.ItemsSource = _activeRows;
        CardsScrollViewer.SizeChanged += OnCardsScrollViewerSizeChanged;
        double previousOffset = 0;
        CardsScrollViewer.ViewChanged += (_, _) =>
        {
            double offset = CardsScrollViewer.VerticalOffset;
            if (Math.Abs(offset - previousOffset) < 2) return;
            previousOffset = offset;
            foreach (var row in _realizedControllers)
                if (row.InViewport && row.DeferredFetch) UpdateAuthorRequests(row);
            ScheduleViewportVoteHydration();
        };
    }

    private void DisposeAllRealizedRows()
    {
        foreach (var ctrl in _realizedControllers.ToArray())
            ctrl.Recycle();
        _realizedControllers.Clear();
        _activeRows.Clear();
        _displayedRowKeys.Clear();
        CardsRepeater.ItemsSource = null;
        // NEVER set CardsRepeater.ItemTemplate = null (WinUI 3 ItemsRepeater throws ArgumentException("ItemTemplate")).
        _rowFactory?.ClearPools();
    }

    private static string ResolveTemplateId(object? data) => data switch
    {
        CompilationGroup => "Group",
        BilibiliCleanupHistoryEntry => "History",
        BilibiliHarvestItem item => BilibiliCompareViewModel.ResolveCardTemplate(item) switch
        {
            BilibiliCardTemplateKind.Ignored => "Ignored",
            BilibiliCardTemplateKind.Compilation => "Compilation",
            BilibiliCardTemplateKind.SourceOnly => "SourceOnly",
            _ => item.Candidates.Count == 1 ? "Single" : "Matrix"
        },
        _ => "Ignored"
    };

    private static string ResolveRowSyncKey(object? row) => row switch
    {
        CompilationGroup g => $"group:{g.Item.Key}:{g.Start}",
        BilibiliHarvestItem item => "item:" + item.Key,
        BilibiliCleanupHistoryEntry entry => $"hist:{entry.Bvid}:{entry.TimestampUtc.Ticks}",
        _ => ""
    };

    private void SetListVisibility(bool hasItems)
    {
        var emptyVis = hasItems ? Visibility.Collapsed : Visibility.Visible;
        var listVis = hasItems ? Visibility.Visible : Visibility.Collapsed;
        if (EmptyStatePanel.Visibility != emptyVis)
            EmptyStatePanel.Visibility = emptyVis;
        if (CardsScrollViewer.Visibility != listVis)
            CardsScrollViewer.Visibility = listVis;
    }

    private void ClearDisplayedRows()
    {
        if (_activeRows.Count > 0)
            _activeRows.Clear();
        _displayedRowKeys.Clear();
        SetListVisibility(hasItems: false);
        UpdateTabCleanupBar();
    }

    private void InitializeTabCleanupBar()
    {
        var toolbarHost = ToolbarRowHost;

        _tabCleanupBarIcon = new FontIcon
        {
            Glyph = "\uE946",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        _tabCleanupBarText = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _tabMarkAllRemovalLabel = new TextBlock
        {
            Text = UiText.Get("全部标为移出"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var markAllContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        markAllContent.Children.Add(new FontIcon
        {
            Glyph = "\uE73A",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        });
        markAllContent.Children.Add(_tabMarkAllRemovalLabel);
        _tabMarkAllRemovalButton = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(6),
            Content = markAllContent
        };
        _tabMarkAllRemovalButton.Click += (_, _) => ApplyInlineTabCleanup(markForRemoval: true);

        _tabKeepAllLabel = new TextBlock
        {
            Text = UiText.Get("全部保留"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var keepAllContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        keepAllContent.Children.Add(new FontIcon
        {
            Glyph = "\uE739",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        });
        keepAllContent.Children.Add(_tabKeepAllLabel);
        _tabKeepAllButton = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Content = keepAllContent
        };
        _tabKeepAllButton.Click += (_, _) => ApplyInlineTabCleanup(markForRemoval: false);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(_tabMarkAllRemovalButton);
        actions.Children.Add(_tabKeepAllButton);

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_tabCleanupBarIcon, 0);
        Grid.SetColumn(_tabCleanupBarText, 1);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(_tabCleanupBarIcon);
        grid.Children.Add(_tabCleanupBarText);
        grid.Children.Add(actions);

        _tabCleanupBarBorder = new Border
        {
            Height = 38,
            Padding = new Thickness(4, 0, 4, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = _borderHairlineBrush,
            Background = _transparentBrush,
            Visibility = Visibility.Collapsed,
            Child = grid
        };
        toolbarHost.Children.Add(_tabCleanupBarBorder);
        InitializeCandidateBar(toolbarHost);
    }

    private static bool SupportsInlineCleanupBar(BilibiliTabKey tab) =>
        tab is BilibiliTabKey.SuspectedFakeCloudOnly or BilibiliTabKey.Unmatched;

    private void UpdateTabCleanupBar()
    {
        UpdateCandidateBar();
        if (_isClosed || _tabCleanupBarBorder is null || _tabCleanupBarText is null
            || _tabMarkAllRemovalButton is null || _tabKeepAllButton is null)
            return;

        if (!SupportsInlineCleanupBar(_activeTab))
        {
            _tabCleanupBarBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var bucket = MapTabToBucket(_activeTab);
        if (bucket is null)
        {
            _tabCleanupBarBorder.Visibility = Visibility.Collapsed;
            return;
        }

        int totalInTab = 0;
        int cleanableInTab = 0;
        int markedInTab = 0;
        foreach (var item in _coordinator.Items)
        {
            if (item.Bucket != bucket.Value) continue;
            totalInTab++;
            if (item.CanCleanOnBilibili && !item.CleanedInSession)
            {
                cleanableInTab++;
                if (item.ShouldCleanup)
                    markedInTab++;
            }
        }

        if (totalInTab == 0)
        {
            _tabCleanupBarBorder.Visibility = Visibility.Collapsed;
            return;
        }

        _tabCleanupBarBorder.Visibility = Visibility.Visible;
        _tabCleanupBarText.Text = UiText.Format(
            $"本页共 {totalInTab} 条（已标移出 {markedInTab} 条）· 移出仅在点击「确认执行」后生效，可在「历史」中找回。");

        bool interactive = !_isScanning && !_isExecuting && cleanableInTab > 0;
        _tabMarkAllRemovalButton.IsEnabled = interactive && markedInTab < cleanableInTab;
        _tabKeepAllButton.IsEnabled = interactive && markedInTab > 0;
    }

    private void ApplyInlineTabCleanup(bool markForRemoval)
    {
        if (_isClosed || _isScanning || _isExecuting || !SupportsInlineCleanupBar(_activeTab))
            return;

        var bucket = MapTabToBucket(_activeTab);
        if (bucket is null) return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _undoSnapshot = null;
        _coordinator.SetCleanupForBucket(bucket.Value, markForRemoval);
        RefreshRealizedRowSelections();
        UpdateFooterSummary();
        PersistCheckpointNowIfIdle();
    }

    // ─── Unified 8-Tab Bar (created once, updated incrementally) ─────────────

    private void CreateTabs()
    {
        for (int i = TabGrid.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(TabGrid.Children[i], TabOverflowButton))
                TabGrid.Children.RemoveAt(i);
        }
        _tabControls.Clear();

        for (int i = 0; i < TabOrder.Length; i++)
        {
            var tab = TabOrder[i];
            var labelText = new TextBlock
            {
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var countText = new TextBlock
            {
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                Text = "0"
            };
            Typography.SetNumeralAlignment(countText, FontNumeralAlignment.Tabular);

            var content = new Grid
            {
                ColumnSpacing = 3,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(labelText, 0);
            Grid.SetColumn(countText, 1);
            content.Children.Add(labelText);
            content.Children.Add(countText);

            var accentLine = new Border
            {
                Height = 2,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(1),
                Visibility = Visibility.Collapsed
            };

            var root = new Grid();
            root.Children.Add(content);
            root.Children.Add(accentLine);

            var btn = new Button
            {
                Content = root,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(3, 0, 3, 0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                Background = _transparentBrush,
                Tag = tab
            };
            btn.Click += (_, _) => OnTabClicked(tab);
            Grid.SetColumn(btn, i);
            TabGrid.Children.Add(btn);

            _tabControls[tab] = new TabControls
            {
                Button = btn,
                LabelText = labelText,
                CountText = countText,
                AccentLine = accentLine
            };
        }
    }

    private void OnTabClicked(BilibiliTabKey tab)
    {
        if (_activeTab == tab) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _activeTab = tab;
        _userSwitchedTab = true;
        UpdateTabVisuals();
        RenderActiveTab();
        UpdateFooterSummary(_lastSummary);
        PersistCheckpointNowIfIdle();
    }

    private void UpdateTabLabels()
    {
        foreach (var (tab, tc) in _tabControls)
        {
            var (label, tooltip) = GetTabLabelAndTooltip(tab);
            tc.LabelText.Text = label;
            ToolTipService.SetToolTip(tc.Button, tooltip);
            AutomationProperties.SetName(tc.Button, $"{label} {tc.CountText.Text}");
        }
    }

    private static (string Label, string Tooltip) GetTabLabelAndTooltip(BilibiliTabKey tab) => tab switch
    {
        BilibiliTabKey.HighConfidence => (
            UiText.Get("已匹配"),
            UiText.Get("已按工坊 ID 或封面高置信度匹配，默认勾选订阅并在成功后移出。")),
        BilibiliTabKey.AlreadyOwned => (
            UiText.Get("已拥有"),
            UiText.Get("本地库或 Steam 已存在对应壁纸，默认不移出，可按需勾选。")),
        BilibiliTabKey.NeedsReview => (
            UiText.Get("待确认"),
            UiText.Get("匹配分数中等或标题有差异，请核对候选后再决定。")),
        BilibiliTabKey.SuspectedFakeCloudOnly => (
            UiText.Get("非工坊"),
            UiText.Get("未找到工坊 ID，仅检测到网盘链接，禁止自动订阅。")),
        BilibiliTabKey.SuspectedCompilation => (
            UiText.Get("多图合集"),
            UiText.Get("疑似合集或包含多个壁纸，默认不移出。")),
        BilibiliTabKey.Unmatched => (
            UiText.Get("未匹配"),
            UiText.Get("未找到匹配壁纸，可输入关键词重搜或导出给 AI。")),
        BilibiliTabKey.IgnoredNonWallpaper => (
            UiText.Get("已忽略"),
            UiText.Get("非壁纸视频，不加载封面，不参与订阅或移出。")),
        _ => (
            UiText.Get("历史"),
            UiText.Get("已从稍后再看或收藏夹移出的视频记录，可随时点击找回。"))
    };

    private void UpdateTabVisuals()
    {
        foreach (var (tab, tc) in _tabControls)
        {
            bool active = tab == _activeTab;
            // Astra 2.2: clean 2 DIP accent bottom underline only — NO glowing filled tab rectangles.
            tc.Button.Background = _transparentBrush;
            tc.LabelText.Foreground = active ? _textPrimaryBrush : _textSecondaryBrush;
            tc.CountText.Foreground = _textSecondaryBrush;
            tc.CountText.Opacity = 1.0;
            tc.LabelText.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            tc.CountText.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            tc.AccentLine.Background = _tabAccentLineBrush;
            tc.AccentLine.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateTabOverflowLayout();
    }

    private void UpdateTabOverflowLayout()
    {
        if (_tabControls.Count == 0 || TabOverflowButton is null) return;
        bool compact = Root.ActualWidth > 0 && Root.ActualWidth < 1040;
        var overflowTabs = new List<BilibiliTabKey>();

        for (int i = 0; i < TabOrder.Length; i++)
        {
            var tab = TabOrder[i];
            if (!_tabControls.TryGetValue(tab, out var tc)) continue;
            bool tuck = compact && i >= 6 && tab != _activeTab;
            var targetVis = tuck ? Visibility.Collapsed : Visibility.Visible;
            if (tc.Button.Visibility != targetVis)
                tc.Button.Visibility = targetVis;
            var targetColWidth = tuck ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            if (TabGrid.ColumnDefinitions[i].Width != targetColWidth)
                TabGrid.ColumnDefinitions[i].Width = targetColWidth;
            if (tuck) overflowTabs.Add(tab);
        }

        TabOverflowButton.Visibility = overflowTabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (overflowTabs.Count > 0 && TabOverflowFlyout is not null)
        {
            TabOverflowFlyout.Items.Clear();
            foreach (var tab in overflowTabs)
            {
                var (label, _) = GetTabLabelAndTooltip(tab);
                var count = _tabControls[tab].CountText.Text;
                var item = new MenuFlyoutItem { Text = $"{label}  {count}" };
                var target = tab;
                item.Click += (_, _) => OnTabClicked(target);
                TabOverflowFlyout.Items.Add(item);
            }
        }
    }

    private void RefreshHistoryCountCache()
    {
        try
        {
            _cachedHistoryCount = _coordinator.HistoryStore.LoadEntries().Count;
        }
        catch (Exception)
        {
            _cachedHistoryCount = 0;
        }
    }

    private void UpdateProgressiveChromeVisibility()
    {
        bool showResultsChrome = _coordinator.Items.Count > 0
            || _isScanning
            || _activeRestoredCheckpoint is not null
            || _cachedHistoryCount > 0
            || _activeTab == BilibiliTabKey.History;
        var vis = showResultsChrome ? Visibility.Visible : Visibility.Collapsed;
        if (TabBarBorder.Visibility != vis)
            TabBarBorder.Visibility = vis;
        if (FooterCard.Visibility != vis)
            FooterCard.Visibility = vis;
    }

    private void UpdateTabCounts(BilibiliHarvestAnalysisSummary summary)
    {
        var counts = BilibiliTabCounts.FromSummary(summary, _cachedHistoryCount);
        foreach (var (tab, tc) in _tabControls)
        {
            int c = counts.Get(tab);
            tc.CountText.Text = c.ToString("N0", CultureInfo.InvariantCulture);
            AutomationProperties.SetName(tc.Button, $"{tc.LabelText.Text} {c}");
        }
        UpdateProgressiveChromeVisibility();
    }

    private static BilibiliHarvestBucket? MapTabToBucket(BilibiliTabKey tab) => tab switch
    {
        BilibiliTabKey.HighConfidence => BilibiliHarvestBucket.HighConfidence,
        BilibiliTabKey.AlreadyOwned => BilibiliHarvestBucket.AlreadyOwned,
        BilibiliTabKey.NeedsReview => BilibiliHarvestBucket.NeedsReview,
        BilibiliTabKey.SuspectedFakeCloudOnly => BilibiliHarvestBucket.SuspectedFakeCloudOnly,
        BilibiliTabKey.SuspectedCompilation => BilibiliHarvestBucket.SuspectedCompilation,
        BilibiliTabKey.Unmatched => BilibiliHarvestBucket.Unmatched,
        BilibiliTabKey.IgnoredNonWallpaper => BilibiliHarvestBucket.IgnoredNonWallpaper,
        _ => null
    };

    private static BilibiliTabKey MapBucketToTab(BilibiliHarvestBucket bucket) => bucket switch
    {
        BilibiliHarvestBucket.HighConfidence => BilibiliTabKey.HighConfidence,
        BilibiliHarvestBucket.AlreadyOwned => BilibiliTabKey.AlreadyOwned,
        BilibiliHarvestBucket.NeedsReview => BilibiliTabKey.NeedsReview,
        BilibiliHarvestBucket.SuspectedFakeCloudOnly => BilibiliTabKey.SuspectedFakeCloudOnly,
        BilibiliHarvestBucket.SuspectedCompilation => BilibiliTabKey.SuspectedCompilation,
        BilibiliHarvestBucket.Unmatched => BilibiliTabKey.Unmatched,
        _ => BilibiliTabKey.IgnoredNonWallpaper
    };

    private void UpdateFooterSummary(BilibiliHarvestAnalysisSummary? providedSummary = null)
    {
        if (_isClosed) return;
        UpdateProgressiveChromeVisibility();
        var s = providedSummary ?? _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = s;
        int kept = Math.Max(0, s.TotalScanned - s.SelectedToCleanupVideoCount);

        bool hasBatchActions = _activeTab == BilibiliTabKey.History
            ? _cachedHistoryCount > 0 && !_isScanning && !_isExecuting
            : s.TotalScanned > 0 && !_isScanning && !_isExecuting;

        BatchActionsButton.IsEnabled = hasBatchActions;

        if (s.TotalScanned == 0)
        {
            FooterSummaryText.Text = UiText.Get("扫描或导入后可在此确认操作");
            ExportReportButton.IsEnabled = false;
            ExecuteActionsButton.IsEnabled = false;
            UpdateTabCleanupBar();
            return;
        }

        FooterSummaryText.Text = UiText.Format($"待订阅 {s.UniqueWorkshopIdsToSubscribe} 项 · 待移出 {s.SelectedToCleanupVideoCount} 条 · 保留 {kept} 条");
        ExportReportButton.IsEnabled = !_isScanning && !_isExecuting;
        ExecuteActionsButton.IsEnabled = !_isScanning && !_isExecuting
            && (s.UniqueWorkshopIdsToSubscribe > 0 || s.SelectedToCleanupVideoCount > 0);
        UpdateTabCleanupBar();
    }

    private void OnBatchActionsFlyoutOpening(object? sender, object e) => PopulateBatchActionsMenu();

    private void PopulateBatchActionsMenu()
    {
        BatchActionsFlyout.Items.Clear();

        if (_activeTab == BilibiliTabKey.History)
        {
            var clearHistory = new MenuFlyoutItem
            {
                Text = UiText.Format($"清空历史（{_cachedHistoryCount} 条）"),
                IsEnabled = _cachedHistoryCount > 0 && !_isScanning && !_isExecuting,
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            clearHistory.Click += async (_, _) =>
            {
                try { await ConfirmAndClearHistoryAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_isClosed) _options.ShowToast(UiText.Get("清空失败"), ex.Message);
                }
            };
            BatchActionsFlyout.Items.Add(clearHistory);
            return;
        }

        var bucket = MapTabToBucket(_activeTab);
        if (bucket is null) return;

        int bucketCount = _coordinator.Items.Count(i => i.Bucket == bucket.Value);
        if (bucket.Value is BilibiliHarvestBucket.HighConfidence or BilibiliHarvestBucket.NeedsReview)
        {
            var policy = Preferences.GetPolicyForBucket(bucket.Value);
            var selectAutoOnly = new MenuFlyoutItem
            {
                Text = UiText.Get("全选首项（仅自动行）"),
                IsEnabled = bucketCount > 0 && !_isScanning && !_isExecuting,
                Icon = new FontIcon { Glyph = "\uE73E" }
            };
            selectAutoOnly.Click += (_, _) =>
                FinishBatch(_coordinator.BatchSelectFirstInBucket(bucket.Value, policy, autoCleanupOnSelect: null, includeManualRows: false).UndoSnapshot);

            var selectAllInclManual = new MenuFlyoutItem
            {
                Text = UiText.Get("全选首项（含手选）"),
                IsEnabled = bucketCount > 0 && !_isScanning && !_isExecuting,
                Icon = new FontIcon { Glyph = "\uE8B3" }
            };
            selectAllInclManual.Click += (_, _) =>
                FinishBatch(_coordinator.BatchSelectFirstInBucket(bucket.Value, policy, autoCleanupOnSelect: null, includeManualRows: true).UndoSnapshot);

            var unselectAll = new MenuFlyoutItem
            {
                Text = UiText.Get("全不选"),
                IsEnabled = bucketCount > 0 && !_isScanning && !_isExecuting,
                Icon = new FontIcon { Glyph = "\uE711" }
            };
            unselectAll.Click += (_, _) =>
                FinishBatch(_coordinator.BatchClearSubscriptionsInBucket(bucket.Value).UndoSnapshot);

            var resetAuto = new MenuFlyoutItem
            {
                Text = UiText.Get("恢复自动"),
                IsEnabled = bucketCount > 0 && !_isScanning && !_isExecuting,
                Icon = new FontIcon { Glyph = "\uE72C" }
            };
            resetAuto.Click += (_, _) =>
                FinishBatch(_coordinator.BatchResetAutoInBucket(bucket.Value, policy).UndoSnapshot);

            BatchActionsFlyout.Items.Add(selectAutoOnly);
            BatchActionsFlyout.Items.Add(selectAllInclManual);
            BatchActionsFlyout.Items.Add(unselectAll);
            BatchActionsFlyout.Items.Add(resetAuto);
            BatchActionsFlyout.Items.Add(new MenuFlyoutSeparator());
        }

        if (bucket.Value != BilibiliHarvestBucket.IgnoredNonWallpaper)
        {
            var selectAll = new MenuFlyoutItem
            {
                Text = UiText.Format($"勾选本分类移出（{bucketCount} 条）"),
                IsEnabled = bucketCount > 0 && !_isScanning && !_isExecuting,
                Icon = new FontIcon { Glyph = "\uE73A" }
            };
            selectAll.Click += (_, _) =>
            {
                _undoSnapshot = null;
                _coordinator.SetCleanupForBucket(bucket.Value, true);
                RefreshRealizedRowSelections();
                UpdateFooterSummary();
                PersistCheckpointNowIfIdle();
            };

            var clearAll = new MenuFlyoutItem
            {
                Text = UiText.Format($"取消本分类移出（{bucketCount} 条）"),
                IsEnabled = bucketCount > 0 && !_isScanning && !_isExecuting,
                Icon = new FontIcon { Glyph = "\uE739" }
            };
            clearAll.Click += (_, _) =>
            {
                _undoSnapshot = null;
                _coordinator.SetCleanupForBucket(bucket.Value, false);
                RefreshRealizedRowSelections();
                UpdateFooterSummary();
                PersistCheckpointNowIfIdle();
            };

            BatchActionsFlyout.Items.Add(selectAll);
            BatchActionsFlyout.Items.Add(clearAll);
        }

        if (bucket.Value is BilibiliHarvestBucket.Unmatched or BilibiliHarvestBucket.NeedsReview)
        {
            if (BatchActionsFlyout.Items.Count > 0)
                BatchActionsFlyout.Items.Add(new MenuFlyoutSeparator());

            var exportAi = new MenuFlyoutItem
            {
                Text = UiText.Format($"导出本分类给 AI（{bucketCount} 条）"),
                IsEnabled = bucketCount > 0 && !_isScanning && !_isExecuting,
                Icon = new FontIcon { Glyph = "\uEDE1" }
            };
            exportAi.Click += async (_, _) =>
            {
                try
                {
                    var targetVideos = _coordinator.Items.Where(i => i.Bucket == bucket.Value).Select(i => i.Video).ToArray();
                    if (targetVideos.Length == 0) return;
                    string json = BilibiliAiBridge.ExportPendingForAiJson(targetVideos);
                    string? saved = await SaveJsonWithPickerAsync($"bilibili-{bucket.Value}-{DateTime.Now:yyyyMMdd-HHmm}.json", json);
                    if (saved is not null && !_isClosed)
                    {
                        CopyTextToClipboard(BilibiliAiBridge.GenerateAiAgentPrompt(saved));
                        _options.ShowToast(UiText.Get("已导出并复制提示词"), System.IO.Path.GetFileName(saved));
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_isClosed)
                        _options.ShowToast(UiText.Get("导出失败"), ex.Message);
                }
            };
            BatchActionsFlyout.Items.Add(exportAi);
        }

        if (BatchActionsFlyout.Items.Count == 0)
        {
            BatchActionsFlyout.Items.Add(new MenuFlyoutItem
            {
                Text = UiText.Get("当前分类无批量操作"),
                IsEnabled = false
            });
        }
    }

    private async Task ConfirmAndClearHistoryAsync()
    {
        if (_cachedHistoryCount == 0 || _isScanning || _isExecuting || _isDialogOpen) return;

        var dialog = new ContentDialog
        {
            Title = UiText.Get("清空历史"),
            Content = new TextBlock
            {
                Text = UiText.Format($"确定要清空全部 {_cachedHistoryCount} 条移出历史吗？此操作无法撤销。"),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = UiText.Get("确认清空"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close
        };

        var answer = await TryShowDialogAsync(dialog);
        if (answer != ContentDialogResult.Primary || _isClosed || _isScanning || _isExecuting) return;

        try
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            _coordinator.HistoryStore.ClearHistory();
            RefreshHistoryCountCache();
            UpdateTabCounts(_lastSummary ?? _coordinator.BuildSummary(isDryRunOverride: true));
            RenderActiveTab();
            UpdateFooterSummary(_lastSummary);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("清空失败"), ex.Message);
        }
    }

    // ─── Tab Rendering & Incremental Live Append ─────────────────────────────

    private void RenderActiveTab(bool rebindRealized = false)
    {
        if (_activeTab == BilibiliTabKey.History)
        {
            UpdateTabCleanupBar();
            var entries = _coordinator.HistoryStore.LoadEntries();
            _cachedHistoryCount = entries.Count;
            if (entries.Count == 0)
            {
                if (_activeRows.Count > 0) _activeRows.Clear();
                _displayedRowKeys.Clear();
                SetListVisibility(hasItems: false);
                EmptyStateTitle.Text = UiText.Get("暂无移出历史");
                EmptyStateSubtitle.Text = UiText.Get("被移出「稍后再看」或收藏夹的视频会记录在这里，方便点击找回。");
                return;
            }

            ReconcileActiveRows(entries, rebindRealized: false);
            return;
        }

        var bucket = MapTabToBucket(_activeTab)!.Value;
        var items = _coordinator.Items.Where(i => i.Bucket == bucket).ToArray();
        UpdateTabCleanupBar();
        if (items.Length == 0)
        {
            if (_activeRows.Count > 0) _activeRows.Clear();
            _displayedRowKeys.Clear();
            SetListVisibility(hasItems: false);
            if (_isScanning)
            {
                EmptyStateTitle.Text = UiText.Get("正在扫描…");
                EmptyStateSubtitle.Text = UiText.Get("该分类下暂未发现条目，扫描结果会实时追加到这里。");
            }
            else if (_coordinator.Items.Count == 0)
            {
                EmptyStateTitle.Text = UiText.Get("暂无扫描结果");
                EmptyStateSubtitle.Text = UiText.Get("扫码登录后选择来源开始扫描，或切换到「JSON 导入」。");
            }
            else
            {
                EmptyStateTitle.Text = UiText.Get("当前分类暂无视频");
                EmptyStateSubtitle.Text = UiText.Get("可切换上方其他分类标签查看结果。");
            }
            return;
        }

        if (_expandedCompilations.Count == 0) ReconcileActiveRows(items, rebindRealized);
        else ReconcileActiveRows(items.SelectMany(ExpandedRows).ToArray(), rebindRealized);
    }

    private void ReconcileActiveRows<T>(IReadOnlyList<T> targetItems, bool rebindRealized) where T : class
    {
        var currentKeys = new string[_activeRows.Count];
        for (int i = 0; i < _activeRows.Count; i++)
            currentKeys[i] = ResolveRowSyncKey(_activeRows[i]);

        var targetKeys = new string[targetItems.Count];
        for (int i = 0; i < targetItems.Count; i++)
            targetKeys[i] = ResolveRowSyncKey(targetItems[i]);

        var plan = RowListSyncPlanner.Plan(currentKeys, targetKeys, StringComparer.Ordinal);
        SetListVisibility(hasItems: true);

        switch (plan.Kind)
        {
            case RowListSyncKind.NoOp:
                break;

            case RowListSyncKind.AppendTail:
                for (int i = plan.Index; i < targetItems.Count; i++)
                {
                    var row = targetItems[i];
                    if (row is BilibiliHarvestItem item)
                    {
                        if (_displayedRowKeys.Add(item.Key))
                            _activeRows.Add(item);
                    }
                    else
                    {
                        _activeRows.Add(row);
                    }
                }
                break;

            case RowListSyncKind.RemoveAt:
                if (plan.Index >= 0 && plan.Index < _activeRows.Count)
                {
                    if (_activeRows[plan.Index] is BilibiliHarvestItem removed)
                        _displayedRowKeys.Remove(removed.Key);
                    _activeRows.RemoveAt(plan.Index);
                }
                break;

            default:
                _activeRows.Clear();
                _displayedRowKeys.Clear();
                foreach (var row in targetItems)
                {
                    if (row is BilibiliHarvestItem item)
                    {
                        if (_displayedRowKeys.Add(item.Key))
                            _activeRows.Add(item);
                    }
                    else
                    {
                        _activeRows.Add(row);
                    }
                }
                return;
        }

        if (rebindRealized)
            RebindRealizedHarvestRows();
    }

    private void RebindRealizedHarvestRows()
    {
        List<int>? templateChangedIndices = null;
        foreach (var ctrl in _realizedControllers.ToArray())
        {
            if (ctrl.BoundItem is not { } item) continue;
            string expectedTemplate = ResolveTemplateId((object?)ctrl.Group ?? item);
            if (!string.Equals(ctrl.TemplateId, expectedTemplate, StringComparison.Ordinal))
            {
                int idx = _activeRows.IndexOf(item);
                if (idx >= 0)
                    (templateChangedIndices ??= []).Add(idx);
                continue;
            }
            BindItemRow(ctrl, item);
        }

        if (templateChangedIndices is null) return;
        foreach (int idx in templateChangedIndices)
        {
            if (idx < 0 || idx >= _activeRows.Count) continue;
            var item = _activeRows[idx];
            _activeRows.RemoveAt(idx);
            _activeRows.Insert(idx, item);
        }
    }

    private void FlushPendingScanItems()
    {
        var activeBucket = MapTabToBucket(_activeTab);
        int appended = 0;

        while (_pendingScanItems.TryDequeue(out var item))
        {
            if (activeBucket is { } b && item.Bucket == b && _displayedRowKeys.Add(item.Key))
            {
                _activeRows.Add(item);
                appended++;
            }
        }

        if (appended > 0)
        {
            SetListVisibility(hasItems: true);
            UpdateTabCleanupBar();
        }
    }

    // ─── In-place Realized Row Updaters (zero full-list rebuild!) ─────────────

    private void UpdateRealizedCoverSizes(BilibiliCoverSize _)
    {
        foreach (var ctrl in _realizedControllers)
            ctrl.ArrangeAction?.Invoke(true);
    }

    private void RefreshRealizedRowSelections()
    {
        foreach (var ctrl in _realizedControllers)
        {
            if (ctrl.BoundItem is not { } item) continue;
            UpdateSelection(ctrl, item);
            if (ctrl.SearchRunBtn is not null)
                ctrl.SearchRunBtn.IsEnabled = !_isScanning && !_isExecuting;
        }
    }

    private int GetActiveCandidateIndex(BilibiliHarvestItem item)
    {
        if (item.Candidates.Count == 0) return -1;
        if (_activeCandidateIndex.TryGetValue(item.Key, out int saved))
            return Math.Clamp(saved, 0, item.Candidates.Count - 1);
        if (item.ActiveWorkshopId is { } active)
            for (int i = 0; i < item.Candidates.Count; i++)
                if (item.Candidates[i].Item.Id == active) return i;
        return Math.Max(0, BilibiliCompareViewModel.FindSingleSelectedCandidateIndex(item));
    }

    // ─── Shared Building Blocks ──────────────────────────────────────────────

    private (Border Frame, ImageSlot Slot) CreateCoverPairSlot(string badgeLabel, double width, double height, Action onClicked)
    {
        var img = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var placeholder = new TextBlock
        {
            Text = UiText.Get("暂无封面"),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textSecondaryBrush
        };
        var badge = new Border
        {
            Height = 18,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(5, 5, 0, 0),
            CornerRadius = new CornerRadius(4),
            Background = _badgeOverlayBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = badgeLabel,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = _badgeTextBrush,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var inner = new Grid();
        inner.Children.Add(placeholder);
        inner.Children.Add(img);
        inner.Children.Add(badge);

        var frame = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(6),
            Background = _coverFallbackBrush,
            Child = inner,
            VerticalAlignment = VerticalAlignment.Center
        };
        frame.Tapped += (_, e) =>
        {
            e.Handled = true;
            onClicked();
        };
        ToolTipService.SetToolTip(frame, UiText.Get("点击并排放大对比封面"));

        var slot = new ImageSlot { Image = img, Frame = frame, Badge = (TextBlock)badge.Child, Placeholder = placeholder };
        return (frame, slot);
    }

    private TextBlock CreateSpecText(double size, FontWeight weight)
    {
        double lineHeight = Math.Ceiling(size * 1.55);
        return new()
        {
            FontSize = size,
            FontWeight = weight,
            Foreground = _textPrimaryBrush,
            Height = lineHeight,
            LineHeight = lineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
    }

    private (HyperlinkButton Button, TextBlock Text) CreateSingleLineTitleLink(double fontSize, FontWeight weight)
    {
        var text = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var btn = new HyperlinkButton
        {
            Content = text,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            MinHeight = 21,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        return (btn, text);
    }

    private RowController CreateSourceOnlyRow()
    {
        var ctrl = new RowController
        {
            TemplateId = "SourceOnly",
            RootBorder = CreateCardBorder(minHeight: 88, padding: new Thickness(12, 8, 12, 8))
        };

        var outerStack = new StackPanel { Spacing = 6 };
        var mainGrid = new Grid { ColumnSpacing = 12 };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(144) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var (biliFrame, biliSlot) = CreateCoverPairSlot(UiText.Get("B站"), 144, 81, () => _ = InspectRowAsync(ctrl));
        ctrl.BiliCover = biliSlot;
        Grid.SetColumn(biliFrame, 0);
        mainGrid.Children.Add(biliFrame);

        var rightStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };

        // Row 1: Title + Cleanup Checkbox
        var topRow = new Grid { ColumnSpacing = 10 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var (biliBtn, biliText) = CreateSingleLineTitleLink(14, FontWeights.SemiBold);
        var cleanCheck = new CheckBox
        {
            Content = UiText.Get("移出稍后再看"),
            MinWidth = 0,
            Padding = new Thickness(6, 0, 0, 0),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        cleanCheck.Click += (_, _) => OnCleanupCheckClicked(ctrl);
        Grid.SetColumn(cleanCheck, 1);
        topRow.Children.Add(biliBtn);
        topRow.Children.Add(cleanCheck);
        rightStack.Children.Add(topRow);

        // Row 2: Status / Cloud links + optional "查看候选" toggle
        var midRow = new Grid { ColumnSpacing = 8 };
        midRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        midRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var statusStack = new StackPanel { Spacing = 3 };
        var statusText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var cloudLinksHost = new StackPanel { Spacing = 3 };
        var statusRow = Columns(6, -1, 0);
        Place(statusRow, RemovalWarning(ctrl), 0);
        Place(statusRow, statusText, 1);
        statusStack.Children.Add(statusRow);
        statusStack.Children.Add(cloudLinksHost);
        midRow.Children.Add(statusStack);

        var previewBtn = new Button
        {
            Content = UiText.Get("查看候选"),
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5),
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Top
        };
        previewBtn.Click += (_, _) => ToggleSourceCandidatePreview(ctrl);
        Grid.SetColumn(previewBtn, 1);
        midRow.Children.Add(previewBtn);
        rightStack.Children.Add(midRow);

        // Row 3: Compact 30px manual re-search bar
        var searchRow = new Grid { ColumnSpacing = 6 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var queryBox = new TextBox
        {
            PlaceholderText = UiText.Get("输入工坊 ID 或关键词"),
            FontSize = 12,
            Height = 30
        };
        var searchBtn = new Button
        {
            Content = UiText.Get("重新搜索"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(6)
        };
        searchBtn.Click += async (_, _) =>
        {
            try { await RunInlineReSearchAsync(ctrl, queryBox, searchBtn); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_isClosed) _options.ShowToast(UiText.Get("重搜失败"), ex.Message);
            }
        };
        queryBox.KeyDown += async (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                try { await RunInlineReSearchAsync(ctrl, queryBox, searchBtn); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_isClosed) _options.ShowToast(UiText.Get("重搜失败"), ex.Message);
                }
            }
        };
        Grid.SetColumn(searchBtn, 1);
        searchRow.Children.Add(queryBox);
        searchRow.Children.Add(searchBtn);
        rightStack.Children.Add(searchRow);

        Grid.SetColumn(rightStack, 1);
        mainGrid.Children.Add(rightStack);

        var embeddedCandHost = new Border { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        ctrl.EmbeddedCandidateHost = embeddedCandHost;
        ctrl.BiliTitleBtn = biliBtn;
        ctrl.BiliTitleText = biliText;
        ctrl.CleanupCheck = cleanCheck;
        ctrl.StatusLineText = statusText;
        ctrl.CloudLinksHost = cloudLinksHost;
        ctrl.ToggleCandidatePreviewBtn = previewBtn;
        ctrl.SearchQueryBox = queryBox;
        ctrl.SearchRunBtn = searchBtn;

        outerStack.Children.Add(mainGrid);
        outerStack.Children.Add(embeddedCandHost);
        ctrl.RootBorder.Child = outerStack;
        AttachRowKeyboardShortcuts(ctrl);
        return ctrl;
    }

    // ─── Template 4: Ignored Non-Wallpaper Row (36px, ZERO image decode) ─────

    private RowController CreateIgnoredRow()
    {
        var ctrl = new RowController
        {
            TemplateId = "Ignored",
            RootBorder = CreateCardBorder(minHeight: 36, padding: new Thickness(12, 0, 12, 0))
        };
        ctrl.RootBorder.Height = 36;

        var grid = new Grid { ColumnSpacing = 12, VerticalAlignment = VerticalAlignment.Center };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var srcText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var (titleBtn, titleText) = CreateSingleLineTitleLink(13, FontWeights.Normal);
        var badgeText = new TextBlock
        {
            Text = UiText.Get("非壁纸视频"),
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var openBtn = new HyperlinkButton
        {
            Content = "↗",
            FontSize = 13,
            Padding = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        Grid.SetColumn(srcText, 0);
        Grid.SetColumn(titleBtn, 1);
        Grid.SetColumn(badgeText, 2);
        Grid.SetColumn(openBtn, 3);
        grid.Children.Add(srcText);
        grid.Children.Add(titleBtn);
        grid.Children.Add(badgeText);
        grid.Children.Add(openBtn);

        ctrl.BiliSourceTag = srcText;
        ctrl.BiliTitleBtn = titleBtn;
        ctrl.BiliTitleText = titleText;
        ctrl.IgnoredBadgeText = badgeText;
        ctrl.OpenExternalBtn = openBtn;
        ctrl.RootBorder.Child = grid;
        return ctrl;
    }

    // ─── Template 5: Cleanup History Row (44px single-line + expandable IDs) ──

    private RowController CreateHistoryRow()
    {
        var ctrl = new RowController
        {
            TemplateId = "History",
            RootBorder = CreateCardBorder(minHeight: 44, padding: new Thickness(12, 6, 12, 6))
        };

        var outerStack = new StackPanel { Spacing = 4 };
        var grid = new Grid { ColumnSpacing = 10, MinHeight = 30, VerticalAlignment = VerticalAlignment.Center };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var timeText = new TextBlock { FontSize = 12, Foreground = _textSecondaryBrush, VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(timeText, FontNumeralAlignment.Tabular);
        var (titleBtn, titleText) = CreateSingleLineTitleLink(13.5, FontWeights.Normal);
        var srcText = new TextBlock { FontSize = 12.5, Foreground = _textSecondaryBrush, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var actionText = new TextBlock { FontSize = 12.5, Foreground = _textPrimaryBrush, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var idsText = new TextBlock { FontSize = 12.5, Foreground = _textSecondaryBrush, VerticalAlignment = VerticalAlignment.Center };
        var idsBtn = new Button
        {
            Content = idsText,
            Padding = new Thickness(4, 2, 4, 2),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        idsBtn.Click += (_, _) => ToggleHistoryIdsExpansion(ctrl);
        var openBtn = new HyperlinkButton { Content = "↗", FontSize = 13, Padding = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };

        Grid.SetColumn(timeText, 0);
        Grid.SetColumn(titleBtn, 1);
        Grid.SetColumn(srcText, 2);
        Grid.SetColumn(actionText, 3);
        Grid.SetColumn(idsBtn, 4);
        Grid.SetColumn(openBtn, 5);
        grid.Children.Add(timeText);
        grid.Children.Add(titleBtn);
        grid.Children.Add(srcText);
        grid.Children.Add(actionText);
        grid.Children.Add(idsBtn);
        grid.Children.Add(openBtn);

        var expandedIds = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed, Margin = new Thickness(122, 0, 0, 2) };

        ctrl.HistoryTimeText = timeText;
        ctrl.BiliTitleBtn = titleBtn;
        ctrl.BiliTitleText = titleText;
        ctrl.HistorySourceText = srcText;
        ctrl.HistoryActionText = actionText;
        ctrl.HistoryIdsBtn = idsBtn;
        ctrl.HistoryIdsText = idsText;
        ctrl.OpenExternalBtn = openBtn;
        ctrl.HistoryExpandedIdsHost = expandedIds;

        outerStack.Children.Add(grid);
        outerStack.Children.Add(expandedIds);
        ctrl.RootBorder.Child = outerStack;
        return ctrl;
    }

    private Border CreateCardBorder(double minHeight, Thickness padding) => new()
    {
        MinHeight = minHeight,
        Padding = padding,
        CornerRadius = new CornerRadius(12),
        Background = _cardBrush,
        BorderBrush = _borderHairlineBrush,
        BorderThickness = new Thickness(1),
        IsTabStop = true,
        UseSystemFocusVisuals = true
    };

    // ─── Binding & In-place Updates ──────────────────────────────────────────

    private void BindItemRow(RowController ctrl, BilibiliHarvestItem item)
    {
        ctrl.BoundItem = item;

        string biliTitle = string.IsNullOrWhiteSpace(item.Video.Title) ? item.Key : item.Video.Title;
        if (ctrl.BiliTitleBtn is not null && ctrl.BiliTitleText is not null)
            BindLinkButton(ctrl.BiliTitleBtn, ctrl.BiliTitleText, biliTitle, item.Video.VideoUrl);
        if (ctrl.OpenExternalBtn is not null)
            BindExternalOpenButton(ctrl.OpenExternalBtn, item.Video.VideoUrl);

        if (ctrl.TemplateId == "Ignored")
        {
            // Zero image decoding for ignored rows!
            if (ctrl.BiliSourceTag is not null)
                ctrl.BiliSourceTag.Text = item.Video.SourceName;
            return;
        }

        // Load crisp display-grade Bilibili cover once per bound item key (decoupled from 320px scan asset!)
        if (ctrl.BiliCover is not null)
        {
            double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
            double srcWidth = ctrl.TemplateId == "Compilation" ? 192.0 : BilibiliComparisonLayout.ResolveSourceWidth(Root.ActualWidth);
            var target = BilibiliComparisonLayout.ResolveBiliListDecodeTarget(srcWidth, scale);
            _coordinator.TryGetDisplayCoverBytes(item.Video.CoverUrl, target.PixelWidth, out var bytes);
            AttachImageToSlot(ctrl.BiliCover, item.Key, bytes, item.Video.CoverUrl, true, target);
        }

        if (ctrl.TemplateId == "SourceOnly")
            BindSourceOnlyRow(ctrl, item);
        else
        {
            BindComparison(ctrl, item);
            RenderInlineSearchIfExpanded(ctrl, item);
        }
        UpdateSelection(ctrl, item);
    }

    private void BindSourceOnlyRow(RowController ctrl, BilibiliHarvestItem item)
    {
        if (ctrl.StatusLineText is not null)
        {
            if (item.FakeShare.HasCloudBait)
                ctrl.StatusLineText.Text = UiText.Get("仅发现网盘链接");
            else if (item.Bucket == BilibiliHarvestBucket.SuspectedCompilation)
                ctrl.StatusLineText.Text = UiText.Get("疑似合集，可手动输入 ID 或关键词重搜");
            else if (!string.IsNullOrWhiteSpace(item.ErrorMessage)
                && (item.ErrorMessage.Contains("超时", StringComparison.OrdinalIgnoreCase)
                    || item.ErrorMessage.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                    || item.ErrorMessage.Contains("timed out", StringComparison.OrdinalIgnoreCase)))
                ctrl.StatusLineText.Text = UiText.Get("部分请求超时");
            else
                ctrl.StatusLineText.Text = UiText.Get("未找到匹配壁纸");
        }

        if (ctrl.CloudLinksHost is not null)
        {
            ctrl.CloudLinksHost.Children.Clear();
            var links = item.FakeShare.CloudLinks;
            if (links.Length > 0)
            {
                bool expanded = _expandedFakeLinks.Contains(item.Key);
                var showLinks = expanded ? links : links.Take(1).ToArray();
                for (int i = 0; i < showLinks.Length; i++)
                {
                    string cloudUrl = showLinks[i];
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    var (linkBtn, _) = CreateSingleLineTitleLink(12, FontWeights.Normal);
                    linkBtn.HorizontalAlignment = HorizontalAlignment.Left;
                    BindLinkButton(linkBtn, (TextBlock)linkBtn.Content, TruncateUrl(cloudUrl), cloudUrl);
                    var copyBtn = new Button
                    {
                        Content = UiText.Get("复制"),
                        Height = 22,
                        Padding = new Thickness(7, 0, 7, 0),
                        FontSize = 11.5,
                        CornerRadius = new CornerRadius(4)
                    };
                    copyBtn.Click += (_, _) =>
                    {
                        CopyTextToClipboard(cloudUrl);
                        UiSoundService.Shared.Play(UiSoundCue.Tap);
                        _options.ShowToast(UiText.Get("已复制链接"), TruncateUrl(cloudUrl));
                    };
                    row.Children.Add(linkBtn);
                    row.Children.Add(copyBtn);

                    if (i == 0 && !expanded && links.Length > 1)
                    {
                        var moreLink = new HyperlinkButton
                        {
                            Content = UiText.Format($"另有 {links.Length - 1} 条"),
                            FontSize = 11.5,
                            Padding = new Thickness(2, 0, 2, 0),
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        moreLink.Click += (_, _) =>
                        {
                            _expandedFakeLinks.Add(item.Key);
                            BindSourceOnlyRow(ctrl, item);
                        };
                        row.Children.Add(moreLink);
                    }
                    ctrl.CloudLinksHost.Children.Add(row);
                }
            }
        }

        if (ctrl.SearchQueryBox is not null)
            ctrl.SearchQueryBox.Text = item.CleanedTitle.CleanedQuery;

        if (ctrl.ToggleCandidatePreviewBtn is not null)
        {
            bool hasCands = item.Candidates.Count > 0;
            ctrl.ToggleCandidatePreviewBtn.Visibility = hasCands ? Visibility.Visible : Visibility.Collapsed;
            bool showPreview = hasCands && _expandedSourceCandidates.Contains(item.Key);
            ctrl.ToggleCandidatePreviewBtn.Content = showPreview ? UiText.Get("收起候选") : UiText.Get("查看候选");
            RenderEmbeddedCandidatePreview(ctrl, item, showPreview);
        }
    }

    private void BindHistoryRow(RowController ctrl, BilibiliCleanupHistoryEntry entry)
    {
        ctrl.BoundHistory = entry;
        if (ctrl.HistoryTimeText is not null)
            ctrl.HistoryTimeText.Text = entry.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
        if (ctrl.BiliTitleBtn is not null && ctrl.BiliTitleText is not null)
            BindLinkButton(ctrl.BiliTitleBtn, ctrl.BiliTitleText, string.IsNullOrWhiteSpace(entry.Title) ? entry.Bvid : entry.Title, entry.VideoUrl);
        if (ctrl.OpenExternalBtn is not null)
            BindExternalOpenButton(ctrl.OpenExternalBtn, entry.VideoUrl);
        if (ctrl.HistorySourceText is not null)
            ctrl.HistorySourceText.Text = entry.SourceName;
        if (ctrl.HistoryActionText is not null)
            ctrl.HistoryActionText.Text = entry.Action;

        if (ctrl.HistoryIdsBtn is not null && ctrl.HistoryIdsText is not null)
        {
            int count = entry.SubscribedWorkshopIds.Length;
            if (count == 0)
            {
                ctrl.HistoryIdsText.Text = "—";
                ctrl.HistoryIdsBtn.IsEnabled = false;
            }
            else if (count == 1)
            {
                ctrl.HistoryIdsText.Text = entry.SubscribedWorkshopIds[0].ToString(CultureInfo.InvariantCulture);
                ctrl.HistoryIdsBtn.IsEnabled = false;
            }
            else
            {
                ctrl.HistoryIdsText.Text = UiText.Format($"工坊 ID ×{count}");
                ctrl.HistoryIdsBtn.IsEnabled = true;
            }
        }

        RenderHistoryExpandedIds(ctrl, entry);
    }

    // ─── Interaction Handlers (Selection and expansion) ───────

    private void OnCleanupCheckClicked(RowController ctrl)
    {
        if (_isScanning || _isExecuting || ctrl.BoundItem is not { } item || ctrl.CleanupCheck is null)
            return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _undoSnapshot = null;
        _coordinator.SetItemCleanup(item, ctrl.CleanupCheck.IsChecked == true);
        UpdateSelection(ctrl, item);
        UpdateFooterSummary();
        PersistCheckpointNowIfIdle();
    }

    private void ToggleCompilationExpansion(RowController ctrl)
    {
        var item = ctrl.BoundItem;
        if (item is null) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        if (!_expandedCompilations.Add(item.Key))
            _expandedCompilations.Remove(item.Key);
        SyncGroups(item);
        UpdateSelection(ctrl, item);
    }

    private void ToggleInlineSearchBar(RowController ctrl)
    {
        var item = ctrl.BoundItem;
        if (item is null) return;
        if (!_expandedSearchBars.Add(item.Key))
            _expandedSearchBars.Remove(item.Key);
        RenderInlineSearchIfExpanded(ctrl, item);
    }

    private void RenderInlineSearchIfExpanded(RowController ctrl, BilibiliHarvestItem item)
    {
        if (ctrl.ExpansionHost is null || ctrl.TemplateId is "Group" or "SourceOnly") return;
        ctrl.ExpansionHost.Children.Clear();
        if (!_expandedSearchBars.Contains(item.Key))
        {
            ctrl.ExpansionHost.Visibility = Visibility.Collapsed;
            return;
        }

        ctrl.ExpansionHost.Visibility = Visibility.Visible;
        ctrl.ExpansionHost.Children.Add(BuildInlineSearchBar(ctrl, item));
    }

    private Grid BuildInlineSearchBar(RowController ctrl, BilibiliHarvestItem item)
    {
        var row = new Grid { Height = 36, ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var queryBox = new TextBox
        {
            PlaceholderText = UiText.Get("输入工坊 ID 或关键词"),
            Text = item.CleanedTitle.CleanedQuery,
            FontSize = 12,
            Height = 30
        };
        var searchBtn = new Button
        {
            Content = UiText.Get("重新搜索"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            IsEnabled = !_isScanning && !_isExecuting
        };
        var closeBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 11 },
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6)
        };
        searchBtn.Click += async (_, _) =>
        {
            try { await RunInlineReSearchAsync(ctrl, queryBox, searchBtn); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_isClosed) _options.ShowToast(UiText.Get("重搜失败"), ex.Message);
            }
        };
        closeBtn.Click += (_, _) =>
        {
            _expandedSearchBars.Remove(item.Key);
            RenderInlineSearchIfExpanded(ctrl, item);
        };
        queryBox.KeyDown += async (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                try { await RunInlineReSearchAsync(ctrl, queryBox, searchBtn); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_isClosed) _options.ShowToast(UiText.Get("重搜失败"), ex.Message);
                }
            }
        };

        Grid.SetColumn(searchBtn, 1);
        Grid.SetColumn(closeBtn, 2);
        row.Children.Add(queryBox);
        row.Children.Add(searchBtn);
        row.Children.Add(closeBtn);
        return row;
    }

    private void ToggleSourceCandidatePreview(RowController ctrl)
    {
        var item = ctrl.BoundItem;
        if (item is null || item.Candidates.Count == 0) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        if (!_expandedSourceCandidates.Add(item.Key))
            _expandedSourceCandidates.Remove(item.Key);
        BindSourceOnlyRow(ctrl, item);
    }

    private void RenderEmbeddedCandidatePreview(RowController ctrl, BilibiliHarvestItem item, bool show)
    {
        if (ctrl.EmbeddedCandidateHost is null) return;
        foreach (var oldSlot in ctrl.ExtraImageSlots)
            oldSlot.CancelAndClear();
        ctrl.ExtraImageSlots.Clear();
        ctrl.EmbeddedCandidateHost.Child = null;

        if (!show || item.Candidates.Count == 0)
        {
            ctrl.EmbeddedCandidateHost.Visibility = Visibility.Collapsed;
            return;
        }

        ctrl.EmbeddedCandidateHost.Visibility = Visibility.Visible;
        var ranked = item.Candidates[GetActiveCandidateIndex(item)];
        var ws = ranked.Item;
        var row = new Border
        {
            Padding = new Thickness(8, 6, 10, 6),
            CornerRadius = new CornerRadius(7),
            Background = _specStripBrush
        };
        var grid = new Grid { ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var img = new Image { Stretch = Stretch.Uniform };
        var frame = new Border { Width = 96, Height = 64, CornerRadius = new CornerRadius(5), Background = _coverFallbackBrush, Child = img };
        var slot = new ImageSlot { Image = img, Frame = frame };
        ctrl.ExtraImageSlots.Add(slot);
        _coordinator.TryGetCachedPreviewBytes(ws.Id, out byte[]? cachedBytes);
        string resized = WorkshopSubscriptions.BuildCardPreviewUrl(ws.PreviewUrl, 512);
        var wsTarget = new DecodeTarget(192, 192, PreviewPurpose.WorkshopList);
        AttachImageToSlot(slot, $"ws-prev:{ws.Id}", cachedBytes, string.IsNullOrEmpty(resized) ? ws.PreviewUrl : resized, false, wsTarget, cacheWorkshopId: ws.Id);

        var (titleBtn, titleText) = CreateSingleLineTitleLink(13, FontWeights.SemiBold);
        BindLinkButton(titleBtn, titleText, string.IsNullOrWhiteSpace(ws.Title) ? $"Workshop {ws.Id}" : ws.Title,
            $"https://steamcommunity.com/sharedfiles/filedetails/?id={ws.Id}");

        var basis = BilibiliCompareViewModel.ResolveMatchBasis(ranked);
        string basisLabel = basis.Kind == BilibiliMatchBasisKind.VisualScore && basis.Percent is { } pct
            ? UiText.Format($"封面 {pct}%")
            : UiText.Get(basis.LabelKey);
        var info = new TextBlock
        {
            Text = $"{basisLabel} · {BilibiliCompareViewModel.FormatFileSize(ws.FileSizeBytes)}",
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        var stack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(titleBtn);
        stack.Children.Add(info);

        // Cloud-only items strictly keep subscribe disabled, but full candidate pool stays inspectable.
        var note = new TextBlock
        {
            Text = item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                ? UiText.Get("非工坊不可订阅")
                : UiText.Get("仅预览"),
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var openAllBtn = new Button
        {
            Content = item.Candidates.Count > 1 ? UiText.Format($"查看全部 {item.Candidates.Count} 项") : UiText.Get("放大比较"),
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center
        };
        openAllBtn.Click += (_, _) => _ = InspectRowAsync(ctrl);
        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        rightActions.Children.Add(note);
        rightActions.Children.Add(openAllBtn);

        Grid.SetColumn(frame, 0);
        Grid.SetColumn(stack, 1);
        Grid.SetColumn(rightActions, 2);
        grid.Children.Add(frame);
        grid.Children.Add(stack);
        grid.Children.Add(rightActions);
        row.Child = grid;
        ctrl.EmbeddedCandidateHost.Child = row;
    }

    private void ToggleHistoryIdsExpansion(RowController ctrl)
    {
        if (ctrl.BoundHistory is not { } entry || entry.SubscribedWorkshopIds.Length <= 1) return;
        string key = $"{entry.Bvid}:{entry.TimestampUtc.Ticks}";
        if (!_expandedHistoryIds.Add(key))
            _expandedHistoryIds.Remove(key);
        RenderHistoryExpandedIds(ctrl, entry);
    }

    private void RenderHistoryExpandedIds(RowController ctrl, BilibiliCleanupHistoryEntry entry)
    {
        if (ctrl.HistoryExpandedIdsHost is null) return;
        ctrl.HistoryExpandedIdsHost.Children.Clear();
        string key = $"{entry.Bvid}:{entry.TimestampUtc.Ticks}";
        if (entry.SubscribedWorkshopIds.Length <= 1 || !_expandedHistoryIds.Contains(key))
        {
            ctrl.HistoryExpandedIdsHost.Visibility = Visibility.Collapsed;
            return;
        }

        ctrl.HistoryExpandedIdsHost.Visibility = Visibility.Visible;
        foreach (ulong id in entry.SubscribedWorkshopIds)
        {
            var (linkBtn, _) = CreateSingleLineTitleLink(12, FontWeights.Normal);
            BindLinkButton(linkBtn, (TextBlock)linkBtn.Content, id.ToString(CultureInfo.InvariantCulture),
                $"https://steamcommunity.com/sharedfiles/filedetails/?id={id}");
            ctrl.HistoryExpandedIdsHost.Children.Add(linkBtn);
        }
    }

    private void PopulateCardMoreMenu(RowController ctrl, MenuFlyout flyout)
    {
        flyout.Items.Clear();
        var item = ctrl.BoundItem;
        if (item is null) return;

        var research = new MenuFlyoutItem
        {
            Text = UiText.Get("重新搜索"),
            Icon = new FontIcon { Glyph = "\uE721" },
            IsEnabled = !_isScanning && !_isExecuting
        };
        research.Click += (_, _) => ToggleInlineSearchBar(ctrl);
        flyout.Items.Add(research);

        var details = new MenuFlyoutItem
        {
            Text = UiText.Get("匹配详情"),
            Icon = new FontIcon { Glyph = "\uE946" }
        };
        details.Click += async (_, _) =>
        {
            try { await ShowMatchDetailsDialogAsync(item, GetActiveCandidateIndex(item)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        };
        flyout.Items.Add(details);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var openBili = new MenuFlyoutItem
        {
            Text = UiText.Get("打开 B 站"),
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        openBili.Click += async (_, _) =>
        {
            try { await LaunchUrlSafeAsync(item.Video.VideoUrl); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        };
        flyout.Items.Add(openBili);

        int idx = GetActiveCandidateIndex(item);
        if (idx >= 0 && idx < item.Candidates.Count)
        {
            ulong wsId = item.Candidates[idx].Item.Id;
            var openWs = new MenuFlyoutItem
            {
                Text = UiText.Get("打开工坊"),
                Icon = new FontIcon { Glyph = "\uE8A7" }
            };
            openWs.Click += async (_, _) =>
            {
                try { await LaunchUrlSafeAsync($"https://steamcommunity.com/sharedfiles/filedetails/?id={wsId}"); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            };
            flyout.Items.Add(openWs);
        }
    }

    private async Task RunInlineReSearchAsync(RowController ctrl, TextBox queryBox, Button searchBtn)
    {
        var item = ctrl.BoundItem;
        if (item is null || _isScanning || _isExecuting) return;
        string q = queryBox.Text?.Trim() ?? "";
        if (q.Length == 0) return;

        int epoch = _scanEpoch;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        searchBtn.IsEnabled = false;
        try
        {
            await _coordinator.ReSearchItemAsync(item, q, BuildHarvestOptions(isDryRun: true), _windowCts.Token);
            if (_isClosed || epoch != _scanEpoch || _isScanning || _isExecuting) return;
            _undoSnapshot = null;
            ApplyRowPolicy(item);
            _activeCandidateIndex.TryRemove(item.Key, out _);
            _expandedSearchBars.Remove(item.Key);
            var summary = _coordinator.BuildSummary(isDryRunOverride: true);
            _lastSummary = summary;
            UpdateTabCounts(summary);
            RenderActiveTab(rebindRealized: true);
            UpdateFooterSummary(summary);
            PersistCheckpointNowIfIdle();
        }
        catch (OperationCanceledException) when (_windowCts.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("重搜失败"), ex.Message);
        }
        finally
        {
            if (!_isClosed) searchBtn.IsEnabled = !_isScanning && !_isExecuting;
        }
    }

    // ─── Keyboard Shortcuts (only when card row itself has focus) ────────────

    private static (bool IsTextInput, bool IsInteractiveChild) InspectKeyOrigin(object? originalSource, DependencyObject stopAt)
    {
        bool interactive = false;
        DependencyObject? cur = originalSource as DependencyObject;
        while (cur is not null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is TextBox or ComboBox or PasswordBox or AutoSuggestBox)
                return (true, true);
            if (cur is ButtonBase)
                interactive = true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return (false, interactive);
    }

    private void AttachRowKeyboardShortcuts(RowController ctrl)
    {
        ctrl.RootBorder.PreviewKeyDown += (sender, e) =>
        {
            var (isTextInput, isInteractiveChild) = InspectKeyOrigin(e.OriginalSource, ctrl.RootBorder);
            if (isTextInput)
                return;

            var item = ctrl.BoundItem;
            if (item is null) return;

            bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(CoreVirtualKeyStates.Down);

            int digit = e.Key == VirtualKey.Number0 ? 9 : (int)e.Key - (int)VirtualKey.Number1;
            if (ctrl.Page is { } page && digit is >= 0 and < 10 && digit < page.Order.Length)
            {
                MovePageFocus(ctrl, digit);
                e.Handled = true;
                return;
            }
            if (digit is >= 0 and < 6 && digit < ctrl.Cells.Count)
            {
                FocusCandidate(ctrl, digit);
                e.Handled = true;
                return;
            }
            switch (e.Key)
            {
                case VirtualKey.Home:
                    if (ctrl.Page is { Order.Length: > 0 })
                    {
                        MovePageFocus(ctrl, 0);
                        e.Handled = true;
                    }
                    break;
                case VirtualKey.End:
                    if (ctrl.Page is { Order.Length: > 0 } endPage)
                    {
                        MovePageFocus(ctrl, endPage.Order.Length - 1);
                        e.Handled = true;
                    }
                    break;
                case VirtualKey.Left:
                case VirtualKey.Right:
                    if (ctrl.Cells.Count == 0) return;
                    if (ctrl.Page is { } paging)
                    {
                        int rank = Array.IndexOf(paging.Order, GetActiveCandidateIndex(item));
                        MovePageFocus(ctrl, rank + (e.Key == VirtualKey.Left ? -1 : 1));
                        e.Handled = true;
                        return;
                    }
                    int current = ctrl.Cells.FindIndex(c => c.PoolIndex == GetActiveCandidateIndex(item));
                    FocusCandidate(ctrl, Math.Clamp(current + (e.Key == VirtualKey.Left ? -1 : 1), 0, ctrl.Cells.Count - 1));
                    e.Handled = true;
                    break;
                case VirtualKey.Space:
                    if (isInteractiveChild && !ctrlDown)
                        break;
                    if (ctrlDown)
                    {
                        if (ctrl.CleanupCheck is { Visibility: Visibility.Visible, IsEnabled: true } cc)
                        {
                            cc.IsChecked = cc.IsChecked != true;
                            OnCleanupCheckClicked(ctrl);
                            e.Handled = true;
                        }
                    }
                    else if (ctrl.Cells.Count > 0)
                    {
                        var active = ctrl.Cells.FirstOrDefault(c => c.PoolIndex == GetActiveCandidateIndex(item)) ?? ctrl.Cells[0];
                        ToggleSelection(item, active.PoolIndex);
                        e.Handled = true;
                    }
                    break;
                case VirtualKey.Enter:
                    if (isInteractiveChild)
                        break;
                    _ = InspectRowAsync(ctrl);
                    e.Handled = true;
                    break;
                case VirtualKey.Escape:
                    if (_expandedCompilations.Remove(item.Key))
                    {
                        SyncGroups(item);
                        foreach (var parent in _realizedControllers)
                            if (parent.BoundItem == item && parent.TemplateId == "Compilation") UpdateSelection(parent, item);
                        e.Handled = true;
                    }
                    else if (_expandedSearchBars.Remove(item.Key)
                        || _expandedSourceCandidates.Remove(item.Key)
                        || _expandedFakeLinks.Remove(item.Key))
                    {
                        BindItemRow(ctrl, item);
                        e.Handled = true;
                    }
                    break;
                case VirtualKey.Up:
                    MoveFocusAdjacentRow(ctrl, -1);
                    e.Handled = true;
                    break;
                case VirtualKey.Down:
                    MoveFocusAdjacentRow(ctrl, +1);
                    e.Handled = true;
                    break;
            }
        };
    }

    private void MoveFocusAdjacentRow(RowController ctrl, int delta)
    {
        if (ctrl.BoundItem is null) return;
        int idx = _activeRows.IndexOf((object?)ctrl.Group ?? ctrl.BoundItem);
        if (idx < 0) return;
        int target = Math.Clamp(idx + delta, 0, _activeRows.Count - 1);
        if (target == idx) return;

        var el = (CardsRepeater.TryGetElement(target) ?? CardsRepeater.GetOrCreateElement(target)) as FrameworkElement;
        if (el is not null)
        {
            el.StartBringIntoView();
            el.Focus(FocusState.Keyboard);
        }
    }

    private async Task ShowMatchDetailsDialogAsync(BilibiliHarvestItem item, int candIdx)
    {
        if (_isClosed || _isDialogOpen) return;
        var panel = new StackPanel { Spacing = 6, MaxWidth = 540 };
        void AddLine(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            panel.Children.Add(new TextBlock
            {
                Text = $"{label}：{value}",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap
            });
        }

        AddLine(UiText.Get("来源"), item.Video.SourceName);
        AddLine(UiText.Get("B站标题"), item.Video.Title);
        AddLine(UiText.Get("清洗搜索词"), item.CleanedTitle.CleanedQuery);
        AddLine(UiText.Get("匹配层级"), item.MatchedTier.ToString());
        if (item.DirectIds.AllIds.Length > 0)
            AddLine(UiText.Get("工坊 ID"), string.Join(", ", item.DirectIds.AllIds));
        if (!string.IsNullOrWhiteSpace(item.CoverOcrText))
            AddLine(UiText.Get("封面 OCR"), item.CoverOcrText);
        if (!string.IsNullOrWhiteSpace(item.StatusNote))
            AddLine(UiText.Get("说明"), item.StatusNote);

        if (candIdx >= 0 && candIdx < item.Candidates.Count)
        {
            var r = item.Candidates[candIdx];
            var ws = r.Item;
            panel.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4), Background = _borderHairlineBrush });
            AddLine(UiText.Get("当前候选"), $"{ws.Title} ({ws.Id})");
            AddLine(UiText.Get("综合/标题/封面"), $"{r.CombinedScore:0.00} / {r.TitleScore:0.00} / {(r.VisualScore is { } vs ? $"{vs:0.00}" : "—")}");
            AddLine(UiText.Get("判定依据"), r.EvidenceSummary);
            if (!string.IsNullOrWhiteSpace(ws.Resolution))
                AddLine(UiText.Get("分辨率"), ws.Resolution);
            string subs = BilibiliCompareViewModel.FormatCompactCount(ws.Subscriptions, ws.HasSubscriptionCount);
            string favorites = BilibiliCompareViewModel.FormatCompactCount(ws.Favorites, ws.HasFavoriteCount);
            AddLine(UiText.Get("订阅/收藏"), $"{subs} / {favorites}");
            AddLine(UiText.Get("好评率"), BilibiliCompareViewModel.FormatVoteSummary(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts).FullText);
        }

        var dialog = new ContentDialog
        {
            Title = UiText.Get("匹配详情"),
            Content = new ScrollViewer { MaxHeight = 420, Content = panel },
            CloseButtonText = UiText.Get("关闭"),
            DefaultButton = ContentDialogButton.Close
        };
        await TryShowDialogAsync(dialog);
    }

    // ─── Per-Row Async Image Lifecycle (zero stale swaps, single-frame WIC GIF decode) ──

    private readonly SemaphoreSlim _decodeGate = new(2, 2);
    private readonly SemaphoreSlim _downloadGate = new(4, 4);

    private void AttachImageToSlot(
        ImageSlot slot,
        string boundKey,
        byte[]? preloadedBytes,
        string? url,
        bool isBiliCover,
        DecodeTarget target,
        CancellationToken externalCt = default,
        ulong? cacheWorkshopId = null,
        CandidateBindMode mode = CandidateBindMode.AllowVisibleFetch)
    {
        boundKey = $"{boundKey}:{(int)target.Purpose}:{target.PixelWidth}x{target.PixelHeight}:{url}";
        if (slot.BoundKey == boundKey && (slot.Image.Source is not null || slot.Cts is not null))
            return;

        slot.CancelAndClear();
        if (mode == CandidateBindMode.CacheOnly && preloadedBytes is not { Length: > 0 }) return;
        slot.BoundKey = boundKey;
        int gen = ++slot.Generation;
        var cts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token, externalCt)
            : CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        slot.Cts = cts;

        _ = LoadSlotImageAsync(slot, gen, boundKey, preloadedBytes, url, isBiliCover, target, cacheWorkshopId, cts.Token, mode);
    }

    private async Task LoadSlotImageAsync(
        ImageSlot slot,
        int expectedGen,
        string expectedKey,
        byte[]? preloadedBytes,
        string? url,
        bool isBiliCover,
        DecodeTarget target,
        ulong? cacheWorkshopId,
        CancellationToken ct,
        CandidateBindMode mode)
    {
        try
        {
            // Explicit Purpose decouples HD full-resolution fetches from >512px display upgrades (Astra 2.5)!
            bool fullRes = target.UsesFullResolutionAsset;
            bool hdBili = isBiliCover && target.UsesHdBiliAsset;
            bool Current() => !_isClosed && !ct.IsCancellationRequested && slot.Generation == expectedGen && slot.BoundKey == expectedKey;

            async Task PaintAsync(byte[] bytes, DecodeTarget paintTarget)
            {
                await _decodeGate.WaitAsync(ct);
                try
                {
                    var frame = await Task.Run(() => DecodeSingleFrameAsync(bytes, paintTarget, ct), ct);
                    if (frame is null || !Current()) return;
                    var (pixels, w, h) = frame.Value;
                    var bitmap = new WriteableBitmap(w, h);
                    using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels);
                    bitmap.Invalidate();
                    slot.Image.Stretch = Stretch.Uniform;
                    slot.Image.Source = bitmap;
                    if (slot.Placeholder is not null) slot.Placeholder.Visibility = Visibility.Collapsed;
                }
                finally { _decodeGate.Release(); }
            }

            if (preloadedBytes is { Length: > 0 })
            {
                await PaintAsync(preloadedBytes, target);
                if (!fullRes && !hdBili || mode == CandidateBindMode.CacheOnly) return;
                // If cached bytes are already display-grade Bili cover (not 320px draft), don't re-fetch.
                if (hdBili && !fullRes && _coordinator.TryGetDisplayCoverBytes(url, target.PixelWidth, out var dispBytes)
                    && dispBytes is { Length: > 0 } && ReferenceEquals(dispBytes, preloadedBytes))
                {
                    return;
                }
            }
            if (!Current() || string.IsNullOrWhiteSpace(url)) return;
            preloadedBytes = null;
            await _downloadGate.WaitAsync(ct);
            try
            {
                byte[]? bytes;
                if (isBiliCover)
                {
                    bytes = fullRes
                        ? await _apiClient.DownloadCoverBytesAsync(url, ct, compact: false)
                        : await _apiClient.DownloadCoverBytesAsync(url, ct, target.PixelWidth, target.PixelHeight);
                }
                else
                {
                    bytes = await _options.DownloadPreviewBytesAsync(url, ct);
                }
                if (bytes is not { Length: > 0 } || !Current()) return;
                if (!fullRes)
                {
                    if (isBiliCover) _coordinator.CacheDisplayCoverBytes(url, target.PixelWidth, bytes);
                    else if (cacheWorkshopId is { } id and > 0)
                    {
                        if (target.PixelWidth >= 512) _coordinator.CacheCardPreview(id, bytes);
                        else _coordinator.CachePreviewBytes(id, bytes);
                    }
                }
                await PaintAsync(bytes, target);
            }
            finally { _downloadGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Harvest slot image decode skipped: {ex.GetType().Name}");
        }
        finally
        {
            if (slot.Generation == expectedGen && slot.BoundKey == expectedKey && slot.Cts is { } doneCts)
            {
                slot.Cts = null;
                try { doneCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static async Task<(byte[] BgraPixels, int Width, int Height)?> DecodeSingleFrameAsync(
        byte[] imageBytes,
        DecodeTarget target,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(imageBytes).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var decoder = await BitmapDecoder.CreateAsync(ras);
        if (decoder.FrameCount == 0)
            return null;

        ct.ThrowIfCancellationRequested();
        var chosen = await decoder.GetFrameAsync(0);
        if (IsGifBytes(imageBytes) && decoder.FrameCount > 1 && await IsGifFrameNearlyBlankAsync(chosen))
        {
            uint count = decoder.FrameCount;
            uint[] sampleFrames = [1, count / 8, count / 4, count / 2, count - 1];
            foreach (uint index in sampleFrames.Distinct().Where(idx => idx > 0))
            {
                ct.ThrowIfCancellationRequested();
                var candidate = await decoder.GetFrameAsync(index);
                if (candidate.PixelWidth != chosen.PixelWidth || candidate.PixelHeight != chosen.PixelHeight
                    || await IsGifFrameNearlyBlankAsync(candidate))
                    continue;
                chosen = candidate;
                break;
            }
        }

        if (chosen.PixelWidth == 0 || chosen.PixelHeight == 0)
            return null;

        var (scaledW, scaledH) = BilibiliComparisonLayout.ComputeScaledSize(
            chosen.PixelWidth, chosen.PixelHeight, target);
        if (scaledW == 0 || scaledH == 0)
            return null;

        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW,
            ScaledHeight = scaledH,
            InterpolationMode = BitmapInterpolationMode.Linear
        };

        ct.ThrowIfCancellationRequested();
        var pixelData = await chosen.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);

        byte[] bgra = pixelData.DetachPixelData();
        return bgra.Length == scaledW * scaledH * 4
            ? (bgra, (int)scaledW, (int)scaledH)
            : null;
    }

    private static async Task<bool> IsGifFrameNearlyBlankAsync(BitmapFrame frame)
    {
        if (frame.PixelWidth == 0 || frame.PixelHeight == 0) return true;
        var sample = new BitmapTransform
        {
            ScaledWidth = Math.Min(16u, frame.PixelWidth),
            ScaledHeight = Math.Min(16u, frame.PixelHeight)
        };
        var pixels = await frame.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            sample,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        byte[] data = pixels.DetachPixelData();
        int required = Math.Max(1, data.Length / (4 * 20));
        int visible = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            if (data[i + 3] > 32 && (data[i] > 24 || data[i + 1] > 24 || data[i + 2] > 24) && ++visible >= required)
                return false;
        }
        return true;
    }

    // ─── Link & URL Helpers ──────────────────────────────────────────────────

    private static void BindLinkButton(HyperlinkButton btn, TextBlock textBlock, string text, string? url)
    {
        textBlock.Text = text;
        if (TryBuildHttpUri(url, out var uri))
        {
            btn.IsEnabled = true;
            btn.NavigateUri = uri;
            ToolTipService.SetToolTip(btn, $"{text}\n{url}");
        }
        else
        {
            btn.IsEnabled = false;
            btn.NavigateUri = null;
            ToolTipService.SetToolTip(btn, text);
        }
    }

    private static void BindExternalOpenButton(HyperlinkButton btn, string? url)
    {
        if (TryBuildHttpUri(url, out var uri))
        {
            btn.IsEnabled = true;
            btn.NavigateUri = uri;
            ToolTipService.SetToolTip(btn, url);
        }
        else
        {
            btn.IsEnabled = false;
            btn.NavigateUri = null;
            ToolTipService.SetToolTip(btn, null);
        }
    }

    private static bool TryBuildHttpUri(string? url, out Uri? uri)
    {
        uri = null;
        return !string.IsNullOrWhiteSpace(url)
            && Uri.TryCreate(url, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static async Task LaunchUrlSafeAsync(string? url)
    {
        if (!TryBuildHttpUri(url, out var uri) || uri is null) return;
        try { await Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Link launch skipped: {ex.Message}"); }
    }

    private static string TruncateUrl(string url) =>
        url.Length <= 42 ? url : url[..39] + "…";

    private static bool IsGifBytes(byte[] data) =>
        data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
        && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a';
}
