using Microsoft.UI.Xaml;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private WorkshopDiagnostic? _lastEmptyDiagnostic;
    private WorkshopDiagnostic? _bannerDiagnostic;
    private Func<Task>? _lastEmptyRetryAction;
    private Action? _bannerActionCallback;
    private DispatcherTimer? _rateLimitTimer;
    private int _rateLimitRemainingSeconds;

    private void ApplyDiagnosticLocalizedText()
    {
        EmptyRetryButton.Content = UiText.Get("重试");
        EmptyRetryWebButton.Content = UiText.Get("仅用网页模式重试");
        EmptyCopyDiagButton.Content = UiText.Get("复制诊断信息");
        string toolLabel = UiText.Get("Steamcommunity 302 官网");
        DiagnosticBannerToolLinkButton.Content = toolLabel;
        EmptyToolLinkButton.Content = toolLabel;
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(DiagnosticBannerToolLinkButton, WorkshopDiagnostics.Steamcommunity302Url);
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(EmptyToolLinkButton, WorkshopDiagnostics.Steamcommunity302Url);
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(DiagnosticBannerCloseButton, UiText.Get("关闭提示"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DiagnosticBannerCloseButton, UiText.Get("关闭提示"));
    }

    private void ApplyDiagnosticThemeResources()
    {
        DiagnosticBanner.Background = _warnAmberBgBrush;
        DiagnosticBanner.BorderBrush = _borderHairlineBrush;
        DiagnosticBannerCodeBorder.Background = _panelSubtleBrush;
        DiagnosticBannerCodeBorder.BorderBrush = _borderHairlineBrush;
        DiagnosticBannerCodeText.Foreground = _warnAmberBrush;
        DiagnosticBannerMessageText.Foreground = _textPrimaryBrush;
        DiagnosticBannerToolLinkButton.BorderBrush = _borderHairlineBrush;
        DiagnosticBannerToolLinkButton.Foreground = _accentBrush;
        EmptyErrorCodeBadge.Background = _panelSubtleBrush;
        EmptyErrorCodeBadge.BorderBrush = _borderHairlineBrush;
        EmptyErrorCodeText.Foreground = _textSecondaryBrush;
        EmptyToolLinkButton.BorderBrush = _borderHairlineBrush;
        EmptyToolLinkButton.Foreground = _accentBrush;
        EmptyRetryWebButton.BorderBrush = _borderHairlineBrush;
        EmptyRetryWebButton.Foreground = _textSecondaryBrush;
        EmptyCopyDiagButton.BorderBrush = _borderHairlineBrush;
        EmptyCopyDiagButton.Foreground = _textSecondaryBrush;
    }

    private void ShowDiagnosticBanner(WorkshopDiagnostic diagnostic, string? actionLabel = null, Action? onAction = null)
    {
        if (_isClosed) return;
        _bannerDiagnostic = diagnostic;
        _bannerActionCallback = onAction;
        DiagnosticBannerCodeText.Text = diagnostic.CodeChipText;
        DiagnosticBannerMessageText.Text = diagnostic.Message;
        DiagnosticBannerToolLinkButton.Visibility = WorkshopDiagnostics.RecommendsSteamcommunity302(diagnostic.Code)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(actionLabel) && onAction is not null)
        {
            DiagnosticBannerActionButton.Content = actionLabel;
            DiagnosticBannerActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            DiagnosticBannerActionButton.Visibility = Visibility.Collapsed;
        }
        DiagnosticBanner.Visibility = Visibility.Visible;
    }

    private void HideDiagnosticBanner(string? onlyIfCode = null)
    {
        if (onlyIfCode is not null && !string.Equals(_bannerDiagnostic?.Code, onlyIfCode, StringComparison.Ordinal))
            return;
        _bannerDiagnostic = null;
        _bannerActionCallback = null;
        DiagnosticBannerToolLinkButton.Visibility = Visibility.Collapsed;
        DiagnosticBanner.Visibility = Visibility.Collapsed;
    }

    private void DiagnosticBannerActionButton_Click(object sender, RoutedEventArgs e) =>
        _bannerActionCallback?.Invoke();

    private void DiagnosticBannerCloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_bannerDiagnostic?.Code == WorkshopErrorCodes.CdnUnavailable)
            _cdnBannerDismissedForEpoch = _coverPageEpoch;
        HideDiagnosticBanner();
    }

    private void ShowErrorEmptyState(WorkshopDiagnostic diagnostic, Func<Task> retryAction)
    {
        StopRateLimitCountdown();
        _lastEmptyDiagnostic = diagnostic;
        _lastEmptyRetryAction = retryAction;

        EmptyStateIcon.Glyph = diagnostic.Code switch
        {
            WorkshopErrorCodes.SteamNotRunning or WorkshopErrorCodes.SteamNotLoggedIn or WorkshopErrorCodes.SteamInitFailed => "\uE7BA",
            WorkshopErrorCodes.WorkshopNotFound => "\uE721",
            WorkshopErrorCodes.WorkshopRateLimited => "\uE916",
            _ => "\uE783"
        };
        EmptyErrorCodeText.Text = diagnostic.CodeChipText;
        EmptyErrorCodeBadge.Visibility = Visibility.Visible;
        EmptyStateTitle.Text = diagnostic.Title;
        EmptyStateSubtitle.Text = diagnostic.Message;

        EmptyRetryButton.Visibility = Visibility.Visible;
        EmptyRetryButton.IsEnabled = true;
        EmptyRetryButton.Content = UiText.Get("重试");

        bool showLaunchSteam = diagnostic.PrimaryAction == WorkshopDiagnosticAction.LaunchSteam
            || diagnostic.SecondaryAction == WorkshopDiagnosticAction.LaunchSteam;
        bool showLaunchWe = diagnostic.PrimaryAction == WorkshopDiagnosticAction.LaunchWallpaperEngine
            || diagnostic.SecondaryAction == WorkshopDiagnosticAction.LaunchWallpaperEngine;

        if (showLaunchSteam)
        {
            EmptyLaunchAppButton.Content = UiText.Get("启动 Steam");
            EmptyLaunchAppButton.Tag = WorkshopDiagnosticAction.LaunchSteam;
            EmptyLaunchAppButton.Visibility = Visibility.Visible;
        }
        else if (showLaunchWe)
        {
            EmptyLaunchAppButton.Content = UiText.Get("启动 WE");
            EmptyLaunchAppButton.Tag = WorkshopDiagnosticAction.LaunchWallpaperEngine;
            EmptyLaunchAppButton.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyLaunchAppButton.Visibility = Visibility.Collapsed;
            EmptyLaunchAppButton.Tag = null;
        }

        bool showWebRetry = _options.RetryWebOnlyAsync is not null
            && (diagnostic.SecondaryAction == WorkshopDiagnosticAction.RetryWebOnly
                || diagnostic.Code is WorkshopErrorCodes.SteamNotRunning or WorkshopErrorCodes.SteamInitFailed);
        EmptyRetryWebButton.Visibility = showWebRetry ? Visibility.Visible : Visibility.Collapsed;
        EmptyToolLinkButton.Visibility = WorkshopDiagnostics.RecommendsSteamcommunity302(diagnostic.Code)
            ? Visibility.Visible
            : Visibility.Collapsed;

        EmptyOpenBrowserButton.Visibility = Visibility.Visible;
        EmptyDiagFooterRow.Visibility = Visibility.Visible;

        EmptyStatePanel.Visibility = Visibility.Visible;
        CardsScrollViewer.Visibility = Visibility.Collapsed;

        if (diagnostic.Code == WorkshopErrorCodes.WorkshopRateLimited)
        {
            int wait = diagnostic.RetryAfterSeconds ?? WorkshopSubscriptions.HttpRateLimitRemainingSeconds;
            if (wait > 0) StartRateLimitCountdown(wait);
        }
    }

    private void ClearErrorEmptyState()
    {
        StopRateLimitCountdown();
        _lastEmptyDiagnostic = null;
        _lastEmptyRetryAction = null;
        EmptyStateIcon.Glyph = "\uE721";
        EmptyErrorCodeBadge.Visibility = Visibility.Collapsed;
        EmptyRetryButton.Visibility = Visibility.Collapsed;
        EmptyLaunchAppButton.Visibility = Visibility.Collapsed;
        EmptyLaunchAppButton.Tag = null;
        EmptyRetryWebButton.Visibility = Visibility.Collapsed;
        EmptyToolLinkButton.Visibility = Visibility.Collapsed;
        EmptyDiagFooterRow.Visibility = Visibility.Collapsed;
    }

    private void OnRateLimitTimerTick(object? sender, object e)
    {
        if (_isClosed || _isHidden)
        {
            StopRateLimitCountdown();
            return;
        }
        _rateLimitRemainingSeconds--;
        if (_rateLimitRemainingSeconds <= 0)
        {
            StopRateLimitCountdown();
            EmptyRetryButton.IsEnabled = true;
            EmptyRetryButton.Content = UiText.Get("重试");
        }
        else
        {
            EmptyRetryButton.Content = UiText.Format($"重试（{_rateLimitRemainingSeconds}s）");
        }
    }

    private void StartRateLimitCountdown(int seconds)
    {
        StopRateLimitCountdown();
        _rateLimitRemainingSeconds = Math.Clamp(seconds, 1, 300);
        EmptyRetryButton.IsEnabled = false;
        EmptyRetryButton.Content = UiText.Format($"重试（{_rateLimitRemainingSeconds}s）");

        _rateLimitTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _rateLimitTimer.Tick += OnRateLimitTimerTick;
        _rateLimitTimer.Start();
    }

    private void StopRateLimitCountdown()
    {
        if (_rateLimitTimer is null) return;
        _rateLimitTimer.Stop();
        _rateLimitTimer.Tick -= OnRateLimitTimerTick;
        _rateLimitTimer = null;
    }

    private void EmptyRetryButton_Click(object sender, RoutedEventArgs e)
    {
        WorkshopSubscriptions.ResetHttpBrowseCircuitForRetry();
        if (_lastEmptyRetryAction is { } action)
            _ = action();
        else
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
    }

    private void EmptyLaunchAppButton_Click(object sender, RoutedEventArgs e)
    {
        if (EmptyLaunchAppButton.Tag is WorkshopDiagnosticAction.LaunchWallpaperEngine)
            TriggerLaunchWallpaperEngine();
        else
            TriggerLaunchSteam();
    }

    private void EmptyRetryWebButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunWebOnlyRetryAsync();

    private void OpenSteamcommunity302Button_Click(object sender, RoutedEventArgs e)
    {
        _ = Windows.System.Launcher.LaunchUriAsync(new Uri(WorkshopDiagnostics.Steamcommunity302Url));
    }

    private void EmptyCopyDiagButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastEmptyDiagnostic is not { } diag) return;
        CopyDiagnosticToClipboard(diag, $"Tab={_activeTab}; Mode={_currentMode}; Sort={_currentSort}");
    }

    private void TriggerLaunchSteam()
    {
        if (_options.LaunchSteam is { } launch)
        {
            launch();
            return;
        }
        if (!WorkshopDiagnostics.TryLaunchSteam())
            _options.ShowToast?.Invoke(UiText.Get("Steam 未启动"), WorkshopDiagnostics.SteamNotRunning().FormatCompactLine());
    }

    private void TriggerLaunchWallpaperEngine()
    {
        if (_options.LaunchWallpaperEngine is { } launch)
        {
            launch();
            return;
        }
        var diag = WorkshopDiagnostics.WeNotInstalled();
        _options.ShowToast?.Invoke(diag.Title, diag.FormatCompactLine());
    }

    private void CopyDiagnosticToClipboard(WorkshopDiagnostic diagnostic, string context)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(diagnostic.FormatClipboardText(context));
            Clipboard.SetContent(pkg);
            _options.ShowToast?.Invoke(UiText.Get("已复制诊断信息"), diagnostic.CodeChipText);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _options.ShowToast?.Invoke(UiText.Get("复制失败"), WorkshopDiagnostics.Classify(ex).FormatCompactLine());
        }
    }
}
