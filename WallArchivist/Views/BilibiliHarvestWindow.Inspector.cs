using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WallArchivist.Services;
using Windows.System;
using Windows.UI.Core;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private bool _isInspectorOpen;
    private BilibiliHarvestItem? _inspectorItem;
    private CompilationEntry? _inspectorCompilationEntry;
    private RankedCandidateResult[] _inspectorCandidates = [];
    private int _inspectorActiveIdx;
    private int _inspectorSelectedRefIdx = -1;
    private bool _inspectorNarrowShowSelectedRef;
    private CancellationTokenSource? _inspectorCts;
    private double _inspectorZoom = 1.0;

    private TextBlock _inspHeaderText = null!;
    private Button _inspRefToggleBtn = null!;
    private Button _inspFitBtn = null!;
    private Button _inspCloseBtn = null!;
    private Grid _inspPanes = null!;
    private ScrollViewer _inspSrcScroll = null!;
    private ScrollViewer _inspRefScroll = null!;
    private ScrollViewer _inspCurScroll = null!;
    private ImageSlot _inspSrcSlot = null!;
    private ImageSlot _inspRefSlot = null!;
    private ImageSlot _inspCurSlot = null!;
    private TextBlock _inspSrcDimText = null!;
    private TextBlock _inspRefDimText = null!;
    private TextBlock _inspCurDimText = null!;
    private TextBlock _inspSrcCaption = null!;
    private TextBlock _inspRefCaption = null!;
    private TextBlock _inspCurCaption = null!;
    private Button _inspPickBtn = null!;
    private StackPanel _inspStrip = null!;
    private readonly List<ImageSlot> _inspThumbSlots = [];
    private Grid _inspRefPane = null!;

    private void InitializeInspector()
    {
        var root = new Grid { RowSpacing = 12 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _inspHeaderText = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        _inspRefToggleBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _inspRefToggleBtn.Click += (_, _) =>
        {
            _inspectorNarrowShowSelectedRef = !_inspectorNarrowShowSelectedRef;
            RenderInspectorContent(resetZoom: false);
        };
        _inspFitBtn = new Button
        {
            Content = UiText.Get("恢复原图比例"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _inspFitBtn.Click += (_, _) => SetInspectorZoom(1.0);
        _inspCloseBtn = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 12 }, Width = 30, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(6) };
        _inspCloseBtn.Click += (_, _) => CloseInspector();
        Grid.SetColumn(_inspRefToggleBtn, 1);
        Grid.SetColumn(_inspFitBtn, 2);
        Grid.SetColumn(_inspCloseBtn, 3);
        header.Children.Add(_inspHeaderText);
        header.Children.Add(_inspRefToggleBtn);
        header.Children.Add(_inspFitBtn);
        header.Children.Add(_inspCloseBtn);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        _inspPanes = new Grid { ColumnSpacing = 20 };
        _inspPanes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _inspPanes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        _inspPanes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        (Grid Pane, ScrollViewer Scroll, ImageSlot Slot, TextBlock DimText, TextBlock Caption) MakePane(string label, int col)
        {
            // Compare panes NEVER crop source artwork -> Stretch.Uniform.
            var slot = CreateImageSlot(cornerRadius: 8, showErrorOverlay: true, preferredStretch: Stretch.Uniform);
            slot.Image.HorizontalAlignment = HorizontalAlignment.Center;
            slot.Image.VerticalAlignment = VerticalAlignment.Center;
            slot.Frame.HorizontalAlignment = HorizontalAlignment.Stretch;
            slot.Frame.VerticalAlignment = VerticalAlignment.Stretch;
            var scroll = new ScrollViewer
            {
                Content = slot.Frame,
                ZoomMode = ZoomMode.Enabled,
                MinZoomFactor = 1f,
                MaxZoomFactor = 4f,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            scroll.PointerWheelChanged += OnInspectorWheel;

            var titleRow = new Grid { ColumnSpacing = 8 };
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var head = new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush, VerticalAlignment = VerticalAlignment.Center };
            var dim = new TextBlock
            {
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            Grid.SetColumn(dim, 1);
            titleRow.Children.Add(head);
            titleRow.Children.Add(dim);

            var imgHost = new Border
            {
                Child = scroll,
                CornerRadius = new CornerRadius(8),
                Background = _cardBrush,
                BorderBrush = _borderHairlineBrush,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            var cap = new TextBlock
            {
                FontSize = 13,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };

            // Use Star row so image viewport automatically fills remaining height without hardcoded -200 subtraction!
            var pane = new Grid { RowSpacing = 6 };
            pane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            pane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            pane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(titleRow, 0);
            Grid.SetRow(imgHost, 1);
            Grid.SetRow(cap, 2);
            pane.Children.Add(titleRow);
            pane.Children.Add(imgHost);
            pane.Children.Add(cap);
            Grid.SetColumn(pane, col);
            _inspPanes.Children.Add(pane);
            return (pane, scroll, slot, dim, cap);
        }

        (_, _inspSrcScroll, _inspSrcSlot, _inspSrcDimText, _inspSrcCaption) = MakePane(UiText.Get("B站原封面"), 0);
        (_inspRefPane, _inspRefScroll, _inspRefSlot, _inspRefDimText, _inspRefCaption) = MakePane(UiText.Get("当前选择"), 1);
        (_, _inspCurScroll, _inspCurSlot, _inspCurDimText, _inspCurCaption) = MakePane(UiText.Get("对比封面"), 2);

        _inspSrcSlot.StateChanged = slot => UpdateInspectorDimensionText(slot, _inspSrcDimText, isSourceBili: true);
        _inspRefSlot.StateChanged = slot => UpdateInspectorDimensionText(slot, _inspRefDimText, isSourceBili: false);
        _inspCurSlot.StateChanged = slot => UpdateInspectorDimensionText(slot, _inspCurDimText, isSourceBili: false);

        Grid.SetRow(_inspPanes, 1);
        root.Children.Add(_inspPanes);

        var actionRow = new Grid { ColumnSpacing = 12 };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionRow.Children.Add(new TextBlock
        {
            Text = UiText.Get("按空格或 Esc 返回 · ←/→ 切换候选 · Enter 确认选择"),
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        _inspPickBtn = new Button
        {
            Content = UiText.Get("选择"),
            Height = 34,
            Padding = new Thickness(18, 0, 18, 0),
            CornerRadius = new CornerRadius(6),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        _inspPickBtn.Click += (_, _) => SelectInspectorActiveCandidate();
        Grid.SetColumn(_inspPickBtn, 1);
        actionRow.Children.Add(_inspPickBtn);
        Grid.SetRow(actionRow, 2);
        root.Children.Add(actionRow);

        _inspStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        var stripScroll = new ScrollViewer
        {
            Content = _inspStrip,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(stripScroll, 3);
        root.Children.Add(stripScroll);

        InspectorOverlay.Child = root;
        InspectorOverlay.RenderTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        InspectorOverlay.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
    }

    private void UpdateInspectorDimensionText(ImageSlot slot, TextBlock dimText, bool isSourceBili)
    {
        if (_isClosed) return;
        if (slot.IsFailed && slot.DisplayedQualityTier < 3)
        {
            dimText.Text = UiText.Get("原图暂时无法加载 · 重试");
            dimText.Foreground = _dotConflictBrush;
            return;
        }
        if (slot.IsLoading && slot.DisplayedQualityTier < 3)
        {
            dimText.Text = slot.SourcePixelWidth > 0 && slot.SourcePixelHeight > 0
                ? $"{UiText.Get("正在加载原图")} ({slot.SourcePixelWidth}×{slot.SourcePixelHeight})"
                : UiText.Get("正在加载原图");
            dimText.Foreground = _textSecondaryBrush;
            return;
        }
        if (slot.SourcePixelWidth > 0 && slot.SourcePixelHeight > 0)
        {
            dimText.Text = isSourceBili
                ? UiText.Format($"原图 {slot.SourcePixelWidth}×{slot.SourcePixelHeight}")
                : $"{slot.SourcePixelWidth}×{slot.SourcePixelHeight}";
            dimText.Foreground = _metricSimBrush;
            return;
        }
        dimText.Text = "";
        dimText.Foreground = _textSecondaryBrush;
    }

    private void OpenInspectorForCurrent(BilibiliHarvestItem item, int explicitIndex = -1)
    {
        if (_isClosed || item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper) return;
        var plan = _currentWorkspacePlan is { } cached && string.Equals(_currentWorkspacePlanItemKey, item.Key, StringComparison.Ordinal)
            ? cached
            : BilibiliComparisonPlan.Build(item, _coordinator.EvaluateItem(item));
        _inspectorItem = item;
        _inspectorCompilationEntry = null;
        _inspectorCandidates = plan.Items.Select(p => p.Candidate).ToArray();
        _inspectorActiveIdx = explicitIndex >= 0 && explicitIndex < _inspectorCandidates.Length
            ? explicitIndex
            : Math.Max(0, ResolveInspectorCandidateIndex(item));
        _inspectorSelectedRefIdx = item.SelectedWorkshopIds.Count > 0
            ? Array.FindIndex(_inspectorCandidates, c => c.Item.Id == item.SelectedWorkshopIds[0])
            : -1;
        _inspectorNarrowShowSelectedRef = false;
        ShowInspectorOverlay();
    }

    private void OpenInspectorForCompilationEntry(BilibiliHarvestItem item, CompilationEntry entry, RankedCandidateResult initial)
    {
        if (_isClosed) return;
        _inspectorItem = item;
        _inspectorCompilationEntry = entry;
        _inspectorCandidates = entry.Candidates.ToArray();
        _inspectorActiveIdx = Math.Max(0, Array.FindIndex(_inspectorCandidates, c => c.Item.Id == initial.Item.Id));
        _inspectorSelectedRefIdx = entry.SelectedWorkshopId is { } sid
            ? Array.FindIndex(_inspectorCandidates, c => c.Item.Id == sid)
            : -1;
        _inspectorNarrowShowSelectedRef = false;
        ShowInspectorOverlay();
    }

    private void ShowInspectorOverlay()
    {
        if (_inspectorItem is null) return;
        CloseSpaceDrawer();
        if (_sourcePanelExpanded)
        {
            _sourcePanelExpanded = false;
            UpdateSourcePanelVisibility();
        }
        _inspectorCts?.Cancel();
        _inspectorCts?.Dispose();
        _inspectorCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);

        _isInspectorOpen = true;
        // Full-width HD comparison: hide LeftRail + WorkspaceBorder so Inspector fills 100% of BodyGrid width!
        LeftRailBorder.Visibility = Visibility.Collapsed;
        WorkspaceBorder.Visibility = Visibility.Collapsed;
        InspectorOverlay.Visibility = Visibility.Visible;
        _inspectorZoom = 1.0;
        RenderInspectorContent(resetZoom: true);
        BuildInspectorStrip();
        UpdateInspectorLayout();

        if (ThemeService.Active.Animations)
        {
            var sb = new Storyboard();
            var fade = new DoubleAnimation { From = 0.0, To = 1.0, Duration = TimeSpan.FromMilliseconds(120) };
            Storyboard.SetTarget(fade, InspectorOverlay);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);
            var sx = new DoubleAnimation { From = 0.985, To = 1.0, Duration = TimeSpan.FromMilliseconds(120) };
            Storyboard.SetTarget(sx, (ScaleTransform)InspectorOverlay.RenderTransform);
            Storyboard.SetTargetProperty(sx, "ScaleX");
            var sy = new DoubleAnimation { From = 0.985, To = 1.0, Duration = TimeSpan.FromMilliseconds(120) };
            Storyboard.SetTarget(sy, (ScaleTransform)InspectorOverlay.RenderTransform);
            Storyboard.SetTargetProperty(sy, "ScaleY");
            sb.Children.Add(sx);
            sb.Children.Add(sy);
            sb.Begin();
        }
        else
        {
            InspectorOverlay.Opacity = 1.0;
        }
        _inspCloseBtn.Focus(FocusState.Programmatic);
    }

    private void CloseInspector()
    {
        if (!_isInspectorOpen) return;
        _isInspectorOpen = false;
        InspectorOverlay.Visibility = Visibility.Collapsed;
        UpdateProgressiveChromeVisibility();
        _inspectorCts?.Cancel();
        _inspectorCts?.Dispose();
        _inspectorCts = null;
        _inspSrcSlot.ClearAll();
        _inspRefSlot.ClearAll();
        _inspCurSlot.ClearAll();
        foreach (var t in _inspThumbSlots) ReleaseImageSlot(t);
        _inspThumbSlots.Clear();
        _inspStrip.Children.Clear();
    }

    private void UpdateInspectorLayout()
    {
        if (!_isInspectorOpen) return;
        double bodyW = BodyGrid.ActualWidth > 0 ? BodyGrid.ActualWidth : Math.Max(600, _currentMetrics.AvailableWidth - 32);
        double bodyH = BodyGrid.ActualHeight > 0 ? BodyGrid.ActualHeight : Math.Max(420, _currentMetrics.BodyHeight - 20);
        double stripReserve = _inspectorCandidates.Length > 1 ? 88.0 : 0.0;
        double paneH = Math.Max(200.0, bodyH - 156.0 - stripReserve);
        bool threePane = _inspRefPane.Visibility == Visibility.Visible;
        double innerW = Math.Max(360.0, bodyW - 48.0);
        int panes = threePane ? 3 : 2;
        double paneW = Math.Max(180.0, Math.Floor((innerW - (panes - 1) * 20.0) / panes));

        _inspSrcSlot.Frame.Width = paneW;
        _inspSrcSlot.Frame.Height = paneH;
        _inspRefSlot.Frame.Width = paneW;
        _inspRefSlot.Frame.Height = paneH;
        _inspCurSlot.Frame.Width = paneW;
        _inspCurSlot.Frame.Height = paneH;
    }

    private void RenderInspectorContent(bool resetZoom = false)
    {
        if (_inspectorItem is not { } item || _inspectorCts is not { } cts) return;
        double bodyW = BodyGrid.ActualWidth > 0 ? BodyGrid.ActualWidth : Math.Max(600, _currentMetrics.AvailableWidth - 32);
        bool hasDistinctSelectedRef = _inspectorSelectedRefIdx >= 0 && _inspectorSelectedRefIdx != _inspectorActiveIdx;
        bool threePane = hasDistinctSelectedRef && bodyW >= 1440.0;

        _inspPanes.ColumnDefinitions[1].Width = threePane ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        _inspPanes.ColumnSpacing = 20;
        _inspRefPane.Visibility = threePane ? Visibility.Visible : Visibility.Collapsed;

        // Narrow window with a distinct selected version -> offer clean reference toggle button!
        bool showNarrowToggle = hasDistinctSelectedRef && !threePane;
        _inspRefToggleBtn.Visibility = showNarrowToggle ? Visibility.Visible : Visibility.Collapsed;
        if (showNarrowToggle)
        {
            _inspRefToggleBtn.Content = _inspectorNarrowShowSelectedRef
                ? UiText.Get("切回当前候选")
                : UiText.Get("查看已选版本");
        }
        else
        {
            _inspectorNarrowShowSelectedRef = false;
        }
        UpdateInspectorLayout();

        _inspHeaderText.Text = _inspectorCompilationEntry is { } ce
            ? $"{UiText.Get("对比封面")} · {ce.RawTitle}"
            : $"{UiText.Get("对比封面")} · {item.Video.Title}";

        var target = BilibiliComparisonLayout.ResolveInspectorDecodeTarget(isThreePane: threePane);
        _coordinator.TryGetExactDisplayCoverBytes(item.Video.CoverUrl, 4096, out var srcBytes);
        BindImageSlot(_inspSrcSlot, true, item.Video.CoverUrl ?? item.Key, 0, item.Video.CoverUrl, srcBytes, target, externalCt: cts.Token, priorityOverride: ImageFetchPriority.P0);
        UpdateInspectorDimensionText(_inspSrcSlot, _inspSrcDimText, isSourceBili: true);
        _inspSrcCaption.Text = $"{item.Video.OwnerName} · {item.Video.SourceName}";

        if (threePane && _inspectorSelectedRefIdx >= 0 && _inspectorSelectedRefIdx < _inspectorCandidates.Length)
        {
            var refCand = _inspectorCandidates[_inspectorSelectedRefIdx];
            var rws = refCand.Item;
            _coordinator.TryGetCachedPreviewBytes(rws.Id, out var refBytes);
            BindImageSlot(_inspRefSlot, false, rws.Id.ToString(), rws.UpdatedUnix, rws.PreviewUrl, refBytes, target, cacheWorkshopId: rws.Id, externalCt: cts.Token, priorityOverride: ImageFetchPriority.P0, originalFallbackUrl: rws.PreviewUrl);
            UpdateInspectorDimensionText(_inspRefSlot, _inspRefDimText, isSourceBili: false);
            _inspRefCaption.Text = $"{rws.Title} · {FormatFileSize(rws.FileSizeBytes)}";
        }
        else
        {
            _inspRefSlot.ClearAll();
            _inspRefDimText.Text = "";
        }

        int displayIdx = showNarrowToggle && _inspectorNarrowShowSelectedRef ? _inspectorSelectedRefIdx : _inspectorActiveIdx;
        if (_inspectorCandidates.Length > 0 && displayIdx >= 0 && displayIdx < _inspectorCandidates.Length)
        {
            var cur = _inspectorCandidates[displayIdx];
            var ws = cur.Item;
            _coordinator.TryGetCachedPreviewBytes(ws.Id, out var curBytes);
            BindImageSlot(_inspCurSlot, false, ws.Id.ToString(), ws.UpdatedUnix, ws.PreviewUrl, curBytes, target, cacheWorkshopId: ws.Id, externalCt: cts.Token, priorityOverride: ImageFetchPriority.P0, originalFallbackUrl: ws.PreviewUrl);
            UpdateInspectorDimensionText(_inspCurSlot, _inspCurDimText, isSourceBili: false);

            string type = LocalizeWallpaperType(BilibiliCandidateRanker.NormalizeWallpaperType(ws.WallpaperType, ws.Tags));
            string res = NormalizeResolution(ws.Resolution);
            string sz = ws.FileSizeBytes > 0 ? FormatFileSize(ws.FileSizeBytes) : "—";
            int minVisual = Preferences.GetPolicyForBucket(item.Bucket).MinVisualPercent;
            string vis = cur.VisualScore is { } vs
                ? $" · {UiText.Get("封面相似度")} {BilibiliCandidateRanker.FormatVisualPercentForGate(vs, minVisual)}"
                : "";
            _inspCurCaption.Text = $"{ws.Title} · {type} · {res} · {sz}{vis}";

            var pickCand = _inspectorCandidates[_inspectorActiveIdx];
            var pws = pickCand.Item;
            bool alreadySelected = _inspectorCompilationEntry is { } cEnt
                ? cEnt.SelectedWorkshopId == pws.Id
                : IsCandidateSelected(item, pws.Id);
            if (_inspectorCompilationEntry is not null)
            {
                bool compBlocked = pickCand.HasTitleConflict || item.AlreadyOwnedWorkshopIds.Contains(pws.Id)
                    || pws.IsInstalledOnSteam || pws.IsSubscribedOnSteam;
                _inspPickBtn.Content = alreadySelected
                    ? UiText.Get("✓ 已选")
                    : compBlocked ? UiText.Get("不可订阅") : UiText.Get("选择");
                _inspPickBtn.IsEnabled = !compBlocked && !_isScanning && !_isExecuting;
            }
            else
            {
                var eval = _coordinator.EvaluateItem(item);
                var excluded = eval.Excluded.FirstOrDefault(e => e.Candidate.Item.Id == pws.Id);
                var decision = BilibiliCandidateDecision.Evaluate(item, pickCand, excluded);
                _inspPickBtn.Content = alreadySelected
                    ? UiText.Get("✓ 已选")
                    : decision.IsHardBlocked
                        ? (string.IsNullOrWhiteSpace(decision.PrimaryReasonText) ? UiText.Get("不可订阅") : decision.PrimaryReasonText)
                        : decision.CanOverrideSoft
                            ? UiText.Get("仍然选择")
                            : UiText.Get("选择");
                _inspPickBtn.IsEnabled = !decision.IsHardBlocked && !_isScanning && !_isExecuting;
            }
        }
        else
        {
            _inspCurSlot.ClearAll();
            _inspCurDimText.Text = "";
            _inspCurCaption.Text = UiText.Get("没找到对应的工坊作品");
            _inspPickBtn.IsEnabled = false;
        }

        if (resetZoom)
            SetInspectorZoom(1.0);
        else
            SetInspectorZoom(_inspectorZoom);
    }

    private void BuildInspectorStrip()
    {
        foreach (var t in _inspThumbSlots) ReleaseImageSlot(t);
        _inspThumbSlots.Clear();
        _inspStrip.Children.Clear();
        if (_inspectorCandidates.Length <= 1 || _inspectorCts is not { } cts) return;

        // 72x72 1:1 square filmstrip thumbnails (Astra Section 5).
        var thumbTarget = new DecodeTarget(144, 144, PreviewPurpose.WorkshopList);
        for (int i = 0; i < _inspectorCandidates.Length; i++)
        {
            int idx = i;
            var ws = _inspectorCandidates[i].Item;
            var slot = CreateImageSlot(cornerRadius: 6, showErrorOverlay: false, preferredStretch: Stretch.UniformToFill);
            slot.Frame.Width = 72;
            slot.Frame.Height = 72;
            _coordinator.TryGetCachedPreviewBytes(ws.Id, out var bytes);
            string url = WorkshopSubscriptions.BuildCardPreviewUrl(ws.PreviewUrl, 256);
            BindImageSlot(slot, false, ws.Id.ToString(), ws.UpdatedUnix, string.IsNullOrEmpty(url) ? ws.PreviewUrl : url, bytes, thumbTarget, cacheWorkshopId: ws.Id, externalCt: cts.Token, priorityOverride: ImageFetchPriority.P1, originalFallbackUrl: ws.PreviewUrl);
            _inspThumbSlots.Add(slot);

            var border = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(2),
                BorderBrush = idx == _inspectorActiveIdx ? _tabAccentLineBrush : _borderHairlineBrush,
                Child = slot.Frame
            };
            border.Tapped += (_, e) =>
            {
                e.Handled = true;
                _inspectorActiveIdx = idx;
                _inspectorNarrowShowSelectedRef = false;
                RenderInspectorContent(resetZoom: false);
                HighlightInspectorStrip();
            };
            _inspStrip.Children.Add(border);
        }
    }

    private void HighlightInspectorStrip()
    {
        for (int i = 0; i < _inspStrip.Children.Count; i++)
        {
            if (_inspStrip.Children[i] is Border b)
            {
                bool active = i == _inspectorActiveIdx;
                b.BorderBrush = active ? _tabAccentLineBrush : _borderHairlineBrush;
            }
        }
    }

    private void OnInspectorWheel(object sender, PointerRoutedEventArgs e)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        e.Handled = true;
        int delta = e.GetCurrentPoint(InspectorOverlay).Properties.MouseWheelDelta;
        SetInspectorZoom(Math.Clamp(_inspectorZoom + (delta > 0 ? 0.25 : -0.25), 1.0, 4.0));
    }

    private void SetInspectorZoom(double factor)
    {
        _inspectorZoom = Math.Clamp(factor, 1.0, 4.0);
        float z = (float)_inspectorZoom;
        _inspSrcScroll.ChangeView(null, null, z, disableAnimation: true);
        _inspRefScroll.ChangeView(null, null, z, disableAnimation: true);
        _inspCurScroll.ChangeView(null, null, z, disableAnimation: true);
    }

    private void HandleInspectorKeyDown(KeyRoutedEventArgs e)
    {
        int digit = TryMapDigitKey(e.Key);
        if (digit is >= 1 and <= 9 && digit <= _inspectorCandidates.Length)
        {
            _inspectorActiveIdx = digit - 1;
            _inspectorNarrowShowSelectedRef = false;
            RenderInspectorContent(resetZoom: false);
            HighlightInspectorStrip();
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Space:
            case VirtualKey.Escape:
                CloseInspector();
                e.Handled = true;
                break;
            case VirtualKey.Left:
                if (_inspectorCandidates.Length > 1)
                {
                    _inspectorActiveIdx = (_inspectorActiveIdx + _inspectorCandidates.Length - 1) % _inspectorCandidates.Length;
                    _inspectorNarrowShowSelectedRef = false;
                    RenderInspectorContent(resetZoom: false);
                    HighlightInspectorStrip();
                    e.Handled = true;
                }
                break;
            case VirtualKey.Right:
                if (_inspectorCandidates.Length > 1)
                {
                    _inspectorActiveIdx = (_inspectorActiveIdx + 1) % _inspectorCandidates.Length;
                    _inspectorNarrowShowSelectedRef = false;
                    RenderInspectorContent(resetZoom: false);
                    HighlightInspectorStrip();
                    e.Handled = true;
                }
                break;
            case VirtualKey.Number0:
            case VirtualKey.NumberPad0:
                SetInspectorZoom(1.0);
                e.Handled = true;
                break;
            case VirtualKey.Enter:
                SelectInspectorActiveCandidate();
                e.Handled = true;
                break;
        }
    }

    private void SelectInspectorActiveCandidate()
    {
        if (_inspectorItem is not { } item || _inspectorActiveIdx < 0 || _inspectorActiveIdx >= _inspectorCandidates.Length)
            return;
        var cur = _inspectorCandidates[_inspectorActiveIdx];
        var ws = cur.Item;
        WorkbenchMutationResult res;
        if (_inspectorCompilationEntry is { } entry)
        {
            res = _coordinator.SelectCompilationVersion(item.Key, entry.EntryId, ws.Id);
        }
        else
        {
            var eval = _coordinator.EvaluateItem(item);
            var excluded = eval.Excluded.FirstOrDefault(e => e.Candidate.Item.Id == ws.Id);
            var decision = BilibiliCandidateDecision.Evaluate(item, cur, excluded);
            if (decision.IsHardBlocked) return;
            var mode = decision.CanOverrideSoft ? WorkbenchSelectionMode.SoftOverride : WorkbenchSelectionMode.Normal;
            res = _coordinator.SelectCandidate(item.Key, ws.Id, mode);
        }
        if (!res.Succeeded) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        CloseInspector();
        AfterItemMutated(item);
    }

    private void DisposeInspector()
    {
        CloseInspector();
        if (_inspSrcSlot is not null) ReleaseImageSlot(_inspSrcSlot);
        if (_inspRefSlot is not null) ReleaseImageSlot(_inspRefSlot);
        if (_inspCurSlot is not null) ReleaseImageSlot(_inspCurSlot);
        foreach (var t in _inspThumbSlots) ReleaseImageSlot(t);
        _inspThumbSlots.Clear();
        _inspStrip?.Children.Clear();
    }
}
