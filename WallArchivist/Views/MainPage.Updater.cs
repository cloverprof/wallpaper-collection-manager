using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _startupAppUpdateCheckStarted;
    private bool _showingUpdateDialog;
    private AppReleaseInfo? _cachedLatestRelease;

    private async Task CheckAppUpdateOnStartupAsync()
    {
        if (_startupAppUpdateCheckStarted) return;
        _startupAppUpdateCheckStarted = true;

        try
        {
            if (!ThemeService.Active.Current.AutoCheckUpdates)
                return;

            string profileDir = LocalDataPaths.ProfileDirectory;
            if (!AppUpdateService.ShouldRunSilentCheck(profileDir))
                return;

            AppUpdateService.RecordSilentCheckAttempt(profileDir);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await AppUpdateService.CheckForUpdatesAsync(cts.Token);
            if (!CanTouchUi || !IsLoaded || result.Failed || !result.UpdateAvailable || result.LatestRelease is not { } release)
                return;

            _cachedLatestRelease = release;
            ShowToastNotification(
                UiText.Format($"发现新版本 {release.TagName}"),
                UiText.Get("可在「设置 → 检查更新」下载更新。"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Silent app update check skipped: {ex.Message}");
        }
    }

    private async Task ShowUpdateAndAboutDialogAsync(bool autoCheckImmediately, int initialTab = 0)
    {
        if (_showingUpdateDialog || XamlRoot is null) return;
        _showingUpdateDialog = true;
        CancellationTokenSource? opCts = null;

        try
        {
            var themes = ThemeService.Active;
            var currentVer = AppUpdateService.GetCurrentVersion();
            var installMode = AppUpdateService.DetectInstallMode();
            string modeLabel = installMode == AppInstallMode.Installed
                ? UiText.Get("标准安装版")
                : UiText.Get("便携版");
            var ghostStyle = Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out object? gObj) ? gObj as Style : null;
            var glassBg = Application.Current.Resources.TryGetValue("GlassInputBgBrush", out object? gbObj) && gbObj is Brush gb ? gb : ThemeService.Brush("SurfaceBrush");
            var glassBorder = Application.Current.Resources.TryGetValue("GlassInputBorderBrush", out object? gbrObj) && gbrObj is Brush gbr ? gbr : ThemeService.Brush("BorderBrush");

            Button MakeGlassActionButton(string glyph, string label)
            {
                var btn = new Button
                {
                    Height = 32,
                    CornerRadius = new CornerRadius(6),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Children =
                        {
                            new FontIcon { Glyph = glyph, FontSize = 13 },
                            new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }
                        }
                    }
                };
                if (ghostStyle is not null) btn.Style = ghostStyle;
                btn.BorderBrush = glassBorder;
                return btn;
            }

            var body = new StackPanel { Spacing = 12, MinWidth = 380 };

            // Unified Dual-Tab Switcher (replaces nested About -> Updater popup chain)
            var aboutUpdateTabItem = new SelectorBarItem
            {
                Text = UiText.Get("关于与更新"),
                Icon = new FontIcon { Glyph = "\uE946" },
                IsSelected = initialTab != 1
            };
            var diagnosticsTabItem = new SelectorBarItem
            {
                Text = UiText.Get("问题诊断"),
                Icon = new FontIcon { Glyph = "\uE9D5" },
                IsSelected = initialTab == 1
            };
            var tabBar = new SelectorBar { Margin = new Thickness(-4, -4, -4, 0) };
            tabBar.Items.Add(aboutUpdateTabItem);
            tabBar.Items.Add(diagnosticsTabItem);
            body.Children.Add(tabBar);

            var aboutUpdatePanel = new StackPanel { Spacing = 12, Visibility = initialTab == 1 ? Visibility.Collapsed : Visibility.Visible };
            var diagnosticsPanel = new StackPanel { Spacing = 12, Visibility = initialTab == 1 ? Visibility.Visible : Visibility.Collapsed };
            tabBar.SelectionChanged += (s, _) =>
            {
                bool showDiag = ReferenceEquals(s.SelectedItem, diagnosticsTabItem);
                aboutUpdatePanel.Visibility = showDiag ? Visibility.Collapsed : Visibility.Visible;
                diagnosticsPanel.Visibility = showDiag ? Visibility.Visible : Visibility.Collapsed;
            };

            // Tab 1: Brand Identity + Version + Updates + Links
            var headerGrid = new Grid { ColumnSpacing = 12 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var iconImage = new Image { Width = 52, Height = 52, Stretch = Stretch.Uniform };
            try
            {
                iconImage.Source = new BitmapImage
                {
                    DecodePixelWidth = 104,
                    DecodePixelType = DecodePixelType.Physical,
                    UriSource = new Uri(App.BrandImagePath)
                };
            }
            catch (Exception ex) when (ex is UriFormatException or IOException or COMException)
            {
                System.Diagnostics.Debug.WriteLine($"About dialog icon load skipped: {ex.Message}");
            }
            headerGrid.Children.Add(new Border
            {
                Width = 56,
                Height = 56,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(2),
                Background = glassBg,
                BorderBrush = glassBorder,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Top,
                Child = iconImage
            });

            var infoStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleRow.Children.Add(new TextBlock
            {
                Text = $"{AppIdentity.Name} v{currentVer}",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            titleRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 2),
                Background = ThemeService.Brush("SelectionBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = modeLabel,
                    FontSize = 12,
                    Foreground = ThemeService.Brush("PrimaryBrush")
                }
            });
            infoStack.Children.Add(titleRow);
            infoStack.Children.Add(new TextBlock
            {
                Text = UiText.Get("Wallpaper Engine 壁纸整理与桌面视觉工具。"),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextPrimaryBrush")
            });
            infoStack.Children.Add(new TextBlock
            {
                Text = UiText.Get("MIT 开源许可 · 基于 WallpaperDock"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            Grid.SetColumn(infoStack, 1);
            headerGrid.Children.Add(infoStack);
            aboutUpdatePanel.Children.Add(headerGrid);

            aboutUpdatePanel.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush") });

            // Auto-check toggle (persisted in AppearanceSettings, default true, max once per 24h)
            var autoCheckToggle = new ToggleSwitch
            {
                Header = UiText.Get("启动时静默检查更新"),
                IsOn = themes.Current.AutoCheckUpdates,
                OnContent = UiText.Get("每 24 小时最多检查一次"),
                OffContent = UiText.Get("仅手动检查")
            };
            autoCheckToggle.Toggled += (_, _) =>
            {
                try
                {
                    themes.SetAutoCheckUpdates(autoCheckToggle.IsOn);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine($"Could not persist AutoCheckUpdates: {ex.Message}");
                }
            };
            aboutUpdatePanel.Children.Add(autoCheckToggle);

            // Update check button + inline status
            var checkButton = MakeGlassActionButton("\uE895", UiText.Get("检查更新"));
            checkButton.HorizontalAlignment = HorizontalAlignment.Left;
            var statusText = new TextBlock
            {
                Text = UiText.Get("点击“检查更新”查看 GitHub 最新版本。"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var checkRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            checkRow.Children.Add(checkButton);
            checkRow.Children.Add(statusText);
            aboutUpdatePanel.Children.Add(checkRow);

            // Update available panel (hidden until an update is found)
            var updateCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = glassBorder,
                Background = glassBg,
                Padding = new Thickness(12),
                Visibility = Visibility.Collapsed
            };
            var updateCardStack = new StackPanel { Spacing = 8 };
            var updateTitle = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            var changelogText = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                MaxLines = 10
            };
            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Visibility = Visibility.Collapsed
            };
            var progressLabel = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                Visibility = Visibility.Collapsed
            };

            var oneClickUpdateBtn = new Button
            {
                Content = UiText.Get("下载并更新"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (Application.Current.Resources.TryGetValue("GlassPrimaryButtonStyle", out object? accentStyle) && accentStyle is Style style)
                oneClickUpdateBtn.Style = style;

            var quarkMirrorBtn = MakeGlassActionButton("\uE896", UiText.Get("夸克网盘高速镜像"));
            var githubReleaseBtn = MakeGlassActionButton("\uE8A7", UiText.Get("打开 GitHub 发布页"));

            var secondaryActions = new Grid { ColumnSpacing = 8 };
            secondaryActions.ColumnDefinitions.Add(new ColumnDefinition());
            secondaryActions.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(quarkMirrorBtn, 0);
            Grid.SetColumn(githubReleaseBtn, 1);
            secondaryActions.Children.Add(quarkMirrorBtn);
            secondaryActions.Children.Add(githubReleaseBtn);

            updateCardStack.Children.Add(updateTitle);
            updateCardStack.Children.Add(changelogText);
            updateCardStack.Children.Add(progressBar);
            updateCardStack.Children.Add(progressLabel);
            updateCardStack.Children.Add(oneClickUpdateBtn);
            updateCardStack.Children.Add(secondaryActions);
            updateCard.Child = updateCardStack;
            aboutUpdatePanel.Children.Add(updateCard);

            // Always-available quick links (Quark mirror + GitHub home + Issues)
            var linksRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            Brush linkBaseBrush = Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var secRes) && secRes is Brush sb
                ? sb
                : ThemeService.Brush("TextPrimaryBrush");
            Brush linkHoverBrush = ThemeService.Brush("PrimaryBrush");
            HyperlinkButton MakeQuickLink(string label, string url, string logTag)
            {
                var link = new HyperlinkButton
                {
                    Content = UiText.Get(label),
                    Padding = new Thickness(0, 2, 0, 2),
                    Foreground = linkBaseBrush
                };
                link.Resources["HyperlinkButtonForeground"] = linkBaseBrush;
                link.Resources["HyperlinkButtonForegroundPointerOver"] = linkHoverBrush;
                link.Resources["HyperlinkButtonForegroundPressed"] = linkHoverBrush;
                link.Click += async (_, _) =>
                {
                    try { await Launcher.LaunchUriAsync(new Uri(url)); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"Launch {logTag} failed: {ex.Message}"); }
                };
                return link;
            }
            linksRow.Children.Add(MakeQuickLink("夸克网盘高速镜像", AppUpdateService.QuarkMirrorUrl, "Quark mirror"));
            linksRow.Children.Add(MakeQuickLink("GitHub 主页", GitHubHomeUrl, "GitHub home"));
            linksRow.Children.Add(MakeQuickLink("反馈问题", GitHubIssuesUrl, "GitHub issues"));
            aboutUpdatePanel.Children.Add(linksRow);
            body.Children.Add(aboutUpdatePanel);

            // Tab 2: Sanitized Diagnostics & Local Data Directory
            diagnosticsPanel.Children.Add(new TextBlock
            {
                Text = UiText.Get("问题诊断与日志"),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold
            });
            diagnosticsPanel.Children.Add(new TextBlock
            {
                Text = UiText.Get("包含版本、系统、显示器信息、壁纸数量与最近错误日志；已移除个人路径与壁纸标题。"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });

            var copyDiagBtn = MakeGlassActionButton("\uE8C8", UiText.Get("复制诊断信息"));
            var exportDiagBtn = MakeGlassActionButton("\uE74E", UiText.Get("导出诊断报告 (.txt)"));
            var openDataDirBtn = MakeGlassActionButton("\uE8B7", UiText.Get("打开本地数据目录"));
            openDataDirBtn.Click += (_, _) =>
            {
                try
                {
                    string dir = LocalDataPaths.ProfileDirectory;
                    Directory.CreateDirectory(dir);
                    if (!ShellOpenHelper.TryOpenFolderOrSelectFile(dir, out string? openErr) && !string.IsNullOrEmpty(openErr))
                        ShowToastNotification(UiText.Get("打开目录失败"), openErr);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    ShowToastNotification(UiText.Get("打开目录失败"), ex.Message);
                }
            };
            var diagRow = new Grid { ColumnSpacing = 8 };
            diagRow.ColumnDefinitions.Add(new ColumnDefinition());
            diagRow.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(copyDiagBtn, 0);
            Grid.SetColumn(exportDiagBtn, 1);
            diagRow.Children.Add(copyDiagBtn);
            diagRow.Children.Add(exportDiagBtn);
            diagnosticsPanel.Children.Add(diagRow);
            diagnosticsPanel.Children.Add(openDataDirBtn);

            var diagStatusText = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("PrimaryBrush"),
                Visibility = Visibility.Collapsed
            };
            diagnosticsPanel.Children.Add(diagStatusText);
            body.Children.Add(diagnosticsPanel);

            AppReleaseInfo? activeRelease = null;
            bool updating = false;
            bool dialogClosed = false;

            void RenderRelease(AppReleaseInfo release)
            {
                activeRelease = release;
                _cachedLatestRelease = release;
                updateTitle.Text = release.PublishedAt is { } pub
                    ? UiText.Format($"发现新版本 {release.TagName}（发布于 {pub.LocalDateTime:yyyy-MM-dd}）")
                    : UiText.Format($"发现新版本 {release.TagName}");
                string preview = AppUpdateService.FormatReleaseNotesPreview(release.Body);
                changelogText.Text = preview.Length > 0 ? preview : UiText.Get("请点击下方查看完整更新说明。");
                bool canOneClick = (installMode == AppInstallMode.Installed && release.HasInstallerPayload)
                    || release.HasPortablePayload;
                oneClickUpdateBtn.IsEnabled = canOneClick;
                updateCard.Visibility = Visibility.Visible;
            }

            async Task RunCheckAsync()
            {
                if (updating || dialogClosed) return;
                opCts?.Cancel();
                opCts?.Dispose();
                var localCts = new CancellationTokenSource();
                opCts = localCts;
                var token = localCts.Token;

                checkButton.IsEnabled = false;
                statusText.Text = UiText.Get("正在检查更新…");
                statusText.Foreground = ThemeService.Brush("TextSecondaryBrush");

                AppUpdateCheckResult result;
                try
                {
                    result = await AppUpdateService.CheckForUpdatesAsync(token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (dialogClosed || token.IsCancellationRequested || !ReferenceEquals(opCts, localCts))
                        return;
                    System.Diagnostics.Debug.WriteLine($"Update check threw unexpectedly: {ex.Message}");
                    checkButton.IsEnabled = true;
                    statusText.Text = UiText.Get("当前无法连接更新服务器，请检查网络或使用夸克网盘镜像。");
                    statusText.Foreground = ThemeService.Brush("ErrorBrush");
                    return;
                }

                if (dialogClosed || token.IsCancellationRequested || !ReferenceEquals(opCts, localCts))
                    return;

                AppUpdateService.RecordSilentCheckAttempt(LocalDataPaths.ProfileDirectory);
                checkButton.IsEnabled = true;

                if (result.Failed)
                {
                    statusText.Text = result.ErrorMessage ?? UiText.Get("当前无法连接更新服务器，请检查网络或使用夸克网盘镜像。");
                    statusText.Foreground = ThemeService.Brush("ErrorBrush");
                    return;
                }

                if (result.UpdateAvailable && result.LatestRelease is { } release)
                {
                    statusText.Text = UiText.Format($"发现新版本 {release.TagName}");
                    statusText.Foreground = ThemeService.Brush("PrimaryBrush");
                    RenderRelease(release);
                }
                else
                {
                    updateCard.Visibility = Visibility.Collapsed;
                    statusText.Text = UiText.Format($"已是最新版本 v{result.CurrentVersion}");
                    statusText.Foreground = ThemeService.Brush("PrimaryBrush");
                }
            }

            checkButton.Click += async (_, _) => await RunCheckAsync();

            quarkMirrorBtn.Click += async (_, _) =>
            {
                try { await Launcher.LaunchUriAsync(new Uri(AppUpdateService.QuarkMirrorUrl)); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"Launch Quark mirror failed: {ex.Message}"); }
            };

            githubReleaseBtn.Click += async (_, _) =>
            {
                try
                {
                    string url = activeRelease?.HtmlUrl ?? AppUpdateService.ReleasesPageUrl;
                    await Launcher.LaunchUriAsync(new Uri(url));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Launch GitHub release failed: {ex.Message}");
                }
            };

            oneClickUpdateBtn.Click += async (_, _) =>
            {
                if (updating || dialogClosed || activeRelease is null) return;
                updating = true;
                opCts?.Cancel();
                opCts?.Dispose();
                var localCts = new CancellationTokenSource();
                opCts = localCts;
                var token = localCts.Token;

                oneClickUpdateBtn.IsEnabled = false;
                checkButton.IsEnabled = false;
                progressBar.Visibility = Visibility.Visible;
                progressBar.IsIndeterminate = true;
                progressLabel.Visibility = Visibility.Visible;
                progressLabel.Foreground = ThemeService.Brush("TextSecondaryBrush");
                progressLabel.Text = UiText.Get("正在准备更新…");

                var progress = new Progress<AppUpdateProgress>(p =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (dialogClosed) return;
                        progressLabel.Text = p.Stage;
                        if (p.Percent is { } pct)
                        {
                            progressBar.IsIndeterminate = false;
                            progressBar.Value = pct;
                        }
                        else
                        {
                            progressBar.IsIndeterminate = true;
                        }
                    });
                });

                try
                {
                    string stagedPath = await AppUpdateService.DownloadAndStageUpdateAsync(activeRelease, progress, token);
                    if (dialogClosed || App.Current.IsExiting || token.IsCancellationRequested) return;

                    progressBar.IsIndeterminate = false;
                    progressBar.Value = 100;
                    progressLabel.Text = UiText.Get("校验通过，正在启动无损更新并重启应用…");

                    AppUpdateService.LaunchStagedUpdate(stagedPath);
                    App.Current.Cleanup();
                    App.Current.Exit();
                }
                catch (OperationCanceledException)
                {
                    if (!dialogClosed && !App.Current.IsExiting)
                    {
                        progressBar.Visibility = Visibility.Collapsed;
                        progressLabel.Foreground = ThemeService.Brush("TextSecondaryBrush");
                        progressLabel.Text = UiText.Get("已取消更新。");
                    }
                }
                catch (System.ComponentModel.Win32Exception ex) when (AppUpdateService.IsUacCancelledException(ex))
                {
                    if (!dialogClosed && !App.Current.IsExiting)
                    {
                        progressBar.Visibility = Visibility.Collapsed;
                        progressLabel.Foreground = ThemeService.Brush("TextSecondaryBrush");
                        progressLabel.Text = AppUpdateService.FormatUpdateFailureMessage(ex, out _);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!dialogClosed && !App.Current.IsExiting)
                    {
                        progressBar.Visibility = Visibility.Collapsed;
                        string msg = AppUpdateService.FormatUpdateFailureMessage(ex, out bool isUserCancelled);
                        progressLabel.Foreground = ThemeService.Brush(isUserCancelled ? "TextSecondaryBrush" : "ErrorBrush");
                        progressLabel.Text = msg;
                    }
                }
                finally
                {
                    updating = false;
                    if (!dialogClosed && !App.Current.IsExiting)
                    {
                        checkButton.IsEnabled = true;
                        if (activeRelease is not null)
                        {
                            oneClickUpdateBtn.IsEnabled = (installMode == AppInstallMode.Installed && activeRelease.HasInstallerPayload)
                                || activeRelease.HasPortablePayload;
                        }
                    }
                }
            };

            copyDiagBtn.Click += (_, _) =>
            {
                try
                {
                    string report = BuildSanitizedDiagnosticsReport();
                    var pkg = new DataPackage();
                    pkg.SetText(report);
                    Clipboard.SetContent(pkg);
                    Clipboard.Flush();
                    diagStatusText.Foreground = ThemeService.Brush("PrimaryBrush");
                    diagStatusText.Text = UiText.Get("已复制脱敏诊断信息到剪贴板。");
                    diagStatusText.Visibility = Visibility.Visible;
                    ShowToastNotification(UiText.Get("诊断信息"), UiText.Get("已复制脱敏诊断信息到剪贴板。"));
                }
                catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
                {
                    diagStatusText.Foreground = ThemeService.Brush("ErrorBrush");
                    diagStatusText.Text = UiText.Format($"复制诊断信息失败：{ex.Message}");
                    diagStatusText.Visibility = Visibility.Visible;
                }
            };

            exportDiagBtn.Click += async (_, _) =>
            {
                try
                {
                    var picker = new FileSavePicker
                    {
                        SuggestedFileName = $"WallArchivist-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}"
                    };
                    picker.FileTypeChoices.Add(UiText.Get("文本文件"), [".txt"]);
                    InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
                    var file = await picker.PickSaveFileAsync();
                    if (file is null || dialogClosed) return;

                    string report = BuildSanitizedDiagnosticsReport();
                    await File.WriteAllTextAsync(file.Path, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    if (dialogClosed) return;
                    diagStatusText.Foreground = ThemeService.Brush("PrimaryBrush");
                    diagStatusText.Text = UiText.Format($"已导出脱敏诊断报告：{file.Name}");
                    diagStatusText.Visibility = Visibility.Visible;
                    ShowToastNotification(UiText.Get("诊断信息"), UiText.Format($"已导出脱敏诊断报告：{file.Name}"));
                }
                catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
                {
                    if (!dialogClosed)
                    {
                        diagStatusText.Foreground = ThemeService.Brush("ErrorBrush");
                        diagStatusText.Text = UiText.Format($"导出诊断报告失败：{ex.Message}");
                        diagStatusText.Visibility = Visibility.Visible;
                    }
                }
            };

            var dialog = new ContentDialog
            {
                Title = UiText.Get("关于与更新"),
                XamlRoot = XamlRoot,
                RequestedTheme = themes.Mode,
                CloseButtonText = UiText.Get("关闭"),
                DefaultButton = ContentDialogButton.Close,
                Content = new ScrollViewer
                {
                    Content = body,
                    MaxHeight = Math.Max(260, XamlRoot.Size.Height - 220),
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                }
            };
            FitBatchDialog(dialog);
            dialog.Closed += (_, _) =>
            {
                dialogClosed = true;
                opCts?.Cancel();
                opCts?.Dispose();
                opCts = null;
            };

            if (_cachedLatestRelease is { } cached && cached.Version > currentVer)
            {
                statusText.Text = UiText.Format($"发现新版本 {cached.TagName}");
                statusText.Foreground = ThemeService.Brush("PrimaryBrush");
                RenderRelease(cached);
            }
            else if (autoCheckImmediately)
            {
                dialog.Opened += async (_, _) => await RunCheckAsync();
            }

            try
            {
                await TryShowContentDialogAsync(dialog);
            }
            catch (COMException ex)
            {
                System.Diagnostics.Debug.WriteLine($"Could not open update dialog: {ex.Message}");
            }
        }
        finally
        {
            opCts?.Cancel();
            opCts?.Dispose();
            _showingUpdateDialog = false;
        }
    }

    private string BuildSanitizedDiagnosticsReport()
    {
        var monitorService = App.Current.Services.GetService(typeof(IMonitorService)) as IMonitorService;
        var rawMonitors = monitorService?.GetAllMonitors() ?? [];
        var monitorSnapshots = new List<DiagnosticsMonitorSnapshot>(rawMonitors.Count);
        for (int i = 0; i < rawMonitors.Count; i++)
        {
            var m = rawMonitors[i];
            monitorSnapshots.Add(DiagnosticsExporter.CreateMonitorSnapshot(
                index: i + 1,
                x: m.Bounds.X,
                y: m.Bounds.Y,
                width: m.Bounds.Width,
                height: m.Bounds.Height,
                isPrimary: m.IsPrimary));
        }

        var snapshot = DiagnosticsExporter.CaptureSnapshot(
            libraryWallpaperCount: ViewModel.LibraryCount,
            monitors: monitorSnapshots,
            settings: ThemeService.Active.Current);
        return DiagnosticsExporter.BuildReport(snapshot);
    }
}
