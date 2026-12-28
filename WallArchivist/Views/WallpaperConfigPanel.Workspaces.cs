using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    private const int MaxShadowTargets = 16;

    private enum Workspace { Frame = 0, Color = 1, Fx = 2, Props = 3 }

    private readonly GlassControlBrushes _glassBrushes = new();
    private SecondaryGlassSurfacePalette _panelPalette;
    private TextShadowHelper? _panelTextShadow;
    private LinearGradientBrush? _headerScrim;
    private LinearGradientBrush? _footerScrim;
    private LinearGradientBrush? _scrollBottomFadeBrush;
    private Border? _headerScrimLayer;
    private Border? _scrollBottomFadeLayer;
    private Border? _footerBorder;
    private readonly List<TextBlock> _fixedShadowTargets = [];
    private readonly List<TextBlock> _scrolledShadowTargets = [];

    private readonly Dictionary<Workspace, ToggleButton> _tabs = [];
    private readonly Dictionary<Workspace, Border> _tabActiveDots = [];
    private readonly Dictionary<Workspace, FrameworkElement> _pages = [];
    private readonly StudioWorkspaceSelector _workspaceSelector = new();
    private readonly double[] _tabScrollOffsets = new double[4];
    private int _tabWheelAccum;

    private readonly ScrollViewer _studioScroll = new();
    private readonly SolidColorBrush _surface = new();
    private readonly ToggleButton _peekButton;
    private readonly StudioScrubberBar _surfaceBar;
    private Workspace _workspace = Workspace.Frame;
    private FrameworkElement? _recipeShelf;
    private FrameworkElement? _fxTourTarget;
    private IScrubSource? _dragSource;
    private readonly List<(IScrubSource Source, Action<FrameworkElement, bool> Handler)> _wiredScrubSources = [];
    private readonly List<ToggleTileGrid> _toggleGrids = [];
    private bool _hidden;
    private bool _nativeScrub;

    internal event Action<FrameworkElement?>? PeekChanged;

    private void PaintSurface(bool applyPanelBackground = true)
    {
        var theme = ThemeService.Active;
        var sig = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, _hostWindowProvider?.Invoke());
        int localSurface = (int)Math.Clamp(Math.Round(_surfaceBar.Value), 0, 100);
        var local = sig with
        {
            Material = sig.Material with
            {
                Surface = localSurface,
                Translucent = !theme.IsHighContrast && sig.Material.Translucent
            }
        };
        var palette = SecondaryGlassSurfacePalette.Compute(local);
        _panelPalette = palette;

        _surface.Color = WindowMaterialHelper.ToWinUiColor(palette.Panel);
        if (applyPanelBackground)
            Background = _surface;

        var accent = ResolveAccentColor(theme);
        _glassBrushes.Update(
            palette,
            accent,
            theme.IsHighContrast,
            ThemeService.Brush("BackgroundBrush").Color,
            ThemeService.Brush("TextPrimaryBrush").Color,
            ThemeService.Brush("PrimaryBrush").Color);

        _colorTintPad?.SyncTheme(palette, theme.IsHighContrast);

        bool useScrim = _isFloatingMode && palette.IsTranslucent && !theme.IsHighContrast;
        if (_headerScrimLayer is not null)
        {
            _headerScrimLayer.Background = useScrim
                ? WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _headerScrim, palette, bottomToTop: false) ?? TransparentBrush
                : TransparentBrush;
        }
        if (_footerBorder is not null)
        {
            _footerBorder.Background = useScrim
                ? WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _footerScrim, palette, bottomToTop: true) ?? TransparentBrush
                : TransparentBrush;
        }
        if (_scrollBottomFadeLayer is not null)
        {
            if (theme.IsHighContrast)
            {
                _scrollBottomFadeLayer.Visibility = Visibility.Collapsed;
            }
            else
            {
                _scrollBottomFadeLayer.Visibility = Visibility.Visible;
                UpdateScrollBottomFadeBrush(palette);
                _scrollBottomFadeLayer.Background = _scrollBottomFadeBrush;
            }
        }

        RefreshReadabilityTextShadows(theme);
    }

    private void UpdateScrollBottomFadeBrush(SecondaryGlassSurfacePalette palette)
    {
        var baseCol = palette.Panel;
        byte bottomA = palette.IsTranslucent ? (palette.IsLight ? (byte)175 : (byte)165) : (byte)230;
        var topColor = Color.FromArgb(0, baseCol.R, baseCol.G, baseCol.B);
        var botColor = Color.FromArgb(bottomA, baseCol.R, baseCol.G, baseCol.B);
        if (_scrollBottomFadeBrush is null || _scrollBottomFadeBrush.GradientStops.Count != 2)
        {
            _scrollBottomFadeBrush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            _scrollBottomFadeBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = topColor });
            _scrollBottomFadeBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = botColor });
            return;
        }
        if (_scrollBottomFadeBrush.GradientStops[0].Color != topColor)
            _scrollBottomFadeBrush.GradientStops[0].Color = topColor;
        if (_scrollBottomFadeBrush.GradientStops[1].Color != botColor)
            _scrollBottomFadeBrush.GradientStops[1].Color = botColor;
    }

    private static Color ResolveAccentColor(ThemeService theme)
    {
        var accent = theme.AccentColor;
        if (accent.A == 0 && ThemeService.Brush("PrimaryBrush") is SolidColorBrush primaryBrush && primaryBrush.Color.A > 0)
            accent = primaryBrush.Color;
        if (accent.A == 0)
            accent = ThemeService.Brush("TextPrimaryBrush").Color;
        return accent;
    }

    private void RefreshReadabilityTextShadows(ThemeService? theme = null)
    {
        if (_disposed || _hidden || XamlRoot is null) return;
        theme ??= ThemeService.Active;
        var decision = WindowMaterialHelper.ComputeSecondaryReadability(theme, _panelPalette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _panelTextShadow,
            this,
            "StudioTextShadowHost",
            decision,
            _fixedShadowTargets,
            _studioScroll,
            _scrolledShadowTargets,
            insertIndex: 0);
    }

    private void RegisterScrolledShadowTarget(TextBlock target)
    {
        if (_fixedShadowTargets.Count + _scrolledShadowTargets.Count >= MaxShadowTargets)
            return;
        _scrolledShadowTargets.Add(target);
    }

    private Border BuildWorkspaceTabs()
    {
        var strip = new Grid { ColumnSpacing = 2 };
        void Tab(Workspace page, string name, int shortcutNumber)
        {
            strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var labelText = new TextBlock
            {
                Text = name,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var dot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = _glassBrushes.Accent,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 6, 0),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            var contentGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            contentGrid.Children.Add(labelText);
            contentGrid.Children.Add(dot);

            var button = new ToggleButton
            {
                Content = contentGrid,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                MinHeight = 0,
                BorderThickness = new Thickness(1),
                Background = TransparentBrush,
                BorderBrush = TransparentBrush
            };
            ToolTipService.SetToolTip(button, UiText.Format($"{name}  Alt+{shortcutNumber}"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
            button.Click += (_, _) => SelectWorkspace(page, isManual: true);
            SetColumn(button, _tabs.Count);
            strip.Children.Add(button);
            _tabs.Add(page, button);
            _tabActiveDots.Add(page, dot);
        }

        Tab(Workspace.Frame, UiText.Get("构图"), 1);
        Tab(Workspace.Color, UiText.Get("调色"), 2);
        Tab(Workspace.Fx, UiText.Get("氛围"), 3);
        Tab(Workspace.Props, UiText.Get("属性"), 4);

        var track = new Border
        {
            Height = 32,
            Background = _glassBrushes.Card,
            BorderBrush = _glassBrushes.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            Margin = new Thickness(0, 2, 0, 0),
            Child = strip
        };
        track.PointerWheelChanged += (_, e) =>
        {
            int delta = e.GetCurrentPoint(track).Properties.MouseWheelDelta;
            int next = StudioWorkspaceSelector.StepTabByWheel(ref _tabWheelAccum, delta, (int)_workspace, 4);
            if (next != (int)_workspace)
                SelectWorkspace((Workspace)next, isManual: true);
            e.Handled = true;
        };
        return track;
    }

    private void RegisterWorkspaceAccelerators()
    {
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        void AddAccel(VirtualKey key, VirtualKeyModifiers modifiers, Action handler)
        {
            var acc = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            acc.Invoked += (_, args) =>
            {
                if (_disposed || _hidden) return;
                handler();
                args.Handled = true;
            };
            KeyboardAccelerators.Add(acc);
        }

        AddAccel(VirtualKey.Number1, VirtualKeyModifiers.Menu, () => SelectWorkspace(Workspace.Frame, isManual: true));
        AddAccel(VirtualKey.Number2, VirtualKeyModifiers.Menu, () => SelectWorkspace(Workspace.Color, isManual: true));
        AddAccel(VirtualKey.Number3, VirtualKeyModifiers.Menu, () => SelectWorkspace(Workspace.Fx, isManual: true));
        AddAccel(VirtualKey.Number4, VirtualKeyModifiers.Menu, () => SelectWorkspace(Workspace.Props, isManual: true));
        AddAccel(VirtualKey.Tab, VirtualKeyModifiers.Control, () =>
            SelectWorkspace((Workspace)(((int)_workspace + 1) % 4), isManual: true));
        AddAccel(VirtualKey.Tab, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () =>
            SelectWorkspace((Workspace)(((int)_workspace + 3) % 4), isManual: true));
        AddAccel(VirtualKey.F, VirtualKeyModifiers.Control, () =>
        {
            if (_workspace != Workspace.Props)
                SelectWorkspace(Workspace.Props, isManual: true);
            _filterBox.Focus(FocusState.Keyboard);
            _filterBox.SelectAll();
        });
    }

    private void SyncWorkspaceTabTheme()
    {
        foreach (var (key, button) in _tabs)
        {
            bool active = key == _workspace;
            button.IsChecked = active;
            button.Background = active ? _glassBrushes.CardOn : TransparentBrush;
            button.BorderBrush = active ? _glassBrushes.BorderHover : TransparentBrush;
            button.Foreground = active ? _glassBrushes.TextPrimary : _glassBrushes.TextSecondary;
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void UpdateWorkspaceActiveDots()
    {
        var dots = StudioWorkspaceDots.Compute(_document?.Properties, _values, _defaultValues, _fxProfile);
        foreach (var (key, dot) in _tabActiveDots)
            dot.Visibility = dots.ForTab((StudioWorkspaceTab)(int)key) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddPage(Workspace page, FrameworkElement element)
    {
        _pages.Add(page, element);
        _sectionsHost.Children.Add(element);
    }

    private void SelectWorkspace(Workspace page, bool isManual = false, bool resetScroll = false)
    {
        if (!resetScroll && page != _workspace)
            _tabScrollOffsets[(int)_workspace] = _studioScroll.VerticalOffset;

        _workspace = page;
        if (isManual && _document is not null)
            _workspaceSelector.RecordManualSelection(_document.WallpaperFileKey, (StudioWorkspaceTab)(int)page);

        if (page != Workspace.Props && _filterBox.Text.Length > 0) _filterBox.Text = "";
        _filterBox.Visibility = page == Workspace.Props ? Visibility.Visible : Visibility.Collapsed;
        SyncWorkspaceTabTheme();
        ShowWorkspacePages();

        double targetOffset = resetScroll ? 0.0 : _tabScrollOffsets[(int)page];
        _studioScroll.ChangeView(null, targetOffset, null, true);
        if (targetOffset > 0.5 && DispatcherQueue is { } dq)
        {
            var capturedPage = page;
            dq.TryEnqueue(() =>
            {
                if (!_disposed && !_hidden && _workspace == capturedPage)
                    _studioScroll.ChangeView(null, _tabScrollOffsets[(int)capturedPage], null, true);
            });
        }
    }

    private void ShowWorkspacePages()
    {
        bool search = _workspace == Workspace.Props && !string.IsNullOrWhiteSpace(_filterBox.Text);
        static bool HasResults(StackPanel section) =>
            section.Children.Skip(1).Any(control => control.Visibility == Visibility.Visible);

        foreach (var (key, element) in _pages)
        {
            bool visible = key == _workspace;
            if (key == Workspace.Props && element is StackPanel props)
            {
                foreach (var section in props.Children.OfType<StackPanel>())
                    section.Visibility = !search || HasResults(section) ? Visibility.Visible : Visibility.Collapsed;
            }
            else if (search && key != Workspace.Fx && element is StackPanel section)
            {
                visible = HasResults(section);
            }
            else if (search && key == Workspace.Frame && element is Expander exp && exp.Content is StackPanel rawSection)
            {
                visible = HasResults(rawSection);
                if (visible) exp.IsExpanded = true;
            }
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_framingStudioRoot is not null)
            _framingStudioRoot.Visibility = _workspace == Workspace.Frame ? Visibility.Visible : Visibility.Collapsed;
        if (_colorStudioRoot is not null)
            _colorStudioRoot.Visibility = _workspace == Workspace.Color ? Visibility.Visible : Visibility.Collapsed;
        if (_recipeShelf is not null)
            _recipeShelf.Visibility = _workspace is Workspace.Color or Workspace.Fx ? Visibility.Visible : Visibility.Collapsed;
    }

    private void WireScrubSource(IScrubSource source, bool fx)
    {
        Action<FrameworkElement, bool> handler = (activeElement, started) =>
        {
            if (started)
            {
                if (!ReferenceEquals(_dragSource, source))
                    _dragSource?.Cancel();
                _dragSource = source;
                _nativeScrub = !fx;
                if (_isFloatingMode && !IsTourActive && (fx ? !App.Current.IsDesktopFxPaused : _isLoadedWallpaperActiveOnTarget))
                    PeekChanged?.Invoke(activeElement);
            }
            else if (ReferenceEquals(_dragSource, source))
            {
                _dragSource = null;
                _nativeScrub = false;
                _peekButton.IsChecked = false;
                PeekChanged?.Invoke(null);
                if (fx) UpdateFxChromeState();
                else
                {
                    ApplyFilterAndConditions(fullPass: false);
                    _debounceTimer?.Stop();
                    _ = SafeRunAsync(FlushPendingDeltaAsync);
                }
            }
        };
        source.Scrubbing += handler;
        _wiredScrubSources.Add((source, handler));
    }

    private void DetachWiredScrubSources()
    {
        for (int i = 0; i < _wiredScrubSources.Count; i++)
        {
            var (source, handler) = _wiredScrubSources[i];
            source.Scrubbing -= handler;
        }
        _wiredScrubSources.Clear();
    }

    private StudioScrubberBar MakeScrubber(string label, double min, double max, double step, double reset,
        Func<double, string> format, StudioRamp ramp = StudioRamp.Fill, string? hint = null, bool fx = false)
    {
        var bar = new StudioScrubberBar(label, min, max, step, reset, format, ramp, hint, _glassBrushes);
        WireScrubSource(bar, fx);
        return bar;
    }

    internal void EndPeek()
    {
        _dragSource?.Cancel();
        _dragSource = null;
        _nativeScrub = false;
        _peekButton.IsChecked = false;
        PeekChanged?.Invoke(null);
    }

    private static Brush MoodSwatch(string hex)
    {
        Color c = ParseHexColor(hex);
        int rgb = c.R << 16 | c.G << 8 | c.B;
        return StudioScrubberBar.Gradient((rgb >> 2) & 0x3f3f3f, rgb, 0x808080 | ((rgb >> 1) & 0x7f7f7f));
    }
}
