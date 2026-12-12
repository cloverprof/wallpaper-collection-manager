using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Input;
using System.Runtime.InteropServices;
using WallArchivist.Services;
using Windows.System;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class InputDialog : Window
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _shown;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    public bool RequireNonEmpty { get; set; }
    public Func<string, string?>? Validator { get; set; }
    public string TitleText { get => DialogTitle.Text; set => DialogTitle.Text = value; }
    public string Input { get => InputBox.Text; set => InputBox.Text = value; }

    public InputDialog()
    {
        InitializeComponent();
        RootGrid.RequestedTheme = ThemeService.Active.Mode;
        OkButton.Click += (_, _) => Finish(true);
        CancelButton.Click += (_, _) => Finish(false);
        RootGrid.KeyDown += OnKeyDown;
        InputBox.TextChanged += (_, _) => { if (_shown) ValidateInput(showError: true); };
        Closed += (_, _) => _result.TrySetResult(false);
    }

    private void ValidateInput(bool showError)
    {
        string text = InputBox.Text.Trim();
        string? error = RequireNonEmpty && text.Length == 0 ? UiText.Get("名称不能为空") : Validator?.Invoke(text);
        OkButton.IsEnabled = string.IsNullOrEmpty(error);
        string visible = showError ? error ?? "" : "";
        if (visible != ErrorText.Text)
        {
            ErrorText.Text = visible;
            if (_shown) FitToContent();
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape) Finish(false);
        else if (args.Key == VirtualKey.Enter && InputBox.FocusState != FocusState.Unfocused) Finish(true);
        else return;
        args.Handled = true;
    }

    private void Finish(bool accept)
    {
        if (accept)
        {
            ValidateInput(showError: true);
            if (!OkButton.IsEnabled) return;
        }
        if (_result.TrySetResult(accept)) Close();
    }

    private void FitToContent()
    {
        var owner = App.Current.MainWindow;
        var display = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Nearest);
        var area = display.WorkArea;
        double scale = Math.Max(1, GetDpiForWindow(WindowNative.GetWindowHandle(owner)) / 96d);
        int width = Math.Min(area.Width, (int)Math.Ceiling(420 * scale));
        DialogBody.Measure(new Windows.Foundation.Size(width / scale - 50, double.PositiveInfinity));
        int height = Math.Min(area.Height, (int)Math.Ceiling((DialogBody.DesiredSize.Height + 52) * scale));
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height), display);
    }

    public Task<bool> ShowCenteredAsync()
    {
        Title = TitleText;
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = presenter.IsMinimizable = presenter.IsMaximizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        AppWindow.SetPresenter(presenter);
        WindowChrome.SetFrameless(this, true, rounded: true);
        AppWindow.IsShownInSwitchers = false;
        ValidateInput(showError: false);
        FitToContent();
        RootGrid.Loaded += (_, _) =>
        {
            _shown = true;
            FitToContent();
            InputBox.Focus(FocusState.Programmatic);
            InputBox.SelectAll();
        };
        Activate();
        return _result.Task;
    }
}
