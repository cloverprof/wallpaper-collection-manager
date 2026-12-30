using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Classification;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private static readonly double[] CreatorHueAngles = [250.0, 150.0, 70.0, 330.0, 200.0];

    private readonly SolidColorBrush[] _creatorHueBrushes =
    [
        new(), new(), new(), new(), new()
    ];
    private readonly SolidColorBrush[] _creatorHueTintBrushes =
    [
        new(), new(), new(), new(), new()
    ];

    private readonly List<WorkshopCreatorRef> _scopedCreators = [];
    private readonly Dictionary<ulong, uint> _knownAuthorMaxPages = [];
    private readonly Dictionary<ulong, uint> _knownAuthorTotals = [];
    private WorkshopSearchBackend _knownAuthorMaxPagesBackend = WorkshopSearchBackend.Unknown;
    private WorkshopCreatorViewMode _creatorViewMode = WorkshopCreatorViewMode.Folders;
    private bool _workScopeEnabled;
    private WorkshopMultiCreatorSearchCoordinator? _multiCreatorCoordinator;
    private WorkshopMultiCreatorPage? _lastMultiCreatorPage;
    private WorkshopCreatorBookStore? _creatorBookStore;
    private readonly WorkshopCreatorDirectory _creatorDirectory = new();
    private WorkshopCreatorInput? _lastDetectedProfilePaste;

    // Rail creator section elements
    private StackPanel? _railCreatorRowsHost;
    private TextBlock? _railCreatorCountBadge;
    private Button? _railAddCreatorButton;
    private SegmentedIconStrip? _railCreatorViewStrip;

    // Lazy card context menu
    private MenuFlyout? _cardContextMenu;
    private MenuFlyoutItem? _cardMenuAddCreator;
    private MenuFlyoutItem? _cardMenuOnlyCreator;
    private MenuFlyoutItem? _cardMenuCopyCreatorId;
    private WorkshopBrowseItem? _cardContextMenuTarget;

    internal bool HasCreatorScope => _scopedCreators.Count > 0;
    internal bool IsMultiCreatorActive => _scopedCreators.Count >= 2;

    private WorkshopCreatorBookStore GetOrCreateCreatorBookStore() =>
        _creatorBookStore ??= new WorkshopCreatorBookStore(LocalDataPaths.ProfileDirectory);

    private WorkshopMultiCreatorSearchCoordinator GetOrCreateMultiCreatorCoordinator() =>
        _multiCreatorCoordinator ??= new WorkshopMultiCreatorSearchCoordinator(_options.Gateway);

    private void InitializeCreatorsFeature()
    {
        InitializeCreatorPickerFlyout();
        InitializeCreatorShelves();
        UpdateCreatorScopeTokenVisual();
    }

    private void UpdateCreatorHueBrushes(bool light, bool highContrast, Color hcAccent)
    {
        double l = light ? 0.52 : 0.74;
        const double c = 0.14;
        byte tintAlpha = light ? (byte)34 : (byte)46;

        for (int i = 0; i < _creatorHueBrushes.Length; i++)
        {
            Color col;
            if (highContrast)
            {
                col = hcAccent;
            }
            else
            {
                var rgb = OklchColorMath.OklchToRgb(l, c, CreatorHueAngles[i]);
                col = Color.FromArgb(255, rgb.R, rgb.G, rgb.B);
            }
            _creatorHueBrushes[i].Color = col;
            _creatorHueTintBrushes[i].Color = highContrast
                ? _panelSubtleBrush.Color
                : Color.FromArgb(tintAlpha, col.R, col.G, col.B);
        }
    }

    private int GetCreatorHueIndex(ulong steamId64)
    {
        for (int i = 0; i < _scopedCreators.Count; i++)
        {
            if (_scopedCreators[i].SteamId64 == steamId64)
                return i % _creatorHueBrushes.Length;
        }
        return (int)(steamId64 % (ulong)_creatorHueBrushes.Length);
    }

    private SolidColorBrush GetCreatorHueBrush(ulong steamId64) =>
        _creatorHueBrushes[GetCreatorHueIndex(steamId64)];

    private SolidColorBrush GetCreatorHueTintBrush(ulong steamId64) =>
        _creatorHueTintBrushes[GetCreatorHueIndex(steamId64)];

    private void ApplyCreatorsThemeResources()
    {
        CreatorScopeToken.Background = _glassControls.CardOn;
        CreatorScopeToken.BorderBrush = _glassControls.BorderOn;
        CreatorScopeTokenIcon.Foreground = _accentBrush;
        CreatorScopeTokenName.Foreground = _textPrimaryBrush;
        CreatorScopeTokenExtra.Foreground = _textSecondaryBrush;
        CreatorScopeTokenChevron.Foreground = _textSecondaryBrush;
        CreatorScopeClearButton.Foreground = _textSecondaryBrush;

        AliasTrimmedBadge.Background = _infoBlueBgBrush;
        AliasTrimmedBadge.BorderBrush = _borderHairlineBrush;
        AliasTrimmedText.Foreground = _infoBlueBrush;

        ContextCompareCreatorsButton.Foreground = _textPrimaryBrush;
        ContextCompareCreatorsButton.BorderBrush = _borderHairlineBrush;
        ContextCompareCreatorsButton.Background = _panelSubtleBrush;

        ApplyFooterButtonTheme(ShelvesContinueScanButton);
        ApplyCreatorPickerTheme();
        ApplyCreatorShelvesTheme();
    }

    private void ApplyCreatorsLocalizedText()
    {
        WorkScopeToggleLabel.Text = UiText.Get("含本作角色");
        AutomationProperties.SetName(WorkScopeToggleButton, UiText.Get("含本作角色"));
        ToolTipService.SetToolTip(WorkScopeToggleButton, UiText.Get("含本作角色"));
        NameAction(CreatorScopeClearButton, UiText.Get("清除"));
        ContextCompareCreatorsLabel.Text = UiText.Get("与其他作者一起看");
        NameAction(ContextCompareCreatorsButton, UiText.Get("与其他作者一起看"));
        EmptyCreatorRemoveKeywordBtn.Content = UiText.Get("去掉关键词");
        EmptyCreatorFolderViewBtn.Content = UiText.Get("逐个查看作者");
        ApplyCreatorPickerLocalizedText();
    }

    private Border BuildCreatorScopeSection()
    {
        var body = new StackPanel { Spacing = 6 };
        _railCreatorRowsHost = new StackPanel { Spacing = 4 };
        body.Children.Add(_railCreatorRowsHost);

        _railAddCreatorButton = new Button
        {
            Style = (Style)Root.Resources["WsGhostButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Height = 32,
            Foreground = _textPrimaryBrush,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE710", FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = UiText.Get("添加作者…"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        NameAction(_railAddCreatorButton, UiText.Get("添加作者…"));
        _railAddCreatorButton.Click += (_, _) => OpenCreatorPicker();
        body.Children.Add(_railAddCreatorButton);

        _railCreatorViewStrip = new SegmentedIconStrip(
            [
                new SegmentedOption(UiText.Get("文件夹"), "\uE8B7"),
                new SegmentedOption(UiText.Get("合并"), "\uE8FD")
            ],
            initialIndex: _creatorViewMode == WorkshopCreatorViewMode.Combined ? 1 : 0,
            _glassControls,
            automationName: UiText.Get("视图"))
        {
            Visibility = Visibility.Collapsed
        };
        _railCreatorViewStrip.SelectionChanged += idx =>
        {
            if (_suppressUiEvents || IsClosingOrHidden) return;
            SetCreatorViewMode(idx == 1 ? WorkshopCreatorViewMode.Combined : WorkshopCreatorViewMode.Folders);
        };
        body.Children.Add(_railCreatorViewStrip);

        _railCreatorCountBadge = new TextBlock
        {
            FontSize = 11,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        Typography.SetNumeralAlignment(_railCreatorCountBadge, FontNumeralAlignment.Tabular);

        var section = BuildFilterSection(UiText.Get("作者"), body, defaultExpanded: true, trailingHeaderElement: _railCreatorCountBadge);
        RefreshRailCreatorScopeUi();
        return section;
    }

    private void RefreshRailCreatorScopeUi()
    {
        if (_railCreatorRowsHost is null) return;
        _railCreatorRowsHost.Children.Clear();

        for (int i = 0; i < _scopedCreators.Count; i++)
        {
            var creator = _scopedCreators[i];
            int hueIdx = i % _creatorHueBrushes.Length;

            var rowGrid = new Grid { ColumnSpacing = 6, Height = 36, Padding = new Thickness(4, 0, 2, 0) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = _creatorHueBrushes[hueIdx],
                VerticalAlignment = VerticalAlignment.Center
            };
            rowGrid.Children.Add(dot);

            var nameText = new TextBlock
            {
                Text = creator.SafeDisplayName,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                IsTextSelectionEnabled = true,
                Foreground = _textPrimaryBrush
            };
            Grid.SetColumn(nameText, 1);
            rowGrid.Children.Add(nameText);

            uint sliceTotal = GetSliceTotalForAuthor(creator.SteamId64);
            if (sliceTotal > 0)
            {
                var countText = new TextBlock
                {
                    Text = sliceTotal.ToString("N0", CultureInfo.CurrentCulture),
                    FontSize = 11,
                    Foreground = _textSecondaryBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Typography.SetNumeralAlignment(countText, FontNumeralAlignment.Tabular);
                Grid.SetColumn(countText, 2);
                rowGrid.Children.Add(countText);
            }

            ulong idToRemove = creator.SteamId64;
            var removeBtn = new Button
            {
                Width = 30,
                Height = 30,
                MinWidth = 30,
                MinHeight = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0),
                Background = _transparentBrush,
                Foreground = _textSecondaryBrush,
                Content = new FontIcon { Glyph = "\uE711", FontSize = 10 }
            };
            NameAction(removeBtn, UiText.Get("移除"));
            removeBtn.Click += (_, _) => RemoveScopedCreator(idToRemove, executeImmediately: true);
            Grid.SetColumn(removeBtn, 3);
            rowGrid.Children.Add(removeBtn);

            _railCreatorRowsHost.Children.Add(rowGrid);
        }

        if (_railCreatorCountBadge is not null)
        {
            _railCreatorCountBadge.Visibility = _scopedCreators.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _railCreatorCountBadge.Text = $"{_scopedCreators.Count}/{WorkshopCreatorInputParser.MaxCreatorScope}";
        }

        if (_railCreatorViewStrip is not null)
        {
            _railCreatorViewStrip.Visibility = _scopedCreators.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
            _railCreatorViewStrip.SelectedIndex = _creatorViewMode == WorkshopCreatorViewMode.Combined ? 1 : 0;
        }
    }

    private uint GetSliceTotalForAuthor(ulong authorId)
    {
        if (_lastMultiCreatorPage is null) return 0;
        for (int i = 0; i < _lastMultiCreatorPage.Slices.Count; i++)
        {
            if (_lastMultiCreatorPage.Slices[i].AuthorId == authorId)
                return _lastMultiCreatorPage.Slices[i].AuthorTotal;
        }
        return 0;
    }

    private void UpdateCreatorScopeTokenVisual()
    {
        if (_scopedCreators.Count == 0)
        {
            CreatorScopeToken.Visibility = Visibility.Collapsed;
            UpdateSortComboForCreatorScope();
            UpdateWorkScopeToggleVisibility();
            return;
        }

        CreatorScopeToken.Visibility = Visibility.Visible;
        var first = _scopedCreators[0];
        CreatorScopeTokenName.Text = first.SafeDisplayName;
        if (_scopedCreators.Count > 1)
        {
            CreatorScopeTokenExtra.Text = $"+{_scopedCreators.Count - 1}";
            CreatorScopeTokenExtra.Visibility = Visibility.Visible;
        }
        else
        {
            CreatorScopeTokenExtra.Visibility = Visibility.Collapsed;
        }

        string allNames = string.Join("、", _scopedCreators.Select(static c => c.SafeDisplayName));
        string a11yName = UiText.Format($"作者范围：{allNames}");
        AutomationProperties.SetName(CreatorScopeToken, a11yName);
        ToolTipService.SetToolTip(CreatorScopeToken, a11yName);

        UpdateSortComboForCreatorScope();
        UpdateWorkScopeToggleVisibility();
    }

    private void CreatorScopeToken_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!IsClosingOrHidden) CreatorScopeClearButton.Visibility = Visibility.Visible;
    }

    private void CreatorScopeToken_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!IsClosingOrHidden) CreatorScopeClearButton.Visibility = Visibility.Collapsed;
    }

    private void CreatorScopeToken_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsClosingOrHidden) return;
        if (IsDescendantOfInteractiveChild(e.OriginalSource as DependencyObject)) return;
        e.Handled = true;
        OpenCreatorPicker();
    }

    private void CreatorScopeClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsClosingOrHidden) return;
        ClearCreatorScope(executeImmediately: true);
    }

    private void ContextCompareCreatorsButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsClosingOrHidden || _currentAuthorSteamId == 0) return;
        string name = ContextName ?? _currentAuthorSteamId.ToString(CultureInfo.InvariantCulture);
        AddScopedCreator(_currentAuthorSteamId, name, executeImmediately: false);
        OpenCreatorPicker();
    }

    private bool AddScopedCreator(ulong steamId64, string? displayName, bool executeImmediately)
    {
        if (steamId64 == 0) return false;
        int existing = _scopedCreators.FindIndex(c => c.SteamId64 == steamId64);
        string resolvedName = ResolveBestCreatorName(steamId64, displayName);
        if (existing >= 0)
        {
            if (resolvedName.Length > 0 && _scopedCreators[existing].DisplayName != resolvedName)
                _scopedCreators[existing] = _scopedCreators[existing] with { DisplayName = resolvedName };
            RefreshCreatorScopeSurfaces();
            return true;
        }

        if (_scopedCreators.Count >= WorkshopCreatorInputParser.MaxCreatorScope)
        {
            _options.ShowToast?.Invoke(UiText.Get("按作者搜索"), UiText.Get("最多同时 5 位作者"));
            return false;
        }

        _scopedCreators.Add(new WorkshopCreatorRef(steamId64, resolvedName, WorkshopCreatorSource.Resolved));
        GetOrCreateCreatorBookStore().RecordRecent(steamId64, resolvedName);
        _knownAuthorMaxPages.Clear();
        _knownAuthorTotals.Clear();
        SyncBrowseModeFromCreatorScope();
        RefreshCreatorScopeSurfaces();
        if (executeImmediately)
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        return true;
    }

    private void RemoveScopedCreator(ulong steamId64, bool executeImmediately)
    {
        int removed = _scopedCreators.RemoveAll(c => c.SteamId64 == steamId64);
        if (removed == 0) return;
        _knownAuthorMaxPages.Clear();
        _knownAuthorTotals.Clear();
        SyncBrowseModeFromCreatorScope();
        RefreshCreatorScopeSurfaces();
        if (executeImmediately)
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void ClearCreatorScope(bool executeImmediately)
    {
        if (_scopedCreators.Count == 0 && _currentMode != WorkshopBrowseMode.MultiAuthor) return;
        _scopedCreators.Clear();
        _knownAuthorMaxPages.Clear();
        _knownAuthorTotals.Clear();
        _workScopeEnabled = false;
        _lastMultiCreatorPage = null;
        if (_currentMode is WorkshopBrowseMode.MultiAuthor or WorkshopBrowseMode.AuthorPublished)
        {
            _currentMode = WorkshopBrowseMode.Items;
            _currentAuthorSteamId = 0;
            _currentAuthorName = null;
        }
        RefreshCreatorScopeSurfaces();
        if (executeImmediately)
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void SyncBrowseModeFromCreatorScope()
    {
        if (_scopedCreators.Count >= 2)
        {
            _currentMode = WorkshopBrowseMode.MultiAuthor;
            _currentAuthorSteamId = 0;
            _currentAuthorName = null;
            _currentCollectionId = 0;
            _currentCollectionTitle = null;
        }
        else if (_scopedCreators.Count == 1)
        {
            _currentMode = WorkshopBrowseMode.AuthorPublished;
            _currentAuthorSteamId = _scopedCreators[0].SteamId64;
            _currentAuthorName = _scopedCreators[0].SafeDisplayName;
            _currentCollectionId = 0;
            _currentCollectionTitle = null;
        }
        else if (_currentMode is WorkshopBrowseMode.MultiAuthor or WorkshopBrowseMode.AuthorPublished)
        {
            _currentMode = WorkshopBrowseMode.Items;
            _currentAuthorSteamId = 0;
            _currentAuthorName = null;
            _workScopeEnabled = false;
        }

        if (_scopedCreators.Count > 0 && WorkshopCreatorQueryPlanner.IsTrendSort(_currentSort))
        {
            _currentSort = WorkshopBrowseSort.MostRecent;
            SelectSortOptionInCombo(_currentSort);
        }
    }

    private void RefreshCreatorScopeSurfaces()
    {
        UpdateCreatorScopeTokenVisual();
        RefreshRailCreatorScopeUi();
        RefreshWorkshopPresetBar();
        if (_pickerOpen) RefreshCreatorPickerSelectedChips();
    }

    private void SetCreatorViewMode(WorkshopCreatorViewMode mode)
    {
        if (_creatorViewMode == mode) return;
        _creatorViewMode = mode;
        _suppressUiEvents = true;
        try
        {
            if (_railCreatorViewStrip is not null)
                _railCreatorViewStrip.SelectedIndex = mode == WorkshopCreatorViewMode.Combined ? 1 : 0;
            if (_pickerViewStrip is not null)
                _pickerViewStrip.SelectedIndex = mode == WorkshopCreatorViewMode.Combined ? 1 : 0;
        }
        finally { _suppressUiEvents = false; }

        RefreshWorkshopPresetBar();
        if (_currentMode == WorkshopBrowseMode.MultiAuthor && _lastMultiCreatorPage is not null)
        {
            // Zero network requests: re-render from cached multi-creator page (§3.5 / A8).
            ApplyMultiCreatorPageToUi(_lastMultiCreatorPage, scrollReset: false);
        }
    }

    private void ApplyCreatorScopeFromQuery(WorkshopSearchQuery q, WorkshopCreatorViewMode? restoredViewMode = null)
    {
        _scopedCreators.Clear();
        _knownAuthorMaxPages.Clear();
        _knownAuthorTotals.Clear();
        _workScopeEnabled = false;
        if (restoredViewMode is { } vm) _creatorViewMode = vm;

        if (q.AuthorSteamIds is { Count: > 0 })
        {
            for (int i = 0; i < q.AuthorSteamIds.Count && _scopedCreators.Count < WorkshopCreatorInputParser.MaxCreatorScope; i++)
            {
                ulong id = q.AuthorSteamIds[i];
                if (id == 0) continue;
                _scopedCreators.Add(new WorkshopCreatorRef(id, ResolveBestCreatorName(id, null)));
            }
        }
        else if (q.Mode == WorkshopBrowseMode.AuthorPublished && q.AuthorSteamId != 0)
        {
            _scopedCreators.Add(new WorkshopCreatorRef(q.AuthorSteamId, ResolveBestCreatorName(q.AuthorSteamId, _currentAuthorName)));
        }

        RefreshCreatorScopeSurfaces();
    }

    private string ResolveBestCreatorName(ulong steamId64, string? hint)
    {
        if (DisplayName(hint) is { } cleanHint) return cleanHint;
        if (DisplayName(_options.GetCachedAuthorName?.Invoke(steamId64)) is { } local) return local;
        if (SteamWorkshopCatalog.TryGetCachedAuthorName(steamId64, out string? session) && DisplayName(session) is { } cleanSession)
            return cleanSession;
        if (_creatorDirectory.TryGetById(steamId64, out var dirRef) && !string.IsNullOrWhiteSpace(dirRef.DisplayName))
            return dirRef.DisplayName;
        return steamId64.ToString(CultureInfo.InvariantCulture);
    }

    private void UpdateSortComboForCreatorScope()
    {
        if (SortCombo.ItemsSource is not SortOption[] opts) return;
        bool inCreatorScope = _scopedCreators.Count > 0 || _currentMode is WorkshopBrowseMode.AuthorPublished or WorkshopBrowseMode.MultiAuthor;
        ToolTipService.SetToolTip(
            SortCombo,
            inCreatorScope ? UiText.Get("作者作品不支持趋势排序") : null);
        if (inCreatorScope && WorkshopCreatorQueryPlanner.IsTrendSort(_currentSort))
        {
            _currentSort = WorkshopBrowseSort.MostRecent;
            SelectSortOptionInCombo(_currentSort);
        }
    }

    private void SelectSortOptionInCombo(WorkshopBrowseSort sort)
    {
        if (SortCombo.ItemsSource is not SortOption[] sortOpts) return;
        int idx = Array.FindIndex(sortOpts, o => o.Sort == sort);
        if (idx < 0) return;
        _suppressUiEvents = true;
        try { SortCombo.SelectedIndex = idx; }
        finally { _suppressUiEvents = false; }
    }

    private void UpdateWorkScopeToggleVisibility()
    {
        bool show = (_scopedCreators.Count > 0 || _currentMode == WorkshopBrowseMode.AuthorPublished)
            && _currentAliasResolution?.MatchedWork is not null;
        WorkScopeToggleButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show && _workScopeEnabled)
        {
            _workScopeEnabled = false;
            _suppressUiEvents = true;
            try { WorkScopeToggleButton.IsChecked = false; }
            finally { _suppressUiEvents = false; }
        }
    }

    private void WorkScopeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || IsClosingOrHidden) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _workScopeEnabled = WorkScopeToggleButton.IsChecked == true;
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
    }

    private async Task ExecuteMultiCreatorBrowseAsync(
        WorkshopSearchQuery query,
        int epoch,
        int hideEpoch,
        CancellationToken ctsToken,
        CancellationToken timeoutToken,
        double restoreScrollOffset)
    {
        IReadOnlyList<string>? multiAliasTerms = null;
        bool useMultiAlias = false;
        if (!_workScopeEnabled && TryGetActiveMultiAliasTerms(query.SearchText, out var resolvedMulti))
        {
            multiAliasTerms = resolvedMulti;
            useMultiAlias = true;
        }

        string[]? workScopeTerms = _workScopeEnabled
            ? WorkshopCreatorQueryPlanner.BuildWorkScopeTerms(_currentAliasResolution, query.SearchText)
            : null;

        if (WorkshopSubscriptions.IsHttpRateLimited || WorkshopSubscriptions.IsHttpBrowseCircuitOpen)
        {
            ShowDiagnosticBanner(new WorkshopDiagnostic(
                WorkshopErrorCodes.WorkshopRateLimited,
                UiText.Get("按作者搜索"),
                UiText.Get("Steam 网页接口限流中，已改用 Steam 本地接口（关键词在本地筛选）")));
        }

        var coordinator = GetOrCreateMultiCreatorCoordinator();
        var authorsSnapshot = _scopedCreators.ToArray();

        var expectedBackend = (WorkshopSubscriptions.IsHttpRateLimited || WorkshopSubscriptions.IsHttpBrowseCircuitOpen)
            ? WorkshopSearchBackend.NativeSteamUgc
            : WorkshopSearchBackend.HttpSsr;
        if (_knownAuthorMaxPagesBackend != expectedBackend)
        {
            _knownAuthorMaxPages.Clear();
            _knownAuthorMaxPagesBackend = expectedBackend;
        }

        var result = await coordinator.SearchAsync(
            authorsSnapshot,
            query,
            multiAliasTerms,
            useMultiAlias,
            _workScopeEnabled,
            workScopeTerms,
            _knownAuthorMaxPages,
            _knownAuthorTotals,
            timeoutToken);

        if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ctsToken.IsCancellationRequested || epoch != _requestEpoch)
            return;

        // Record max known pages & totals per author for future page skips without shrinking totals.
        uint effPageSize = result.Combined.EffectivePageSize;
        if (result.Combined.BackendSource != WorkshopSearchBackend.Unknown)
            _knownAuthorMaxPagesBackend = result.Combined.BackendSource;
        for (int i = 0; i < result.Slices.Count; i++)
        {
            var s = result.Slices[i];
            if (s.State is WorkshopCreatorSliceState.Ok or WorkshopCreatorSliceState.Empty && s.AuthorTotal > 0)
            {
                uint sz = s.LastPageSize > 0 ? s.LastPageSize : effPageSize;
                _knownAuthorMaxPages[s.AuthorId] = WorkshopPagination.ComputeTotalPages(s.AuthorTotal, sz);
                _knownAuthorTotals[s.AuthorId] = s.AuthorTotal;
            }
        }

        _lastMultiCreatorPage = result;
        _currentPageData = result.Combined;
        _rawPageItems = result.Combined.Items.Where(i => _ratingFilter.Allows(i.Item.Rating)).ToList();

        ApplyMultiCreatorPageToUi(result, scrollReset: restoreScrollOffset <= 0);
        RefreshRailCreatorScopeUi();

        if (restoreScrollOffset > 0)
        {
            var targetScroller = _creatorViewMode == WorkshopCreatorViewMode.Folders ? CreatorShelvesScroll : CardsScrollViewer;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch && Root.IsLoaded && epoch == _requestEpoch)
                    targetScroller.ChangeView(null, restoreScrollOffset, null, disableAnimation: true);
            });
        }
    }

    private async Task ContinueCreatorLibraryScanAsync()
    {
        if (IsClosingOrHidden || _isSearching || _lastMultiCreatorPage is null) return;
        int epoch = Interlocked.Increment(ref _requestEpoch);
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        CancelActiveSearch();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _searchCts = cts;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        SetSearchBusy(true);
        try
        {
            var coordinator = GetOrCreateMultiCreatorCoordinator();
            var next = await coordinator.ContinueLibraryScanAsync(_lastMultiCreatorPage, BuildCurrentQuery(page: 1), timeoutCts.Token);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || cts.IsCancellationRequested || epoch != _requestEpoch)
                return;

            _lastMultiCreatorPage = next;
            _currentPageData = next.Combined;
            _rawPageItems = next.Combined.Items.Where(i => _ratingFilter.Allows(i.Item.Rating)).ToList();
            ApplyMultiCreatorPageToUi(next, scrollReset: false);
            RefreshRailCreatorScopeUi();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || IsClosingOrHidden) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden && epoch == _requestEpoch)
                ShowDiagnosticBanner(WorkshopDiagnostics.Classify(ex));
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
            if (epoch == _requestEpoch && !IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch)
                SetSearchBusy(false);
        }
    }

    private void ApplyMultiCreatorPageToUi(WorkshopMultiCreatorPage multiPage, bool scrollReset)
    {
        bool folderView = _creatorViewMode == WorkshopCreatorViewMode.Folders;
        bool isLibraryScan = multiPage.Plan.Strategy == WorkshopCreatorFetchStrategy.LibraryScan;

        // Alias trimmed badge
        if (multiPage.Plan.AliasesWereTrimmed)
        {
            AliasTrimmedBadge.Visibility = Visibility.Visible;
            AliasTrimmedText.Text = UiText.Format($"别名收敛为 {multiPage.Plan.EffectiveServerTerms.Count} 词");
            ToolTipService.SetToolTip(AliasTrimmedBadge, string.Join(" · ", multiPage.Plan.DroppedAliasTerms));
        }
        else
        {
            AliasTrimmedBadge.Visibility = Visibility.Collapsed;
        }

        if (multiPage.HasRateLimitedSlice)
        {
            ShowDiagnosticBanner(new WorkshopDiagnostic(
                WorkshopErrorCodes.WorkshopRateLimited,
                UiText.Get("按作者搜索"),
                UiText.Get("Steam 网页接口限流中，已改用 Steam 本地接口（关键词在本地筛选）")));
        }

        RenderContextHeader(multiPage.Combined);

        if (folderView)
        {
            CardsScrollViewer.Visibility = Visibility.Collapsed;
            // Clear stale hidden grid items so Ctrl+A / QuickSelectPage can never select invisible previous-page items.
            ClearVisibleItems();
            if (scrollReset) CreatorShelvesScroll.ChangeView(null, 0, null, disableAnimation: true);
            RenderCreatorShelves(multiPage);

            uint totalMatchedOnPage = (uint)multiPage.Slices.Sum(s => FilterSliceItemsLocally(s.Items).Count);
            if (isLibraryScan)
            {
                ResultSummaryText.Text = UiText.Format($"已扫描 {multiPage.TotalScanned} / {multiPage.TotalAuthorCatalogCount} 件 · 匹配 {totalMatchedOnPage}");
            }
            else
            {
                string countPart = multiPage.TotalIsExact
                    ? UiText.Format($"{multiPage.Slices.Count} 位作者 · 共 {multiPage.Combined.TotalMatching} 件")
                    : UiText.Format($"{multiPage.Slices.Count} 位作者 · 约 {multiPage.Combined.TotalMatching} 件");
                ResultSummaryText.Text = $"{countPart} · {UiText.Format($"本页匹配 {totalMatchedOnPage}")}";
            }

            UpdatePaginationControls(
                page: multiPage.Combined.Page,
                totalPages: 0,
                hasPrev: false,
                hasNext: false,
                pageItemCount: (int)totalMatchedOnPage,
                pageSizeLabel: null,
                showPager: false,
                libraryScanMore: false);

            bool showShelvesMore = isLibraryScan && multiPage.HasMoreToScan;
            ShelvesContinueScanButton.Visibility = showShelvesMore ? Visibility.Visible : Visibility.Collapsed;
            if (showShelvesMore)
            {
                ShelvesContinueScanButton.Content = UiText.Format($"继续扫描（已扫描 {multiPage.TotalScanned} / {multiPage.TotalAuthorCatalogCount}）");
                NameAction(ShelvesContinueScanButton, (string)ShelvesContinueScanButton.Content);
            }
        }
        else
        {
            CreatorShelvesScroll.Visibility = Visibility.Collapsed;
            if (scrollReset) CardsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            RebuildVisibleItems(forceReset: scrollReset);

            if (isLibraryScan)
            {
                ResultSummaryText.Text = UiText.Format($"已扫描 {multiPage.TotalScanned} / {multiPage.TotalAuthorCatalogCount} 件 · 匹配 {_visibleItems.Count}");
                UpdatePaginationControls(
                    page: 1u,
                    totalPages: 0u,
                    hasPrev: false,
                    hasNext: false,
                    pageItemCount: _visibleItems.Count,
                    pageSizeLabel: null,
                    showPager: false,
                    libraryScanMore: multiPage.HasMoreToScan,
                    scannedCount: multiPage.TotalScanned,
                    catalogTotal: multiPage.TotalAuthorCatalogCount);
            }
            else
            {
                ResultSummaryText.Text = multiPage.TotalIsExact
                    ? UiText.Format($"{multiPage.Slices.Count} 位作者 · 共 {multiPage.Combined.TotalMatching} 件")
                    : UiText.Format($"{multiPage.Slices.Count} 位作者 · 约 {multiPage.Combined.TotalMatching} 件");

                uint maxPages = WorkshopMultiCreatorSearchCoordinator.ComputeMaxAuthorPages(multiPage);
                uint page = multiPage.Combined.Page;
                UpdatePaginationControls(
                    page: page,
                    totalPages: maxPages,
                    hasPrev: page > 1u,
                    hasNext: page < Math.Min(maxPages, WorkshopPagination.MaxPageNumber),
                    pageItemCount: _visibleItems.Count,
                    pageSizeLabel: null,
                    showPager: true,
                    libraryScanMore: false,
                    hiddenInstalledCount: _lastHiddenInstalledCount);
            }

            if (_visibleItems.Count == 0)
                ShowMultiCreatorZeroResultRescue();
        }

        UpdateSelectionSummary();
    }

    private void ShowMultiCreatorZeroResultRescue()
    {
        string kw = (SearchInput.Text ?? "").Trim();
        EmptyStateTitle.Text = kw.Length > 0
            ? UiText.Format($"这些作者没有匹配「{kw}」的作品")
            : UiText.Get("未找到符合条件的壁纸");
        EmptyStateSubtitle.Text = UiText.Get("可尝试放宽左侧筛选、切换排序，或检查年龄分级过滤。");
        EmptyCreatorRemoveKeywordBtn.Visibility = kw.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyCreatorFolderViewBtn.Visibility = _creatorViewMode == WorkshopCreatorViewMode.Combined && _scopedCreators.Count >= 2
            ? Visibility.Visible
            : Visibility.Collapsed;
        EmptyCreatorRescueRow.Visibility =
            EmptyCreatorRemoveKeywordBtn.Visibility == Visibility.Visible || EmptyCreatorFolderViewBtn.Visibility == Visibility.Visible
                ? Visibility.Visible
                : Visibility.Collapsed;
        EmptyStatePanel.Visibility = Visibility.Visible;
        CardsScrollViewer.Visibility = Visibility.Collapsed;
        UpdateEmptyStateAliasRescue();
    }

    private void EmptyCreatorRemoveKeywordBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressUiEvents = true;
        try { SearchInput.Text = ""; }
        finally { _suppressUiEvents = false; }
        OnSearchTextChangedForAliases("", resetMultiAlias: true);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void EmptyCreatorFolderViewBtn_Click(object sender, RoutedEventArgs e) =>
        SetCreatorViewMode(WorkshopCreatorViewMode.Folders);

    // ─── Lazy card right-click MenuFlyout (§3.6 G) ──────────────────────────

    private void ShowCardContextMenu(FrameworkElement anchor, WorkshopBrowseItem item)
    {
        if (IsClosingOrHidden || item.OwnerSteamId == 0) return;

        if (_cardContextMenu is null)
        {
            _cardMenuAddCreator = new MenuFlyoutItem { Icon = new FontIcon { Glyph = "\uE710" } };
            _cardMenuAddCreator.Click += (_, _) =>
            {
                if (_cardContextMenuTarget is { OwnerSteamId: > 0 } t)
                    AddScopedCreator(t.OwnerSteamId, FriendlyAuthor(t), executeImmediately: true);
            };
            _cardMenuOnlyCreator = new MenuFlyoutItem
            {
                Text = UiText.Get("只看此作者"),
                Icon = new FontIcon { Glyph = "\uE77B" }
            };
            _cardMenuOnlyCreator.Click += (_, _) =>
            {
                if (_cardContextMenuTarget is { OwnerSteamId: > 0 } t)
                    OpenAuthorView(t.OwnerSteamId, FriendlyAuthor(t));
            };
            _cardMenuCopyCreatorId = new MenuFlyoutItem
            {
                Text = UiText.Get("复制作者 Steam ID"),
                Icon = new FontIcon { Glyph = "\uE8C8" }
            };
            _cardMenuCopyCreatorId.Click += (_, _) =>
            {
                if (_cardContextMenuTarget is { OwnerSteamId: > 0 } t)
                {
                    string idText = t.OwnerSteamId.ToString(CultureInfo.InvariantCulture);
                    if (WallpaperClipboardHelper.TryCopyText(idText))
                        _options.ShowToast?.Invoke(UiText.Get("已复制"), idText);
                }
            };

            _cardContextMenu = UiFlyouts.CreateMenu();
            _cardContextMenu.Items.Add(_cardMenuAddCreator);
            _cardContextMenu.Items.Add(_cardMenuOnlyCreator);
            _cardContextMenu.Items.Add(_cardMenuCopyCreatorId);
        }

        _cardContextMenuTarget = item;
        string authorName = FriendlyAuthor(item) ?? item.OwnerSteamId.ToString(CultureInfo.InvariantCulture);
        if (_cardMenuAddCreator is not null)
        {
            _cardMenuAddCreator.Text = UiText.Format($"加入作者筛选 · {authorName}");
            _cardMenuAddCreator.IsEnabled = _scopedCreators.Count < WorkshopCreatorInputParser.MaxCreatorScope
                || _scopedCreators.Any(c => c.SteamId64 == item.OwnerSteamId);
        }
        UiFlyouts.RefreshTheme(_cardContextMenu);
        _cardContextMenu.ShowAt(anchor);
    }

    private void CleanupCreatorsForHide()
    {
        TryHideFlyout(CreatorPickerFlyout);
        CancelCreatorPickerTasks();
        _creatorDirectory.Clear();
        ClearCreatorShelvesForHide();
        _creatorBookStore?.Flush();
        _lastMultiCreatorPage = null;
        AliasTrimmedBadge.Visibility = Visibility.Collapsed;
    }

    private void DisposeCreatorsOnClose()
    {
        CleanupCreatorsForHide();
        DisposeCreatorPickerTimers();
        _creatorBookStore?.Dispose();
        _creatorBookStore = null;
        _multiCreatorCoordinator?.ClearCache();
        _multiCreatorCoordinator = null;
    }
}
