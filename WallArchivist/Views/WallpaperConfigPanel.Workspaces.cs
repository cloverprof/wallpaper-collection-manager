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
        bool light = ThemeService.Active.Mode == ElementTheme.Light;
        byte alpha = (byte)Math.Round(255 * _surfaceBar.Value / 100);
        _surface.Color = light ? Color.FromArgb(alpha, 243, 245, 249) : Color.FromArgb(alpha, 23, 27, 35);
        Background = _surface;
    }

    private Grid BuildWorkspaceTabs()
    {
        var strip = new Grid
        {
            Background = _studioChipBgBrush, CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3), ColumnSpacing = 2, Margin = new Thickness(0, 4, 0, 0)
        };
        void Tab(Workspace page, string name)
        {
            strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var button = new ToggleButton
            {
                Content = name, FontSize = 13, FontWeight = FontWeights.SemiBold,
                CornerRadius = new CornerRadius(6), Padding = new Thickness(1, 4, 1, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 32,
                Background = TransparentBrush, BorderBrush = TransparentBrush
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
        return strip;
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
        foreach (var (key, button) in _tabs)
        {
            button.IsChecked = key == page;
            button.Background = key == page ? _studioAccentTintBrush : TransparentBrush;
            button.BorderBrush = key == page ? _studioAccentBorderBrush : TransparentBrush;
        }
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

    private static Grid WithReset(StudioScrubberBar bar, Button reset)
    {
        // Reserve the reset column so the track cannot shift under the pointer.
        var grid = new Grid { ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.Children.Add(bar);
        SetColumn(reset, 1);
        grid.Children.Add(reset);
        return grid;
    }

    private static Brush MoodSwatch(string hex)
    {
        Color c = ParseHexColor(hex);
        int rgb = c.R << 16 | c.G << 8 | c.B;
        return StudioScrubberBar.Gradient((rgb >> 2) & 0x3f3f3f, rgb, 0x808080 | ((rgb >> 1) & 0x7f7f7f));
    }
}
