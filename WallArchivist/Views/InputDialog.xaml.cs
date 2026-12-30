using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using WallArchivist.Services;
using Windows.System;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class InputDialog : Window
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SystemBackdrop? _backdrop;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private TextShadowHelper? _textShadowHelper;
    private SecondaryThemeSignature? _lastThemeSignature;
    private bool _shadowsSynced;
    private bool _shown;
    private bool _closed;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    public bool RequireNonEmpty { get; set; }
    public Func<string, string?>? Validator { get; set; }
    public string TitleText { get => DialogTitle.Text; set => DialogTitle.Text = value; }
    public string Input { get => InputBox.Text; set => InputBox.Text = value; }

    public InputDialog()
    {
        InitializeComponent();
        OkButton.Click += OnOkClick;
        CancelButton.Click += OnCancelClick;
        RootGrid.KeyDown += OnKeyDown;
        RootGrid.Loaded += OnRootLoaded;
        InputBox.TextChanged += OnInputTextChanged;
        ThemeService.Active.ThemeChanged += OnThemeChanged;
        Closed += OnClosed;
    }

    private void ApplyMaterial()
    {
        if (_closed) return;
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        bool needsShadowSync = RootGrid.XamlRoot is not null && !_shadowsSynced;
        if (_lastThemeSignature == signature && !needsShadowSync)
            return;
        WindowMaterialHelper.Sync(this, RootGrid, ref _backdrop, ApplyMaterial, enableLiveGlass: false);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        RootGrid.BorderBrush = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush,
            palette.IsTranslucent,
            palette.IsLight,
            ThemeService.Brush("BorderBrush"));
        TopScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(
            ref _topScrimBrush,
            palette);
        if (RootGrid.XamlRoot is not null)
        {
            var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
            WindowMaterialHelper.ApplyReadabilityTextShadows(
                ref _textShadowHelper,
                RootGrid,
                "InputDialogTextShadowHost",
                readability,
                [DialogTitle, ErrorText]);
            _shadowsSynced = true;
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        ApplyMaterial();
    }

    private void OnOkClick(object sender, RoutedEventArgs e) => Finish(true);
    private void OnCancelClick(object sender, RoutedEventArgs e) => Finish(false);
    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_shown) ValidateInput(showError: true);
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        _shown = true;
        ApplyMaterial();
        FitToContent();
        InputBox.Focus(FocusState.Programmatic);
        InputBox.SelectAll();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (_closed) return;
        _closed = true;
        OkButton.Click -= OnOkClick;
        CancelButton.Click -= OnCancelClick;
        RootGrid.KeyDown -= OnKeyDown;
        RootGrid.Loaded -= OnRootLoaded;
        InputBox.TextChanged -= OnInputTextChanged;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        Closed -= OnClosed;
        _shadowsSynced = false;
        _textShadowHelper?.Dispose();
        _textShadowHelper = null;
        _glassRimBrush = null;
        _topScrimBrush = null;
        WindowMaterialHelper.Detach(this, ref _backdrop);
        _result.TrySetResult(false);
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
        var outer = display.OuterBounds;
        double scale = Math.Max(1, GetDpiForWindow(WindowNative.GetWindowHandle(owner)) / 96d);
        int width = Math.Min(area.Width, (int)Math.Ceiling(420 * scale));
        DialogBody.Measure(new Windows.Foundation.Size(width / scale - 42, double.PositiveInfinity));
        int height = Math.Min(area.Height, (int)Math.Ceiling((DialogBody.DesiredSize.Height + 38) * scale));
        var centered = WindowPlacementMath.CenteredRelative(
            new(area.X, area.Y, area.Width, area.Height),
            new(outer.X, outer.Y, outer.Width, outer.Height),
            width,
            height);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(centered.X, centered.Y, centered.Width, centered.Height), display);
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
        ApplyMaterial();
        ValidateInput(showError: false);
        FitToContent();
        Activate();
        return _result.Task;
    }
}
