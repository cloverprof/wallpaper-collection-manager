using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Graphics;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class ToastNotificationWindow : Window
{
    private static ToastNotificationWindow? _current;
    private static readonly Color SuccessDarkColor = Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F);
    private static readonly Color SuccessLightColor = Color.FromArgb(0xFF, 0x2B, 0x8A, 0x3E);

    private readonly DispatcherTimer _timer = new();
    private readonly bool _isFailure;
    private readonly bool _isSuccess;
    private readonly Action? _inlineAction;
    private bool _inlineActionInvoked;
    private readonly SolidColorBrush _titleBrush = new();
    private readonly SolidColorBrush _messageBrush = new();
    private readonly SolidColorBrush _statusBrush = new();
    private SystemBackdrop? _backdrop;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private TextShadowHelper? _textShadowHelper;
    private nint _hwnd;
    private bool _closed;
    private bool _cleanedUp;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    public ToastNotificationWindow(string title, string message, bool showSpeechLinks = false,
        string? actionText = null, Action? action = null)
    {
        InitializeComponent();
        TitleText.Text = title;
        TitleText.Foreground = _titleBrush;
        MessageText.Text = message.Trim();
        MessageText.Visibility = MessageText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MessageText.Foreground = _messageBrush;
        ActionPanel.Visibility = showSpeechLinks ? Visibility.Visible : Visibility.Collapsed;
        _inlineAction = action;
        if (!string.IsNullOrWhiteSpace(actionText) && action is not null)
        {
            InlineActionButton.Content = actionText;
            InlineActionButton.Visibility = Visibility.Visible;
        }

        string[] errors = ["失败", "无法", "错误", "异常", "failed", "error", "cannot", "could not"];
        string[] success = ["成功", "已", "保存", "saved", "updated", "complete", "success", "applied"];
        _isFailure = errors.Any(word => title.Contains(word, StringComparison.OrdinalIgnoreCase));
        _isSuccess = !_isFailure && success.Any(word => title.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (_isFailure) Status.Glyph = "\uE7BA";
        else if (_isSuccess) Status.Glyph = "\uE73E";
        Status.Foreground = _statusBrush;

        AppWindow.IsShownInSwitchers = false;
        var presenter = OverlappedPresenter.Create();
        presenter.IsMaximizable = presenter.IsMinimizable = presenter.IsResizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        WindowChrome.SetFrameless(this, true, rounded: true);
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        LiveGlassOverlayExclusion.RegisterOverlayWindow(_hwnd);

        ApplyMaterial();

        _timer.Interval = _inlineAction is not null ? TimeSpan.FromSeconds(5.5) : TimeSpan.FromSeconds(4);
        _timer.Tick += TimerTick;
        RootCard.PointerEntered += OnPointerEntered;
        RootCard.PointerExited += OnPointerExited;
        RootCard.Loaded += OnRootLoaded;
        ThemeService.Active.ThemeChanged += OnThemeChanged;
        Closed += OnClosed;
    }

    private void ApplyMaterial()
    {
        if (_closed) return;
        var theme = ThemeService.Active;
        LiveGlassOverlayExclusion.SyncOverlayWindow(_hwnd);
        // Toasts are non-activating transient overlays: keep them excluded from live-glass
        // capture while active and render on a clean neutral frosted surface (never artworkTint).
        WindowMaterialHelper.SyncNeutralOverlay(this, RootCard, ref _backdrop);
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        RootCard.BorderBrush = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush,
            palette.IsTranslucent,
            palette.IsLight,
            ThemeService.Brush("BorderBrush"));
        TopScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(
            ref _topScrimBrush,
            palette);
        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper,
            RootCard,
            "ToastTextShadowHost",
            readability,
            [TitleText, MessageText]);

        var primary = WindowMaterialHelper.ToWinUiColor(palette.TextPrimary);
        if (_titleBrush.Color != primary)
            _titleBrush.Color = primary;
        WindowMaterialHelper.SetBrushColor(_messageBrush, theme.IsHighContrast ? palette.TextPrimary : palette.TextSecondary);

        _statusBrush.Color = _isFailure
            ? ThemeService.Brush("ErrorBrush").Color
            : _isSuccess
                ? (palette.IsLight ? SuccessLightColor : SuccessDarkColor)
                : ThemeService.Brush("PrimaryBrush").Color;

        WindowMaterialHelper.ApplyTitleBarColors(this, primary);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        ApplyMaterial();
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e) => _timer.Stop();

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_closed) _timer.Start();
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        ApplyMaterial();
        FitToContent(RootCard.XamlRoot.RasterizationScale);
        if (ThemeService.Active.Animations)
        {
            var visual = ElementCompositionPreview.GetElementVisual(RootCard);
            using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
            animation.InsertKeyFrame(0, .4f);
            animation.InsertKeyFrame(1, 1f);
            animation.Duration = TimeSpan.FromMilliseconds(165);
            visual.StartAnimation("Opacity", animation);
        }
        _timer.Start();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        _closed = true;
        _timer.Stop();
        _timer.Tick -= TimerTick;
        RootCard.PointerEntered -= OnPointerEntered;
        RootCard.PointerExited -= OnPointerExited;
        RootCard.Loaded -= OnRootLoaded;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        Closed -= OnClosed;
        _textShadowHelper?.Dispose();
        _textShadowHelper = null;
        LiveGlassOverlayExclusion.UnregisterOverlayWindow(_hwnd);
        _hwnd = 0;
        WindowMaterialHelper.Detach(this, ref _backdrop);
        if (_current == this) _current = null;
    }

    private void FitToContent(double scale)
    {
        var display = DisplayArea.GetFromWindowId(App.Current.MainWindow.AppWindow.Id, DisplayAreaFallback.Nearest);
        var area = display.WorkArea;
        int gap = (int)Math.Round(16 * scale);
        int width = Math.Min((int)Math.Ceiling(360 * scale), area.Width - 2 * gap);
        RootCard.Measure(new Windows.Foundation.Size(width / scale, double.PositiveInfinity));
        int height = Math.Min((int)Math.Ceiling(RootCard.DesiredSize.Height * scale), area.Height - 2 * gap);
        var outer = display.OuterBounds;
        int relX = area.X - outer.X + area.Width - gap - width;
        int relY = area.Y - outer.Y + area.Height - gap - height;
        AppWindow.MoveAndResize(new RectInt32(relX, relY, width, height), display);
    }

    public void ShowWithoutActivation()
    {
        _current?.Dismiss();
        _current = this;
        uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(App.Current.MainWindow));
        FitToContent(dpi > 0 ? dpi / 96d : 1d);
        LiveGlassOverlayExclusion.SyncOverlayWindow(_hwnd);
        AppWindow.Show(false);
    }

    private void TimerTick(object? sender, object args) => Dismiss();
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Dismiss();

    private void Dismiss()
    {
        if (_closed) return;
        _closed = true;
        _timer.Stop();
        Close();
    }

    private void InlineActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_inlineActionInvoked) return;
        _inlineActionInvoked = true;
        var action = _inlineAction;
        Dismiss();
        action?.Invoke();
    }

    private void SpeechPrivacyLink_Click(object sender, RoutedEventArgs e) => OpenSettings("ms-settings:privacy-speechtyping");
    private void MicrophonePrivacyLink_Click(object sender, RoutedEventArgs e) => OpenSettings("ms-settings:privacy-microphone");
    private void OpenSettings(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Debug.WriteLine($"ToastNotificationWindow.OpenSettings failed: {ex.Message}");
        }
        Dismiss();
    }
}
