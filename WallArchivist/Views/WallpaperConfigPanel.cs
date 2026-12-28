using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel : Grid, IDisposable
{
    // Instance-owned brushes (never static DependencyObjects in WinUI 3)
    private readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private readonly SolidColorBrush ThumbFallbackBrush = new(Color.FromArgb(64, 128, 128, 128));
    private readonly SolidColorBrush FooterBorderBrush = new(Color.FromArgb(40, 255, 255, 255));
    private readonly SolidColorBrush DividerBrush = new(Color.FromArgb(45, 255, 255, 255));
    private readonly SolidColorBrush SwatchBorderBrush = new(Color.FromArgb(120, 255, 255, 255));
    private readonly SolidColorBrush AlertInfoBrush = new(Color.FromArgb(42, 148, 163, 184));
    private readonly SolidColorBrush AlertWarnBrush = new(Color.FromArgb(42, 234, 179, 8));
    private readonly SolidColorBrush AlertDangerBrush = new(Color.FromArgb(42, 239, 68, 68));
    private readonly SolidColorBrush AlertSuccessBrush = new(Color.FromArgb(42, 34, 197, 94));
    private readonly SolidColorBrush AlertDefaultBrush = new(Color.FromArgb(24, 255, 255, 255));

    private readonly IWallpaperService _wallpaperService;
    private readonly IMonitorService _monitorService;
    private readonly WallpaperConfigStore _store;
    private readonly MainViewModel _viewModel;

    private WallpaperInfo? _wallpaper;
    private WallpaperConfigDocument? _document;
    private Dictionary<string, JsonNode?> _defaultValues = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, JsonNode?> _values = new(StringComparer.OrdinalIgnoreCase);
    private int _targetMonitorIndex;
    private bool _isLoadedWallpaperActiveOnTarget;
    private bool _isPaused;
    private bool _isMuted;
    private bool _suppressEvents;
    private bool _disposed;
    private bool _isDialogOpen;
    private bool _tourHintScheduled;
    private bool _isFloatingMode;
    private bool _sidebarDockAvailable = true;
    private Func<Window?>? _hostWindowProvider;

    private readonly Dictionary<string, JsonNode?> _pendingDelta = new(StringComparer.OrdinalIgnoreCase);
    private string? _pendingDeltaFileKey;
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _thumbLoadGeneration;
    private DispatcherTimer? _debounceTimer;
    private CancellationTokenSource? _loadCts;
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;
    private readonly Grid _headerBar;
    private readonly Image _thumbImage;
    private readonly TextBlock _titleText;
    private readonly TextBlock _subtitleText;
    private readonly Button _applyDraftButton;
    private readonly Button _collapseButton;
    private readonly Button _dockToggleButton;
    private readonly FontIcon _dockToggleIcon;
    private readonly Button _windowOptionsButton;
    private readonly ToggleSwitch _overflowAlwaysOnTopToggle;
    private readonly ComboBox _monitorCombo;
    private readonly Button _applyNowButton;
    private readonly ToggleButton _pauseButton;
    private readonly FontIcon _pauseIcon;
    private readonly ToggleButton _muteButton;
    private readonly FontIcon _muteIcon;
    private readonly ToggleButton _followButton;
    private readonly TextBox _filterBox;

    private readonly StackPanel _sectionsHost;
    private readonly TextBlock _emptyHint;
    private readonly TextBlock _statusText;
    private readonly MenuFlyout _presetsMenu;

    private sealed record PropertyBinding(
        WallpaperPropertyDefinition Definition,
        FrameworkElement Container,
        Action<JsonNode?> RefreshControl,
        Button? ResetButton);

    private readonly List<PropertyBinding> _bindings = [];
    private readonly List<PropertyBinding> _conditionalBindings = [];
    private readonly Dictionary<string, PropertyBinding> _bindingByKey = new(StringComparer.OrdinalIgnoreCase);

    public event Action? DockModeToggleRequested;
    public event Action? CollapseRequested;
    public event Action? CloseRequested;
    public event Action<double>? OpacityChanged;
    public event Action<bool>? AlwaysOnTopChanged;
    public event Action<bool>? FollowSelectionChanged;
    public event Action<string, string>? WallpaperLoaded;

    public FrameworkElement DragRegionElement => _headerBar;
    public WallpaperInfo? CurrentWallpaper => _wallpaper;
    public string CurrentTitle => _wallpaper?.DisplayName ?? _document?.Title ?? UiText.Get("壁纸配置");
    public bool IsTourActive => _tourController?.IsActive == true;
    public Func<IReadOnlyList<WallpaperInfo>>? FilteredWallpapersProvider { get; set; }
    public Func<IReadOnlyList<WallpaperInfo>>? SelectedWallpapersProvider { get; set; }

    public WallpaperConfigPanel(
        IWallpaperService wallpaperService,
        IMonitorService monitorService,
        WallpaperConfigStore store,
        MainViewModel viewModel)
    {
        _wallpaperService = wallpaperService;
        _monitorService = monitorService;
        _store = store;
        _viewModel = viewModel;
        _fxCoordinator = App.Current.Services.GetService(typeof(WallpaperFxCoordinator)) as WallpaperFxCoordinator;

        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Behind-header adaptive edge scrim (rows 0-1)
        _headerScrimLayer = new Border
        {
            IsHitTestVisible = false,
            Background = TransparentBrush
        };
        SetRow(_headerScrimLayer, 0);
        SetRowSpan(_headerScrimLayer, 2);
        Children.Add(_headerScrimLayer);

        // 1. Header bar (Row 0: thumb + guaranteed >=120 DIP title + compact chrome; Row 1: dedicated status sub-row)
        _headerBar = new Grid
        {
            Padding = new Thickness(12, 10, 10, 8),
            ColumnSpacing = 0,
            RowSpacing = 5,
            Background = TransparentBrush
        };
        _headerBar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _headerBar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 120 });
        _headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _thumbImage = new Image
        {
            Stretch = Stretch.Uniform
        };
        _headerBar.Children.Add(new Border
        {
            Width = 40,
            Height = 40,
            Margin = new Thickness(0, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            Background = ThumbFallbackBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _thumbImage
        });

        _titleText = new TextBlock
        {
            Text = UiText.Get("壁纸配置"),
            FontSize = 15,
            LineHeight = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextPrimary,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetColumn(_titleText, 1);
        _headerBar.Children.Add(_titleText);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

        _tourController = new InteractiveTourController(
            this,
            tourId: "wallpaper-config-studio",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            options: new InteractiveTourOptions(CaptionTopClearance: 44.0));
        _tourChrome = TourChromeHelper.CreateEntry(
            tourId: "wallpaper-config-studio",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            startTourAction: StartConfigStudioTour,
            interactionDismissScope: this,
            compact: true);
        headerActions.Children.Add(_tourChrome.Root);

        _peekButton = MakeHeaderToggleButton("\uE7B3", UiText.Get("预览桌面，再点一次或按 Esc 返回"));
        _peekButton.Visibility = Visibility.Collapsed;
        _peekButton.IsEnabled = false;
        _peekButton.Click += (_, _) =>
        {
            if (!_isFloatingMode)
            {
                _peekButton.IsChecked = false;
                return;
            }
            PeekChanged?.Invoke(_peekButton.IsChecked == true ? _headerBar : null);
        };
        headerActions.Children.Add(_peekButton);
        _surfaceBar = new StudioScrubberBar(UiText.Get("面板不透明度"), 0, 100, 1, 40, x => $"{x:0}%", brushes: _glassBrushes);
        ToolTipService.SetToolTip(_surfaceBar, UiText.Get("调节浮窗玻璃底板浓度（0%–100%）：越低越通透，文字由阴影与卡片底保证可读。"));
        _surfaceBar.Edited += (value, _) =>
        {
            SyncHostSurfaceBackground();
            OpacityChanged?.Invoke(value / 100);
        };

        _overflowAlwaysOnTopToggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };

        _windowOptionsButton = MakeHeaderIconButton("\uE713", UiText.Get("浮窗选项（透明度 / 置顶）"));
        _windowOptionsButton.Visibility = Visibility.Collapsed;
        _windowOptionsButton.IsEnabled = false;
        _windowOptionsButton.Flyout = BuildWindowOptionsOverflowFlyout();
        headerActions.Children.Add(_windowOptionsButton);

        _overflowAlwaysOnTopToggle.Toggled += (_, _) =>
        {
            if (!_suppressEvents) AlwaysOnTopChanged?.Invoke(_overflowAlwaysOnTopToggle.IsOn);
        };

        _collapseButton = MakeHeaderIconButton("\uE921", UiText.Get("收起为标题条"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_collapseButton, UiText.Get("收起为标题条"));
        _collapseButton.Visibility = Visibility.Collapsed;
        _collapseButton.IsEnabled = false;
        _collapseButton.Click += (_, _) => CollapseRequested?.Invoke();
        headerActions.Children.Add(_collapseButton);

        _dockToggleIcon = new FontIcon { Glyph = "\uE90C", FontSize = 13 };
        _dockToggleButton = new Button
        {
            Width = 28, Height = 28, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6), Background = TransparentBrush,
            BorderThickness = new Thickness(0), Content = _dockToggleIcon
        };
        ToolTipService.SetToolTip(_dockToggleButton, UiText.Get("停靠为主窗右侧边栏"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_dockToggleButton, UiText.Get("停靠为主窗右侧边栏"));
        _dockToggleButton.Click += (_, _) => DockModeToggleRequested?.Invoke();
        headerActions.Children.Add(_dockToggleButton);

        var closeButton = MakeHeaderIconButton("\uE711", UiText.Get("关闭配置面板"));
        closeButton.Click += (_, _) => CloseRequested?.Invoke();
        headerActions.Children.Add(closeButton);

        SetColumn(headerActions, 2);
        _headerBar.Children.Add(headerActions);

        // Row 1: Dedicated full-width inline subtitle row (plain muted text, no colored badge/pill)
        var statusSubRow = new Grid { ColumnSpacing = 8 };
        statusSubRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusSubRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _subtitleText = new TextBlock
        {
            FontSize = 12,
            Foreground = _glassBrushes.TextSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusSubRow.Children.Add(_subtitleText);

        _applyDraftButton = new Button
        {
            Content = UiText.Get("应用到桌面"),
            Height = 22,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        ToolTipService.SetToolTip(_applyDraftButton, UiText.Get("将当前壁纸与已保存参数应用到所选屏幕"));
        _applyDraftButton.Click += async (_, _) => await SafeRunAsync(() => ApplyWallpaperToTargetMonitorAsync(forceSwitch: true));
        SetColumn(_applyDraftButton, 1);
        statusSubRow.Children.Add(_applyDraftButton);

        SetRow(statusSubRow, 1);
        SetColumnSpan(statusSubRow, 3);
        _headerBar.Children.Add(statusSubRow);
        Children.Add(_headerBar);

        // 2. Quick bar + filter box
        var quickArea = new StackPanel { Padding = new Thickness(12, 0, 12, 6), Spacing = 5 };
        var controlsRow = new Grid { ColumnSpacing = 5 };
        controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _monitorCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Height = 30, MinHeight = 30, FontSize = 12, CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 0, 8, 0)
        };
        _monitorCombo.SelectionChanged += MonitorCombo_SelectionChanged;
        controlsRow.Children.Add(_monitorCombo);

        var playbackRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        _applyNowButton = MakeCompactButton("\uE768", UiText.Get("将此壁纸应用到所选屏幕"));
        _applyNowButton.Background = _studioPresetBgBrush;
        _applyNowButton.BorderBrush = _studioCardBorderBrush;
        _applyNowButton.Click += async (_, _) => await SafeRunAsync(() => ApplyWallpaperToTargetMonitorAsync(forceSwitch: true));
        playbackRow.Children.Add(_applyNowButton);

        var pillToggleStyle = TryGetAppStyle("GlassPillToggleStyle");
        _pauseIcon = new FontIcon { Glyph = "\uE769", FontSize = 13 };
        _pauseButton = new ToggleButton
        {
            Style = pillToggleStyle,
            Width = 30, Height = 30, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = _pauseIcon
        };
        ToolTipService.SetToolTip(_pauseButton, UiText.Get("暂停 / 继续壁纸播放"));
        _pauseButton.Click += async (_, _) => await SafeRunAsync(async () =>
        {
            _isPaused = _pauseButton.IsChecked == true;
            _pauseIcon.Glyph = _isPaused ? "\uE768" : "\uE769";
            await _wallpaperService.SendControlCommandAsync(_isPaused ? "pause" : "play", SelectedCliMonitorIndex());
            if (!_disposed) SetStatus(_isPaused ? UiText.Get("已暂停壁纸播放") : UiText.Get("已继续壁纸播放"));
        });
        playbackRow.Children.Add(_pauseButton);

        _muteIcon = new FontIcon { Glyph = "\uE767", FontSize = 13 };
        _muteButton = new ToggleButton
        {
            Style = pillToggleStyle,
            Width = 30, Height = 30, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = _muteIcon
        };
        ToolTipService.SetToolTip(_muteButton, UiText.Get("静音 / 取消静音"));
        _muteButton.Click += async (_, _) => await SafeRunAsync(async () =>
        {
            _isMuted = _muteButton.IsChecked == true;
            _muteIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
            await _wallpaperService.SendControlCommandAsync(_isMuted ? "mute" : "unmute", SelectedCliMonitorIndex());
            if (!_disposed) SetStatus(_isMuted ? UiText.Get("已静音壁纸") : UiText.Get("已取消壁纸静音"));
        });
        playbackRow.Children.Add(_muteButton);

        _followButton = new ToggleButton
        {
            Style = pillToggleStyle,
            Width = 30, Height = 30, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = "\uE895", FontSize = 13 },
            IsChecked = true
        };
        ToolTipService.SetToolTip(_followButton, UiText.Get("跟随切换：在主界面切换壁纸时自动载入其配置"));
        _followButton.Click += (_, _) => { if (!_suppressEvents) FollowSelectionChanged?.Invoke(_followButton.IsChecked == true); };
        playbackRow.Children.Add(_followButton);

        SetColumn(playbackRow, 1);
        controlsRow.Children.Add(playbackRow);
        quickArea.Children.Add(controlsRow);
        quickArea.Children.Add(BuildWorkspaceTabs());

        _filterBox = new TextBox
        {
            Style = TryGetAppStyle("GlassCompactTextBoxStyle"),
            PlaceholderText = UiText.Get("筛选壁纸属性…"),
            Height = 30, MinHeight = 28, FontSize = 12, CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 0, 8, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _filterBox.TextChanged += (_, _) => ApplyFilterAndConditions(fullPass: true);
        quickArea.Children.Add(_filterBox);

        SetRow(quickArea, 1);
        Children.Add(quickArea);

        // 3. Scrollable property list
        _sectionsHost = new StackPanel { Padding = new Thickness(12, 2, 12, 14), Spacing = 12 };
        _emptyHint = new TextBlock
        {
            Text = UiText.Get("在壁纸库中右键单击壁纸，选择“配置此壁纸”。"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = _studioMutedFgBrush,
            FontSize = 13,
            Margin = new Thickness(6, 20, 6, 10)
        };
        _sectionsHost.Children.Add(_emptyHint);

        _studioScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _studioScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _studioScroll.Content = _sectionsHost;
        SetRow(_studioScroll, 2);
        Children.Add(_studioScroll);

        _scrollBottomFadeLayer = new Border
        {
            Height = 20,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false,
            Background = TransparentBrush
        };
        SetRow(_scrollBottomFadeLayer, 2);
        Children.Add(_scrollBottomFadeLayer);

        _filterBox.Visibility = Visibility.Collapsed;
        SyncWorkspaceTabTheme();

        // 4. Footer bar
        var footerStack = new StackPanel { Spacing = 6 };
        _statusText = new TextBlock
        {
            FontSize = 12, Foreground = _glassBrushes.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        footerStack.Children.Add(_statusText);

        _fixedShadowTargets.Add(_titleText);
        _fixedShadowTargets.Add(_subtitleText);
        _fixedShadowTargets.Add(_statusText);

        var actionGrid = new Grid { ColumnSpacing = 5 };
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _presetsMenu = UiFlyouts.CreateMenu(FlyoutPlacementMode.TopEdgeAlignedLeft);
        _presetsMenu.Opening += (_, _) =>
        {
            PopulatePresetsMenu();
            if (_document is null) return;
            var recipes = new MenuFlyoutSubItem { Text = UiText.Get("自定义滤镜") };
            foreach (var recipe in _store.ListFilterRecipes())
            {
                var item = new MenuFlyoutItem { Text = recipe.Name };
                item.Click += async (_, _) => await SafeRunAsync(() => ApplyFilterRecipeAsync(recipe));
                recipes.Items.Add(item);
            }
            var import = new MenuFlyoutItem { Text = UiText.Get("导入") };
            import.Click += async (_, _) => await SafeRunAsync(OpenImportFilterRecipeDialogAsync);
            recipes.Items.Add(import);
            _presetsMenu.Items.Insert(0, recipes);
        };
        actionGrid.Children.Add(new DropDownButton
        {
            Content = UiText.Get("预设"), Padding = new Thickness(3, 3, 3, 3),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 30, FontSize = 12, CornerRadius = new CornerRadius(6),
            Flyout = _presetsMenu
        });

        var save = new Button
        {
            Content = UiText.Get("保存配方"), FontSize = 12, FontWeight = FontWeights.SemiBold,
            Background = _studioAccentTintBrush, BorderBrush = _studioAccentBorderBrush,
            Padding = new Thickness(8, 5, 8, 5)
        };
        ToolTipService.SetToolTip(save, UiText.Get("保存为自定义滤镜…"));
        save.Click += async (_, _) => await SafeRunAsync(OpenSaveFilterRecipeDialogAsync);
        SetColumn(save, 1);
        actionGrid.Children.Add(save);

        var batch = new Button { Content = UiText.Get("批量应用"), FontSize = 12, Padding = new Thickness(8, 5, 8, 5) };
        ToolTipService.SetToolTip(batch, UiText.Get("批量应用预设与通用设置…"));
        batch.Click += async (_, _) => await SafeRunAsync(OpenApplyToAllDialogAsync);
        SetColumn(batch, 2);
        actionGrid.Children.Add(batch);

        var moreMenu = UiFlyouts.CreateMenu(FlyoutPlacementMode.TopEdgeAlignedRight);
        var share = new MenuFlyoutItem { Text = UiText.Get("分享/导入"), Icon = new FontIcon { Glyph = "\uE72D" } };
        ToolTipService.SetToolTip(share, UiText.Get("复制或粘贴 JSON / Base64 预设（兼容 Wallpaper Engine）"));
        share.Click += async (_, _) => await SafeRunAsync(OpenShareJsonDialogAsync);
        moreMenu.Items.Add(share);
        var reset = new MenuFlyoutItem { Text = UiText.Get("重置属性与氛围特效"), Icon = new FontIcon { Glyph = "\uE7A7" } };
        ToolTipService.SetToolTip(reset, UiText.Get("将当前壁纸属性和桌面氛围特效一起恢复默认值。"));
        reset.Click += async (_, _) => await SafeRunAsync(ResetAllPropertiesAsync);
        moreMenu.Items.Add(reset);
        var syncToWeItem = new MenuFlyoutItem { Text = UiText.Get("写回 WE 并安全重启"), Icon = new FontIcon { Glyph = "\uE895" } };
        ToolTipService.SetToolTip(syncToWeItem, UiText.Get("写入 Wallpaper Engine 的 config.json 并安全重启 WE 生效。"));
        syncToWeItem.Click += async (_, _) => await SafeRunAsync(SyncCurrentToEngineAsync);
        moreMenu.Items.Add(syncToWeItem);

        moreMenu.Items.Add(new MenuFlyoutSeparator());
        var openInWeItem = new MenuFlyoutItem { Text = UiText.Get("在 Wallpaper Engine 中定位此壁纸"), Icon = new FontIcon { Glyph = "\uE8A7" } };
        openInWeItem.Click += async (_, _) => await SafeRunAsync(async () =>
        {
            if (_wallpaper is null) return;
            try { await _wallpaperService.OpenWallpaperConfigurationAsync(_wallpaper); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
            {
                if (!_disposed) SetStatus(ex.Message);
            }
        });
        moreMenu.Items.Add(openInWeItem);

        var moreButton = new Button
        {
            Width = 30, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
            Content = new FontIcon { Glyph = "\uE712", FontSize = 14 }, Flyout = moreMenu
        };
        ToolTipService.SetToolTip(moreButton, UiText.Get("更多操作与 WE 同步"));
        SetColumn(moreButton, 3);
        actionGrid.Children.Add(moreButton);

        footerStack.Children.Add(actionGrid);
        _footerBorder = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = FooterBorderBrush,
            Background = TransparentBrush,
            Padding = new Thickness(12, 8, 12, 10),
            Child = footerStack
        };
        SetRow(_footerBorder, 3);
        Children.Add(_footerBorder);

        RegisterWorkspaceAccelerators();
        RefreshMonitors();
        SyncPreferencesToUi(_store.GetPreferences());
        ApplyStudioV2ThemeBrushes();
        SyncHostSurfaceBackground();
        ThemeService.Active.ThemeChanged += OnPanelThemeChanged;
        SizeChanged += (_, _) =>
        {
            _tourChrome?.UpdateCompactMode(true);
            UpdateHeaderChromeResponsiveness();
        };
        Loaded += (_, _) =>
        {
            if (_disposed) return;
            RefreshReadabilityTextShadows();
            if (_tourHintScheduled) return;
            _tourHintScheduled = true;
            _tourChrome?.UpdateCompactMode(true);
            UpdateHeaderChromeResponsiveness();
            _tourChrome?.ScheduleFirstVisitHintIfUnseen();
        };
    }

    private void OnPanelThemeChanged(object? sender, EventArgs e)
    {
        if (_disposed || _hidden) return;
        if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(() =>
            {
                if (!_disposed && !_hidden)
                {
                    ApplyStudioV2ThemeBrushes();
                    SyncHostSurfaceBackground();
                }
            });
            return;
        }
        ApplyStudioV2ThemeBrushes();
        SyncHostSurfaceBackground();
    }

    public void SetFloatingCollapsed(bool collapsed)
    {
        if (_disposed) return;
        if (collapsed)
        {
            if (_tourController?.IsActive == true)
                _tourController.Skip();
            _tourChrome?.DismissHint(markSeen: false);
            if (_tourChrome is not null)
                _tourChrome.Root.Visibility = Visibility.Collapsed;
        }
        else if (_tourChrome is not null)
        {
            _tourChrome.Root.Visibility = Visibility.Visible;
            _tourChrome.UpdateCompactMode(true);
            UpdateHeaderChromeResponsiveness();
        }
    }

    private void StartConfigStudioTour()
    {
        if (_disposed || _tourController is null) return;
        EndPeek();
        IReadOnlyList<InteractiveTourStep> steps =
        [
            new(
                Id: "filter",
                Title: UiText.Get("快速筛选属性"),
                Body: UiText.Get("输入属性名称，快速定位当前壁纸的配置项。"),
                ResolveTarget: () => _filterBox,
                OnBeforeEnter: () => SelectWorkspace(Workspace.Props),
                PreferredPlacement: TourPlacementSide.Bottom,
                BaseCornerRadius: 6),
            new(
                Id: "framing",
                Title: UiText.Get("直观拖拽构图与满屏适配"),
                Body: UiText.Get("在屏幕画布上拖拽与 Ctrl + 滚轮缩放，或一键满屏居中、避开任务栏。"),
                ResolveTarget: () => (FrameworkElement?)_framingCanvas ?? _tabs[Workspace.Frame],
                PreferredPlacement: TourPlacementSide.Bottom,
                OnBeforeEnter: () => SelectWorkspace(Workspace.Frame),
                BaseCornerRadius: 8),
            new(
                Id: "color-fx",
                Title: UiText.Get("调色、GPU 氛围与预设套用"),
                Body: UiText.Get("调节色温、雾效与胶片颗粒，点选预设或批量套用到多张壁纸。"),
                ResolveTarget: () => _fxTourTarget ?? _tabs[Workspace.Fx],
                PreferredPlacement: TourPlacementSide.Top,
                OnBeforeEnter: () => SelectWorkspace(Workspace.Fx),
                BaseCornerRadius: 8)
        ];
        _tourController.Start(steps);
    }

    public void Dispose()
    {
        if (_disposed) return;
        EndPeek();
        DiscardOrPersistPendingEditsBeforeSwitch();
        _disposed = true;
        ThemeService.Active.ThemeChanged -= OnPanelThemeChanged;
        CleanupFxOnDisposeOrSwitch(clearLivePreview: true);
        DisposeFxCommitTimer();
        _tourController?.Dispose();
        _tourController = null;
        _tourChrome?.Dispose();
        _tourChrome = null;
        DetachWiredScrubSources();
        _workspaceSelector.Clear();
        _panelTextShadow?.Dispose();
        _panelTextShadow = null;
        _fixedShadowTargets.Clear();
        _scrolledShadowTargets.Clear();
        _toggleGrids.Clear();
        ResetStudioV2References();
        if (_debounceTimer is not null)
        {
            _debounceTimer.Stop();
            _debounceTimer.Tick -= OnDebounceTimerTick;
            _debounceTimer = null;
        }
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        try { _disposeCts.Cancel(); }
        catch (ObjectDisposedException) { }
        _thumbLoadGeneration++;
        _thumbImage.Source = null;
        _pages.Clear();
        // Intentionally do NOT dispose _applyGate while an async apply/switch may still hold or await it;
        // SemaphoreSlim allocates no kernel WaitHandle unless AvailableWaitHandle is accessed.
    }

    internal void OnHostWindowHidden()
    {
        if (_disposed) return;
        _hidden = true;
        EndPeek();
        _panelTextShadow?.Clear();
        _debounceTimer?.Stop();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        CleanupFxOnDisposeOrSwitch(clearLivePreview: true);
        _framingCanvas?.ClearPreview();
        _thumbLoadGeneration++;
        _thumbImage.Source = null;
    }

    internal void OnHostWindowShown()
    {
        if (_disposed) return;
        _hidden = false;
        ApplyStudioV2ThemeBrushes();
        SyncHostSurfaceBackground();
        SyncFramingStudioFromValues();
        if (_thumbImage.Source is null)
            LoadThumbnail(_wallpaper?.PreviewPath ?? _document?.PreviewPath);
        UpdateFxPausedNotice();
    }

    internal void NotifyHostMaterialChanged()
    {
        if (_disposed || _hidden) return;
        ApplyStudioV2ThemeBrushes();
        SyncHostSurfaceBackground();
    }

    public void SetHostContext(bool isFloatingMode, Func<Window?> hostWindowProvider)
    {
        _hostWindowProvider = hostWindowProvider;
        SetFloatingChromeAvailable(isFloatingMode);
        _dockToggleIcon.Glyph = isFloatingMode ? "\uE90C" : "\uE8A7";
        string dockTip = isFloatingMode ? UiText.Get("停靠为主窗右侧边栏") : UiText.Get("弹出为独立透明浮窗");
        ToolTipService.SetToolTip(_dockToggleButton, dockTip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_dockToggleButton, dockTip);
    }

    public void SetFloatingChromeAvailable(bool isFloating)
    {
        _isFloatingMode = isFloating;
        if (!isFloating)
            EndPeek();
        UpdateHeaderChromeResponsiveness();
        SyncHostSurfaceBackground();
    }

    public void SetSidebarDockAvailable(bool canDockInSidebar)
    {
        _sidebarDockAvailable = canDockInSidebar;
        UpdateHeaderChromeResponsiveness();
    }

    private void SyncHostSurfaceBackground()
    {
        if (_isFloatingMode)
        {
            PaintSurface(applyPanelBackground: true);
            return;
        }
        PaintSurface(applyPanelBackground: false);
        // When docked inside MainPage's right sidebar, let WallpaperConfigSidebarHost own one continuous
        // theme/glass background from the caption bar (y=0) to bottom so there is no seam at y=44.
        Background = TransparentBrush;
    }

    private void UpdateHeaderChromeResponsiveness()
    {
        var floatingChrome = _isFloatingMode ? Visibility.Visible : Visibility.Collapsed;
        _windowOptionsButton.Visibility = _peekButton.Visibility = floatingChrome;
        _windowOptionsButton.IsEnabled = _peekButton.IsEnabled = _isFloatingMode;
        _collapseButton.Visibility = floatingChrome;
        _collapseButton.IsEnabled = _isFloatingMode;
        bool showDockToggle = !_isFloatingMode || _sidebarDockAvailable;
        _dockToggleButton.Visibility = showDockToggle ? Visibility.Visible : Visibility.Collapsed;
        _dockToggleButton.IsEnabled = showDockToggle;
        if (_thumbImage.Parent is Border thumbnail)
            thumbnail.Visibility = ActualWidth is > 0 and < 390 ? Visibility.Collapsed : Visibility.Visible;
    }

    private Flyout BuildWindowOptionsOverflowFlyout()
    {
        var stack = new StackPanel { Spacing = 10, Width = 224 };

        stack.Children.Add(_surfaceBar);

        var pinRow = new Grid { ColumnSpacing = 8 };
        pinRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pinRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pinRow.Children.Add(new TextBlock
        {
            Text = UiText.Get("窗口置顶"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        });
        SetColumn(_overflowAlwaysOnTopToggle, 1);
        pinRow.Children.Add(_overflowAlwaysOnTopToggle);
        stack.Children.Add(pinRow);

        return UiFlyouts.Decorate(new Flyout { Content = stack });
    }

    public void SyncPreferencesToUi(WallpaperConfigWindowPreferences prefs)
    {
        _suppressEvents = true;
        try
        {
            _surfaceBar.Value = prefs.SurfaceOpacity * 100;
            SyncHostSurfaceBackground();
            _overflowAlwaysOnTopToggle.IsOn = prefs.AlwaysOnTop;
            _followButton.IsChecked = prefs.FollowSelection;
        }
        finally { _suppressEvents = false; }
    }

    public void RefreshMonitors()
    {
        _suppressEvents = true;
        try
        {
            var monitors = _monitorService.GetAllMonitors();
            _monitorCombo.Items.Clear();
            if (monitors.Count == 0)
            {
                _monitorCombo.Items.Add(CreateMonitorComboItem(UiText.Get("主显示器"), 0));
            }
            else
            {
                foreach (var m in monitors)
                {
                    string name = string.IsNullOrWhiteSpace(m.Name)
                        ? UiText.Format($"显示器 {m.Index + 1}")
                        : UiText.Format($"屏幕 {m.Index + 1} · {m.Name}");
                    _monitorCombo.Items.Add(CreateMonitorComboItem(name, m.Index));
                }
                if (monitors.Count > 1)
                    _monitorCombo.Items.Add(CreateMonitorComboItem(UiText.Get("全部显示器"), -1));
            }

            int matchedIndex = -1;
            for (int i = 0; i < _monitorCombo.Items.Count; i++)
            {
                if (_monitorCombo.Items[i] is ComboBoxItem { Tag: int idx } && idx == _targetMonitorIndex)
                {
                    matchedIndex = i;
                    break;
                }
            }
            _monitorCombo.SelectedIndex = matchedIndex >= 0
                ? matchedIndex
                : (_monitorCombo.Items.Count > 0 ? 0 : -1);
            _targetMonitorIndex = SelectedCliMonitorIndex();
            UpdateMonitorComboTooltip();
        }
        finally { _suppressEvents = false; }
    }

    private static ComboBoxItem CreateMonitorComboItem(string label, int index)
    {
        var tb = new TextBlock
        {
            Text = label,
            TextWrapping = TextWrapping.Wrap, FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var item = new ComboBoxItem
        {
            Content = tb,
            Tag = index,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        ToolTipService.SetToolTip(item, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, label);
        return item;
    }

    private void UpdateMonitorComboTooltip()
    {
        string? label = _monitorCombo.SelectedItem switch
        {
            ComboBoxItem { Content: TextBlock tb } => tb.Text,
            ComboBoxItem { Content: string s } => s,
            _ => null
        };
        ToolTipService.SetToolTip(_monitorCombo, string.IsNullOrWhiteSpace(label) ? null : label);
    }

    public async Task LoadWallpaperAsync(WallpaperInfo wallpaper, int? monitorIndex = null)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(wallpaper.ProjectJsonPath) || !File.Exists(wallpaper.ProjectJsonPath))
        {
            SetStatus(UiText.Get("找不到这张壁纸的本地文件，请刷新壁纸库后重试。"));
            return;
        }

        EndPeek();
        // Flush/discard pending debounced edits belonging to the previous wallpaper before switching
        DiscardOrPersistPendingEditsBeforeSwitch();
        CleanupFxOnDisposeOrSwitch(clearLivePreview: true);

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;

        _wallpaper = wallpaper;
        if (monitorIndex is { } requested) SelectMonitorByIndex(requested);

        string? engineExe = _wallpaperService.GetWallpaperEnginePath();
        string? engineDir = string.IsNullOrEmpty(engineExe) ? null : Path.GetDirectoryName(engineExe);
        string? engineConfigPath = _wallpaperService.GetWallpaperEngineConfigPath();
        int effectiveMon = EffectiveMonitorIndex();

        WallpaperConfigDocument doc;
        Dictionary<string, JsonNode?> defaults;
        Dictionary<string, JsonNode?> loadedValues;
        string? activeFile;
        try
        {
            (doc, defaults, loadedValues, activeFile) = await Task.Run(() =>
            {
                var d = WallpaperConfigSchema.Load(wallpaper.ProjectJsonPath, engineDir);
                var defs = d.CreateDefaultValues();
                var vals = _store.LoadEffectiveValues(d, effectiveMon, engineConfigPath);
                string? active = WallpaperConfigStore.ReadActiveWallpaperFile(engineConfigPath, effectiveMon);
                return (d, defs, vals, active);
            }, token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            if (!_disposed) SetStatus(ex.Message);
            return;
        }

        if (token.IsCancellationRequested || _disposed) return;

        // Clear any stale pending delta before swapping the active document
        _debounceTimer?.Stop();
        lock (_pendingDelta)
        {
            _pendingDelta.Clear();
            _pendingDeltaFileKey = null;
        }

        _document = doc;
        _defaultValues = defaults;
        _values = loadedValues;
        _isLoadedWallpaperActiveOnTarget = !string.IsNullOrWhiteSpace(activeFile)
            && string.Equals(activeFile, doc.WallpaperFileKey, StringComparison.OrdinalIgnoreCase);

        _titleText.Text = wallpaper.DisplayName;
        ToolTipService.SetToolTip(_titleText, string.IsNullOrWhiteSpace(doc.WorkshopId)
            ? wallpaper.DisplayName
            : $"{wallpaper.DisplayName} (ID: {doc.WorkshopId})");
        _subtitleText.Text = FormatTypeBadge(doc.WallpaperType);
        UpdateSubtitleStatus();
        if (!_hidden) LoadThumbnail(wallpaper.PreviewPath ?? doc.PreviewPath);
        PrepareStudioV2StateForLoadedWallpaper(wallpaper, doc, effectiveMon);

        BuildPropertyControls();
        if (_hidden) _framingCanvas?.ClearPreview();
        ApplyFilterAndConditions(fullPass: true);
        SetStatus("");
        WallpaperLoaded?.Invoke(wallpaper.DisplayName, wallpaper.PreviewPath ?? doc.PreviewPath ?? "");
    }

    private void DiscardOrPersistPendingEditsBeforeSwitch()
    {
        _debounceTimer?.Stop();
        bool hadPending;
        lock (_pendingDelta)
        {
            hadPending = _pendingDelta.Count > 0;
            _pendingDelta.Clear();
            _pendingDeltaFileKey = null;
        }
        if (hadPending && _document is not null)
        {
            string prevKey = _document.WallpaperFileKey;
            int prevMon = EffectiveMonitorIndex();
            var prevValues = ClonePropertyMap(_values);
            var prevDefaults = ClonePropertyMap(_defaultValues);
            string? engineCfg = _wallpaperService.GetWallpaperEngineConfigPath();
            _ = Task.Run(() => _store.RememberValues(prevKey, prevMon, prevValues, prevDefaults, engineCfg));
        }
    }

    private void UpdateSubtitleStatus()
    {
        if (_document is null)
        {
            _subtitleText.Text = "";
            ToolTipService.SetToolTip(_subtitleText, null);
            _applyDraftButton.Visibility = Visibility.Collapsed;
            return;
        }
        string typeName = FormatTypeBadge(_document.WallpaperType);
        ToolTipService.SetToolTip(_applyNowButton, _isLoadedWallpaperActiveOnTarget
            ? UiText.Get("重新载入当前壁纸及设置") : UiText.Get("将此壁纸应用到所选屏幕"));
        if (_isLoadedWallpaperActiveOnTarget)
        {
            _subtitleText.Text = UiText.Format($"{typeName} · 当前桌面");
            ToolTipService.SetToolTip(_subtitleText, null);
            _applyDraftButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            _subtitleText.Text = UiText.Format($"{typeName} · 草稿");
            ToolTipService.SetToolTip(_subtitleText, UiText.Get("当前正在编辑草稿，不会切换桌面壁纸"));
            _applyDraftButton.Visibility = Visibility.Visible;
        }
    }

    private void LoadThumbnail(string? path)
    {
        int generation = ++_thumbLoadGeneration;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { _thumbImage.Source = null; return; }
        if (path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            _ = LoadGifThumbnailFirstFrameAsync(path, generation, _disposeCts.Token);
            return;
        }
        try
        {
            _thumbImage.Source = new BitmapImage
            {
                DecodePixelWidth = 80,
                DecodePixelType = DecodePixelType.Physical,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                UriSource = new Uri(path)
            };
        }
        catch (Exception ex) when (ex is UriFormatException or IOException or ArgumentException) { _thumbImage.Source = null; }
    }

    private async Task LoadGifThumbnailFirstFrameAsync(string path, int generation, CancellationToken token)
    {
        try
        {
            const ulong maxGifBytes = 32UL * 1024 * 1024;
            var fi = new FileInfo(path);
            if (!fi.Exists || !NativeImageStreamGuard.IsReadableSize((ulong)fi.Length, maxGifBytes)) return;
            using var ras = await ThemeArtwork.OpenNativeReadStreamAsync(path, token);
            if (token.IsCancellationRequested || _disposed || _hidden || generation != _thumbLoadGeneration) return;
            if (!NativeImageStreamGuard.IsReadableSize(ras.Size, maxGifBytes)) return;
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, ras);
            if (token.IsCancellationRequested || _disposed || _hidden || generation != _thumbLoadGeneration) return;
            if (decoder.FrameCount == 0 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return;

            uint scaledW = Math.Max(1u, Math.Min(80u, decoder.PixelWidth));
            uint scaledH = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * ((double)scaledW / decoder.PixelWidth)));
            var frame = await decoder.GetFrameAsync(0);
            if (token.IsCancellationRequested || _disposed || _hidden || generation != _thumbLoadGeneration) return;
            var pixels = await frame.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform { ScaledWidth = scaledW, ScaledHeight = scaledH, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);
            byte[] bgra = pixels.DetachPixelData();
            if (token.IsCancellationRequested || _disposed || _hidden || generation != _thumbLoadGeneration) return;

            var wb = new WriteableBitmap((int)scaledW, (int)scaledH);
            using (var stream = wb.PixelBuffer.AsStream())
                await stream.WriteAsync(bgra, 0, bgra.Length, token);
            wb.Invalidate();
            if (!token.IsCancellationRequested && !_disposed && !_hidden && generation == _thumbLoadGeneration)
                _thumbImage.Source = wb;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or COMException or ArgumentException or NotSupportedException)
        {
            if (!_disposed && generation == _thumbLoadGeneration) _thumbImage.Source = null;
        }
    }

    private void OnPropertyEdited(WallpaperPropertyDefinition def, JsonNode? newValue, bool immediate)
    {
        if (_document is null || _disposed) return;
        _values[def.Key] = newValue?.DeepClone();
        lock (_pendingDelta)
        {
            if (_pendingDeltaFileKey is not null
                && !string.Equals(_pendingDeltaFileKey, _document.WallpaperFileKey, StringComparison.OrdinalIgnoreCase))
            {
                _pendingDelta.Clear();
            }
            _pendingDeltaFileKey = _document.WallpaperFileKey;
            _pendingDelta[def.Key] = newValue?.DeepClone();
        }

        if (_bindingByKey.TryGetValue(def.Key, out var binding) && binding.ResetButton is { } resetBtn)
            UpdateResetButtonVisibility(resetBtn, def, newValue);

        NotifyStudioV2PropertyEdited(def.Key, newValue);
        ApplyFilterAndConditions(fullPass: false);

        if (immediate)
        {
            _debounceTimer?.Stop();
            _ = SafeRunAsync(FlushPendingDeltaAsync);
        }
        else
        {
            ScheduleDebouncedFlush();
        }
    }

    private void ScheduleDebouncedFlush()
    {
        if (_debounceTimer is null)
        {
            _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
            _debounceTimer.Tick += OnDebounceTimerTick;
        }
        // Throttle during capture. Restarting on every pointer event would starve live preview.
        if (_nativeScrub && _debounceTimer.IsEnabled) return;
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void OnDebounceTimerTick(object? sender, object e)
    {
        _debounceTimer?.Stop();
        if (_disposed) return;
        _ = SafeRunAsync(_nativeScrub ? PreviewPendingDeltaAsync : FlushPendingDeltaAsync);
    }

    private async Task PreviewPendingDeltaAsync()
    {
        // Keep the complete delta for a final commit. Skip intermediate frames while WE is busy.
        if (!_isLoadedWallpaperActiveOnTarget || _document is null || _disposed || !_applyGate.Wait(0)) return;
        try
        {
            string payload;
            lock (_pendingDelta)
            {
                if (_pendingDelta.Count == 0 || (_pendingDeltaFileKey is not null &&
                    !StringComparer.OrdinalIgnoreCase.Equals(_pendingDeltaFileKey, _document.WallpaperFileKey))) return;
                payload = WallpaperPropertySerializer.BuildCliPropertiesJson(_pendingDelta);
            }
            await _wallpaperService.ApplyWallpaperPropertiesAsync(payload, SelectedCliMonitorIndex(), _disposeCts.Token);
        }
        finally { _applyGate.Release(); }
    }

    private async Task FlushPendingDeltaAsync()
    {
        if (_document is null || _wallpaper is null || _disposed) return;

        string expectedKey = _document.WallpaperFileKey;
        int cliMonitor = SelectedCliMonitorIndex();
        int effMon = EffectiveMonitorIndex();

        Dictionary<string, JsonNode?> delta;
        lock (_pendingDelta)
        {
            if (_pendingDelta.Count == 0) return;
            if (_pendingDeltaFileKey is not null
                && !string.Equals(_pendingDeltaFileKey, expectedKey, StringComparison.OrdinalIgnoreCase))
            {
                _pendingDelta.Clear();
                _pendingDeltaFileKey = null;
                return;
            }
            delta = new Dictionary<string, JsonNode?>(_pendingDelta, StringComparer.OrdinalIgnoreCase);
            _pendingDelta.Clear();
            _pendingDeltaFileKey = null;
        }

        // Persist diff-only state on debounced flush (off the 60fps slider drag hot path)
        var valuesSnap = ClonePropertyMap(_values);
        var defaultsSnap = ClonePropertyMap(_defaultValues);
        string? engineCfg = _wallpaperService.GetWallpaperEngineConfigPath();
        _ = Task.Run(() => _store.RememberValues(expectedKey, effMon, valuesSnap, defaultsSnap, engineCfg));

        bool acquired = false;
        try
        {
            await _applyGate.WaitAsync(_disposeCts.Token);
            acquired = true;
            if (_disposed || _document is null
                || !string.Equals(_document.WallpaperFileKey, expectedKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!_isLoadedWallpaperActiveOnTarget)
            {
                // Non-active wallpaper safety: persist edits without unexpectedly switching the live desktop wallpaper.
                SetStatus(UiText.Get("草稿已保存。点击“应用到桌面”查看效果。"));
                return;
            }

            string payload = WallpaperPropertySerializer.BuildCliPropertiesJson(delta);
            bool ok = await _wallpaperService.ApplyWallpaperPropertiesAsync(payload, cliMonitor);
            if (_disposed || _document is null
                || !string.Equals(_document.WallpaperFileKey, expectedKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            SetStatus(ok ? UiText.Get("已应用到桌面") : UiText.Get("应用失败，请确认 Wallpaper Engine 正在运行"));
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (acquired)
            {
                try { _applyGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task ApplyWallpaperToTargetMonitorAsync(bool forceSwitch)
    {
        if (_document is null || _disposed) return;
        string expectedKey = _document.WallpaperFileKey;
        string expectedProjectPath = _document.ProjectJsonPath;
        int cliMonitor = SelectedCliMonitorIndex();
        string fullPayload = WallpaperPropertySerializer.BuildCliPropertiesJson(ClonePropertyMap(_values));

        bool acquired = false;
        try
        {
            await _applyGate.WaitAsync(_disposeCts.Token);
            acquired = true;
            if (_disposed || _document is null
                || !string.Equals(_document.WallpaperFileKey, expectedKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            bool ok = forceSwitch
                ? await _wallpaperService.SwitchWallpaperAsync(expectedProjectPath, cliMonitor, fullPayload)
                : await _wallpaperService.ApplyWallpaperPropertiesAsync(fullPayload, cliMonitor);
            if (_disposed || _document is null
                || !string.Equals(_document.WallpaperFileKey, expectedKey, StringComparison.OrdinalIgnoreCase)
                || SelectedCliMonitorIndex() != cliMonitor)
            {
                return;
            }
            if (ok)
            {
                _isLoadedWallpaperActiveOnTarget = true;
                UpdateSubtitleStatus();
                SetStatus(UiText.Get("已应用壁纸与全部设置"));
            }
            else
            {
                SetStatus(UiText.Get("未能连接 Wallpaper Engine，请先启动 Wallpaper Engine"));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (acquired)
            {
                try { _applyGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void ApplyFilterAndConditions(bool fullPass)
    {
        string filter = _filterBox.Text?.Trim() ?? "";
        bool hasFilter = filter.Length > 0;
        // Do not shift a captured track when a dependent property changes visibility.
        if (_nativeScrub && !fullPass) return;
        var targets = fullPass || hasFilter ? _bindings : _conditionalBindings;

        foreach (var b in targets)
        {
            bool condOk = WallpaperConditionEvaluator.Evaluate(b.Definition.Condition, _values);
            bool filterOk = !hasFilter
                || b.Definition.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || b.Definition.Key.Contains(filter, StringComparison.OrdinalIgnoreCase);
            b.Container.Visibility = condOk && filterOk ? Visibility.Visible : Visibility.Collapsed;
        }
        for (int i = 0; i < _toggleGrids.Count; i++)
            _toggleGrids[i].SyncVisibilityFromChildren();
        UpdateWorkspaceActiveDots();
        if (fullPass || hasFilter) ShowWorkspacePages();
    }

    private async void MonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            UpdateMonitorComboTooltip();
            if (_suppressEvents || _disposed) return;
            _targetMonitorIndex = SelectedCliMonitorIndex();
            if (_wallpaper is not null) await LoadWallpaperAsync(_wallpaper);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"MonitorCombo_SelectionChanged error: {ex.Message}");
        }
    }

    private async Task<ContentDialogResult?> TryShowDialogAsync(ContentDialog dialog)
    {
        if (_disposed || _isDialogOpen || XamlRoot is null) return null;
        _isDialogOpen = true;
        try
        {
            return await dialog.ShowAsync();
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private async Task SafeRunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"WallpaperConfigPanel async error: {ex.Message}");
            if (!_disposed) SetStatus(ex.Message);
        }
    }

    private static Dictionary<string, JsonNode?> ClonePropertyMap(IReadOnlyDictionary<string, JsonNode?> source)
    {
        var copy = new Dictionary<string, JsonNode?>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in source)
            copy[k] = v?.DeepClone();
        return copy;
    }

    private void SelectMonitorByIndex(int monitorIndex)
    {
        _suppressEvents = true;
        try
        {
            for (int i = 0; i < _monitorCombo.Items.Count; i++)
            {
                if (_monitorCombo.Items[i] is ComboBoxItem { Tag: int idx } && idx == monitorIndex)
                {
                    _monitorCombo.SelectedIndex = i;
                    _targetMonitorIndex = idx;
                    UpdateMonitorComboTooltip();
                    return;
                }
            }
        }
        finally { _suppressEvents = false; }
    }

    private int SelectedCliMonitorIndex() =>
        _monitorCombo.SelectedItem is ComboBoxItem { Tag: int idx } ? idx : 0;

    private int EffectiveMonitorIndex()
    {
        int cli = SelectedCliMonitorIndex();
        return cli < 0 ? 0 : cli;
    }

    private void SetStatus(string message)
    {
        _statusText.Text = message;
        _statusText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private Button MakeHeaderIconButton(string glyph, string tooltip)
    {
        var btn = new Button
        {
            Width = 28, Height = 28, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6), Background = TransparentBrush,
            BorderThickness = new Thickness(0), Content = new FontIcon { Glyph = glyph, FontSize = 13 }
        };
        ToolTipService.SetToolTip(btn, tooltip);
        return btn;
    }

    private static Style? TryGetAppStyle(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Style : null;

    private static ToggleButton MakeHeaderToggleButton(string glyph, string tooltip)
    {
        var btn = new ToggleButton
        {
            Style = TryGetAppStyle("GlassGhostToggleStyle"),
            Width = 28, Height = 28, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = glyph, FontSize = 13 }
        };
        ToolTipService.SetToolTip(btn, tooltip);
        return btn;
    }

    private static Button MakeCompactButton(string glyph, string tooltip)
    {
        var btn = new Button
        {
            Width = 30, Height = 30, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6), Content = new FontIcon { Glyph = glyph, FontSize = 13 }
        };
        ToolTipService.SetToolTip(btn, tooltip);
        return btn;
    }

    private static string FormatTypeBadge(string type) => type.ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景壁纸"),
        "video" => UiText.Get("视频壁纸"),
        "web" => UiText.Get("网页壁纸"),
        "application" => UiText.Get("应用壁纸"),
        _ => type
    };
}
