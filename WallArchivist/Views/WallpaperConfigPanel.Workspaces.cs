using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    private enum Workspace { Frame, Color, Fx, Props }
    private readonly Dictionary<Workspace, ToggleButton> _tabs = [];
    private readonly Dictionary<Workspace, FrameworkElement> _pages = [];
    private readonly ScrollViewer _studioScroll = new();
    private readonly SolidColorBrush _surface = new();
    private readonly ToggleButton _peekButton;
    private readonly StudioScrubberBar _surfaceBar;
    private Workspace _workspace;
    private FrameworkElement? _recipeShelf;
    private FrameworkElement? _fxTourTarget;
    private StudioScrubberBar? _dragBar;
    private bool _hidden;
    private bool _nativeScrub;

    internal event Action<FrameworkElement?>? PeekChanged;

    private void PaintSurface()
    {
        var theme = ThemeService.Active;
        var hostWin = _hostWindowProvider?.Invoke();
        var sig = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, hostWin);
        var palette = WindowMaterialHelper.ComputeSurfacePalette(sig);

        if (!palette.IsTranslucent || theme.IsHighContrast)
        {
            _surface.Color = WindowMaterialHelper.ToWinUiColor(palette.Panel);
            Background = _surface;
            return;
        }

        double sliderPct = Math.Clamp(_surfaceBar.Value, 55, 100);
        double sliderT = (sliderPct - 55.0) / 45.0;

        if (palette.IsLight)
        {
            // Light frosted glass: keep clean white-mist readability across 55%..100%
            byte alpha = (byte)Math.Clamp((int)Math.Round(168 + 87 * sliderT), 168, 255);
            _surface.Color = Color.FromArgb(alpha, 246, 248, 252);
        }
        else if (sig.Material.LiveGlassAttached)
        {
            // Dark live liquid glass: harmonize with SecondaryGlassSurfacePalette's deep obsidian tint
            // while honoring _surfaceBar (55%..100%) so controls and sliders stay razor-sharp over bright wallpapers.
            byte alpha = (byte)Math.Clamp((int)Math.Round(132 + 123 * sliderT), 132, 255);
            _surface.Color = Color.FromArgb(alpha, 10, 14, 22);
        }
        else
        {
            // Dark Acrylic / Blur / Mica translucent fallback
            byte alpha = (byte)Math.Clamp((int)Math.Round(255 * sliderPct / 100.0), 140, 255);
            _surface.Color = Color.FromArgb(alpha, 18, 23, 33);
        }
        Background = _surface;
    }

    private Border BuildWorkspaceTabs()
    {
        var strip = new Grid { ColumnSpacing = 2 };
        void Tab(Workspace page, string name)
        {
            strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var button = new ToggleButton
            {
                Content = name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(2, 0, 2, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 28,
                Height = 28,
                BorderThickness = new Thickness(1),
                Background = TransparentBrush,
                BorderBrush = TransparentBrush
            };
            button.Click += (_, _) => SelectWorkspace(page);
            SetColumn(button, _tabs.Count);
            strip.Children.Add(button);
            _tabs.Add(page, button);
        }
        Tab(Workspace.Frame, UiText.Get("构图"));
        Tab(Workspace.Color, UiText.Get("调色"));
        Tab(Workspace.Fx, UiText.Get("氛围"));
        Tab(Workspace.Props, UiText.Get("属性"));

        return new Border
        {
            Background = _studioSegmentTrackBgBrush,
            BorderBrush = _studioSegmentBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            Margin = new Thickness(0, 2, 0, 0),
            Child = strip
        };
    }

    private void SyncWorkspaceTabTheme()
    {
        var activeFg = ThemeService.Brush("TextPrimaryBrush");
        foreach (var (key, button) in _tabs)
        {
            bool active = key == _workspace;
            button.IsChecked = active;
            button.Background = active ? _studioSegmentActiveBgBrush : TransparentBrush;
            button.BorderBrush = active ? _studioAccentBorderBrush : TransparentBrush;
            button.Foreground = active ? activeFg : _studioMutedFgBrush;
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void AddPage(Workspace page, FrameworkElement element)
    {
        _pages.Add(page, element);
        _sectionsHost.Children.Add(element);
    }

    private void SelectWorkspace(Workspace page)
    {
        _workspace = page;
        if (page != Workspace.Props && _filterBox.Text.Length > 0) _filterBox.Text = "";
        _filterBox.Visibility = page == Workspace.Props ? Visibility.Visible : Visibility.Collapsed;
        SyncWorkspaceTabTheme();
        ShowWorkspacePages();
        _studioScroll.ChangeView(null, 0, null, true);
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
                visible = HasResults(section);
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_framingStudioRoot is not null)
            _framingStudioRoot.Visibility = _workspace == Workspace.Frame ? Visibility.Visible : Visibility.Collapsed;
        if (_colorStudioRoot is not null)
            _colorStudioRoot.Visibility = _workspace == Workspace.Color ? Visibility.Visible : Visibility.Collapsed;
        if (_recipeShelf is not null)
            _recipeShelf.Visibility = _workspace is Workspace.Color or Workspace.Fx ? Visibility.Visible : Visibility.Collapsed;
    }

    private StudioScrubberBar MakeScrubber(string label, double min, double max, double step, double reset,
        Func<double, string> format, StudioRamp ramp = StudioRamp.Fill, string? hint = null, bool fx = false)
    {
        var bar = new StudioScrubberBar(label, min, max, step, reset, format, ramp, hint);
        bar.Scrubbing += (active, started) =>
        {
            if (started)
            {
                _dragBar?.Cancel();
                _dragBar = active;
                _nativeScrub = !fx;
                if (_isFloatingMode && !IsTourActive && (fx ? !App.Current.IsDesktopFxPaused : _isLoadedWallpaperActiveOnTarget))
                    PeekChanged?.Invoke(active);
            }
            else if (_dragBar == active)
            {
                _dragBar = null;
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
        return bar;
    }

    internal void EndPeek()
    {
        _dragBar?.Cancel();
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
