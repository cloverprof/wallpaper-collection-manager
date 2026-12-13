using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Hosting;
using WallArchivist.Services;
using Windows.Graphics;

namespace WallArchivist.Views;

public sealed partial class ToastNotificationWindow : Window
{
    private static ToastNotificationWindow? _current;
    private readonly DispatcherTimer _timer = new();
    private bool _closed;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    public ToastNotificationWindow(string title, string message, bool showSpeechLinks = false)
    {
        InitializeComponent();
        RootCard.RequestedTheme = ThemeService.Active.Mode;
        TitleText.Text = title;
        MessageText.Text = message.Trim();
        MessageArea.Visibility = MessageText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActionPanel.Visibility = showSpeechLinks ? Visibility.Visible : Visibility.Collapsed;
        string[] errors = ["失败", "无法", "错误", "异常", "failed", "error", "cannot", "could not"];
        string[] success = ["成功", "已", "保存", "saved", "updated", "complete", "success", "applied"];
        bool failure = errors.Any(word => title.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (failure)
        {
            Halo.Fill = Status.Foreground = ThemeService.Brush("ErrorBrush");
            Status.Glyph = "\uE7BA";
        }
        else if (success.Any(word => title.Contains(word, StringComparison.OrdinalIgnoreCase))) Status.Glyph = "\uE73E";

        AppWindow.IsShownInSwitchers = false;
        var presenter = OverlappedPresenter.Create();
        presenter.IsMaximizable = presenter.IsMinimizable = presenter.IsResizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        WindowChrome.SetFrameless(this, true, rounded: true);

        _timer.Interval = TimeSpan.FromSeconds(showSpeechLinks || failure || message.Length > 90 ? 9 : 4);
        _timer.Tick += TimerTick;
        RootCard.PointerEntered += (_, _) => _timer.Stop();
        RootCard.PointerExited += (_, _) => { if (!_closed) _timer.Start(); };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _timer.Tick -= TimerTick;
            if (_current == this) _current = null;
        };
        RootCard.Loaded += (_, _) =>
        {
            if (_closed) return;
            FitToContent(RootCard.XamlRoot.RasterizationScale);
            if (ThemeService.Active.Animations)
            {
                var visual = ElementCompositionPreview.GetElementVisual(RootCard);
                var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
                animation.InsertKeyFrame(0, .4f);
                animation.InsertKeyFrame(1, 1f);
                animation.Duration = TimeSpan.FromMilliseconds(165);
                visual.StartAnimation("Opacity", animation);
            }
            _timer.Start();
        };
    }

    private void FitToContent(double scale)
    {
        var display = DisplayArea.GetFromWindowId(App.Current.MainWindow.AppWindow.Id, DisplayAreaFallback.Nearest);
        var area = display.WorkArea;
        int gap = (int)Math.Round(18 * scale);
        int width = Math.Min((int)Math.Ceiling(360 * scale), area.Width - 2 * gap);
        MessageArea.MaxHeight = Math.Clamp(area.Height / scale - 200, 80, 280);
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

    private void SpeechPrivacyLink_Click(object sender, RoutedEventArgs e) => OpenSettings("ms-settings:privacy-speechtyping");
    private void MicrophonePrivacyLink_Click(object sender, RoutedEventArgs e) => OpenSettings("ms-settings:privacy-microphone");
    private void OpenSettings(string uri)
    {
        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        Dismiss();
    }
}
