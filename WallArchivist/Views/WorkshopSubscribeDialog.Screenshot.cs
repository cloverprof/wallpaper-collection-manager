using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed partial class WorkshopSubscribeDialog
{
    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"
    };

    private sealed class LiveWorkshopGateway(
        string? engineExecutable,
        MainViewModel viewModel,
        Func<string, CancellationToken, Task<byte[]?>> downloadPreview) : IWorkshopSearchGateway
    {
        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
            IReadOnlyList<string> queries, int maxPerQuery, WorkshopSearchSort sort, string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter, IProgress<string>? progress, CancellationToken ct) =>
            WorkshopSubscriptions.BatchSearchGroupedAsync(
                engineExecutable, queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, ct);

        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            WorkshopSubscriptions.SearchWorkshopAsync(engineExecutable, query, sort, requiredTypeTag, ratingFilter, page, ct);

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            IProgress<string>? progress, CancellationToken ct) =>
            WorkshopSubscriptions.QueryItemsByIdsAsync(engineExecutable, ids, expandCollections, progress, ct);

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            downloadPreview(previewUrl, ct);

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            ScreenshotOcrService.DecodeImageBytesAsync(encodedBytes, ct);

        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            WorkshopSubscriptions.SubscribeAsync(engineExecutable, ids, expandCollections, triggerDownload, progress, ct);

        public bool IsLocallyInstalled(ulong workshopId) =>
            viewModel.FindInstalledWallpaperByWorkshopId(workshopId) is not null;

        public string? GetCachedAuthorName(ulong ownerSteamId) =>
            viewModel.CachedWorkshopAuthorName(ownerSteamId);
    }

    private readonly Button _pasteScreenshotButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _pickScreenshotsButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _batchSearchScreenshotsButton = new() { Height = 32, Padding = new Thickness(14, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), IsEnabled = false };
    private readonly Button _cancelScreenshotOpButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed };
    private readonly Button _clearScreenshotsButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), IsEnabled = false };
    private readonly TextBlock _screenshotHintText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Border _ocrWarningBanner = new()
    {
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 6, 10, 6),
        BorderThickness = new Thickness(1),
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _ocrWarningText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Border _unmatchedAlertBanner = new()
    {
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 8, 10, 8),
        BorderThickness = new Thickness(1),
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _unmatchedAlertText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Button _copyCollageButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };
    private readonly Button _saveCollageButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };
    private readonly Button _copyUnmatchedTextButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };

    private const int MaxSourceCoverBitmaps = 24;
    private ScreenshotImportCoordinator? _screenshotCoordinator;
    private readonly Dictionary<string, BitmapImage> _sourceCoverBitmaps = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _sourceCoverLru = new();
    private readonly Dictionary<string, LinkedListNode<string>> _sourceCoverLruNodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<(WallpaperInfo Wallpaper, float VisualScore)>> _localMatchResults = new(StringComparer.Ordinal);
    private readonly List<(Control Control, bool CanEnableWhenIdle)> _screenshotRowControls = [];
    private readonly List<Border> _screenshotCardBorders = [];
    private FrameworkElement? _screenshotToolbarHost;
    private CancellationTokenSource _screenshotRenderCts = new();
    private DispatcherTimer? _screenshotRedrawTimer;
    private bool _screenshotRedrawPending;
    private bool _screenshotInputBusy;
    private bool _ocrProbed;

    private ScreenshotImportCoordinator EnsureScreenshotCoordinator()
    {
        if (_screenshotCoordinator is null)
        {
            _screenshotCoordinator = new ScreenshotImportCoordinator(
                new LiveWorkshopGateway(_engineExecutable, _viewModel, DownloadPreviewBytesAsync));
        }
        _screenshotCoordinator.SetFilter(BuildActiveCandidateFilter());
        return _screenshotCoordinator;
    }

    private static StackPanel MakeScreenshotButtonContent(string glyph, string label, bool semiBold = false) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            new FontIcon { Glyph = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock
            {
                Text = label,
                FontSize = 12,
                FontWeight = semiBold ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            }
        }
    };

    private static void ApplyGlassToolbarButtonStyle(Button button)
    {
        ApplyButtonStyle(button, "GlassCompactButtonStyle");
        button.Height = 32;
        button.Padding = new Thickness(12, 0, 12, 0);
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.CornerRadius = new CornerRadius(6);
    }

    private void InitializeScreenshotControls()
    {
        _pasteScreenshotButton.Content = MakeScreenshotButtonContent("\uE77F", UiText.Get("粘贴截图 (Ctrl+V)"));
        _pickScreenshotsButton.Content = MakeScreenshotButtonContent("\uE8B9", UiText.Get("选择本地图片…"));
        _batchSearchScreenshotsButton.Content = MakeScreenshotButtonContent("\uE721", UiText.Get("批量搜索"), semiBold: true);
        _cancelScreenshotOpButton.Content = MakeScreenshotButtonContent("\uE711", UiText.Get("取消"));
        _clearScreenshotsButton.Content = MakeScreenshotButtonContent("\uE74D", UiText.Get("清空截图"));

        ApplyGlassToolbarButtonStyle(_pasteScreenshotButton);
        ApplyGlassToolbarButtonStyle(_pickScreenshotsButton);
        ApplyButtonStyle(_batchSearchScreenshotsButton, "GlassPrimaryButtonStyle");
        ApplyGlassToolbarButtonStyle(_cancelScreenshotOpButton);
        ApplyGlassToolbarButtonStyle(_clearScreenshotsButton);

        ToolTipService.SetToolTip(_pasteScreenshotButton, UiText.Get("从剪贴板读取截图并立即本地拆卡识别；继续粘贴会追加并保留前面已确认的结果。"));
        ToolTipService.SetToolTip(_pickScreenshotsButton, UiText.Get("选择一张或多张本地截图（PNG / JPG / WebP / BMP）并追加到识别列表。"));
        ToolTipService.SetToolTip(_batchSearchScreenshotsButton, UiText.Get("核对识别出的封面与搜索词后，向 Steam 创意工坊发送必要的搜索词或工坊 ID 并按封面比对候选。"));
        ToolTipService.SetToolTip(_cancelScreenshotOpButton, UiText.Get("中止当前正在进行的识别或搜索请求。"));
        ToolTipService.SetToolTip(_clearScreenshotsButton, UiText.Get("清空当前所有截图识别卡片与选择。"));

        _screenshotHintText.Text = UiText.Get("在窗口任意位置按 Ctrl+V 粘贴 B 站等壁纸分享截图（文本输入框仍照常粘贴文本）。先本地识别核对，点“批量搜索”后再查询 Steam。");
        _screenshotHintText.Foreground = _secondaryBrush;

        _ocrWarningBanner.Background = _warningBannerBgBrush;
        _ocrWarningBanner.BorderBrush = _warningBannerBorderBrush;
        _ocrWarningBanner.Child = _ocrWarningText;

        _copyCollageButton.Content = UiText.Get("复制未匹配拼图给 AI");
        _saveCollageButton.Content = UiText.Get("保存拼图 + 失败清单…");
        _copyUnmatchedTextButton.Content = UiText.Get("复制失败清单与提示词");
        ApplyButtonStyle(_copyCollageButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_saveCollageButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_copyUnmatchedTextButton, "GlassCompactButtonStyle");
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_unmatchedAlertText, FontNumeralAlignment.Tabular);
        ToolTipService.SetToolTip(_copyCollageButton, UiText.Get("把所有未自动匹配或识别失败的壁纸封面拼成一张带编号的大图复制到剪贴板，直接粘贴发给你的 AI 识图。"));
        ToolTipService.SetToolTip(_saveCollageButton, UiText.Get("将未匹配壁纸拼图 PNG 与配套编号文字清单保存到本地。"));
        ToolTipService.SetToolTip(_copyUnmatchedTextButton, UiText.Get("复制带编号与失败原因的文字清单和 AI 搜词提示词到剪贴板。"));

        _unmatchedAlertBanner.Background = _alertBannerBgBrush;
        _unmatchedAlertBanner.BorderBrush = _alertBannerBorderBrush;
        var alertStack = new StackPanel { Spacing = 6 };
        alertStack.Children.Add(_unmatchedAlertText);
        var alertBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        alertBtns.Children.Add(_copyCollageButton);
        alertBtns.Children.Add(_saveCollageButton);
        alertBtns.Children.Add(_copyUnmatchedTextButton);
        alertStack.Children.Add(alertBtns);
        _unmatchedAlertBanner.Child = alertStack;
    }

    private void BuildScreenshotPanel(bool narrow)
    {
        if (narrow)
        {
            var rowsStack = new StackPanel { Spacing = 6 };
            var row1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row1.Children.Add(_pasteScreenshotButton);
            row1.Children.Add(_pickScreenshotsButton);
            var row2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row2.Children.Add(_batchSearchScreenshotsButton);
            row2.Children.Add(_cancelScreenshotOpButton);
            row2.Children.Add(_clearScreenshotsButton);
            rowsStack.Children.Add(row1);
            rowsStack.Children.Add(row2);
            _screenshotToolbarHost = rowsStack;
            _screenshotPanel.Children.Add(rowsStack);
        }
        else
        {
            var toolRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            toolRow.Children.Add(_pasteScreenshotButton);
            toolRow.Children.Add(_pickScreenshotsButton);
            toolRow.Children.Add(_batchSearchScreenshotsButton);
            toolRow.Children.Add(_cancelScreenshotOpButton);
            toolRow.Children.Add(_clearScreenshotsButton);
            _screenshotToolbarHost = toolRow;
            _screenshotPanel.Children.Add(toolRow);
        }

        _screenshotPanel.Children.Add(_screenshotHintText);
        _screenshotPanel.Children.Add(_ocrWarningBanner);
        _screenshotPanel.Children.Add(_unmatchedAlertBanner);
    }

    private void WireScreenshotEvents()
    {
        _pasteScreenshotButton.Click += async (_, _) => await PasteScreenshotFromClipboardAsync(invokedFromShortcut: false);
        _pickScreenshotsButton.Click += async (_, _) => await PickScreenshotFilesAsync();
        _batchSearchScreenshotsButton.Click += async (_, _) => await RunBatchScreenshotSearchAsync();
        _cancelScreenshotOpButton.Click += (_, _) => CancelActiveScreenshotOperation();
        _clearScreenshotsButton.Click += (_, _) => ClearAllScreenshots();
        _copyCollageButton.Click += async (_, _) => await CopyUnmatchedCollageToClipboardAsync();
        _saveCollageButton.Click += async (_, _) => await SaveUnmatchedCollageAndReportAsync();
        _copyUnmatchedTextButton.Click += (_, _) => CopyUnmatchedReportTextToClipboard();

        // Intercept Ctrl+V at dialog level: images trigger screenshot recognition automatically,
        // while text paste inside TextBoxes stays completely untouched.
        PreviewKeyDown += OnDialogPreviewKeyDown;
    }

    private void CleanupScreenshotOnClose()
    {
        PreviewKeyDown -= OnDialogPreviewKeyDown;
        if (_screenshotRedrawTimer is not null)
        {
            _screenshotRedrawTimer.Stop();
            _screenshotRedrawTimer.Tick -= OnScreenshotRedrawTimerTick;
            _screenshotRedrawTimer = null;
        }
        _screenshotRedrawPending = false;
        try { _screenshotRenderCts.Cancel(); }
        catch (ObjectDisposedException) { }
        _screenshotRenderCts.Dispose();
        _screenshotRowControls.Clear();
        _screenshotCardBorders.Clear();
        ClearSourceCoverBitmaps();
        _localMatchResults.Clear();
        _screenshotCoordinator?.Dispose();
        _screenshotCoordinator = null;
    }

    private void OnScreenshotRedrawTimerTick(object? sender, object e)
    {
        _screenshotRedrawTimer?.Stop();
        if (_dialogClosed || !_screenshotRedrawPending) return;
        _screenshotRedrawPending = false;
        RenderScreenshotGroups();
        UpdateSelectionSummary();
    }

    private void ScheduleScreenshotRedraw()
    {
        if (_dialogClosed || !_isScreenshotMode) return;
        _screenshotRedrawPending = true;
        if (_screenshotRedrawTimer is null)
        {
            _screenshotRedrawTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _screenshotRedrawTimer.Tick += OnScreenshotRedrawTimerTick;
        }
        if (!_screenshotRedrawTimer.IsEnabled)
            _screenshotRedrawTimer.Start();
    }

    private void SetScreenshotBusy(bool busy)
    {
        if (_dialogClosed) return;
        int activeCount = _screenshotCoordinator?.Cards.Count(c => !c.IsSkipped) ?? 0;
        bool hasCards = (_screenshotCoordinator?.Cards.Count ?? 0) > 0;
        _pasteScreenshotButton.IsEnabled = !busy;
        _pickScreenshotsButton.IsEnabled = !busy;
        _batchSearchScreenshotsButton.IsEnabled = !busy && activeCount > 0;
        _clearScreenshotsButton.IsEnabled = !busy && hasCards;
        _copyCollageButton.IsEnabled = !busy;
        _saveCollageButton.IsEnabled = !busy;
        _copyUnmatchedTextButton.IsEnabled = !busy;
        _cancelScreenshotOpButton.Visibility = busy && _isScreenshotMode ? Visibility.Visible : Visibility.Collapsed;
        _cancelScreenshotOpButton.IsEnabled = busy;
        foreach (var (control, canEnableWhenIdle) in _screenshotRowControls)
            control.IsEnabled = !busy && canEnableWhenIdle;
    }

    private void CancelActiveScreenshotOperation()
    {
        try { _activeOpCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        ShowStatus(UiText.Get("已取消当前操作，保留已有识别与选择。"));
    }

    private async void OnDialogPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.V) return;
        var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if ((ctrlState & CoreVirtualKeyStates.Down) == 0) return;

        bool focusedInTextBox = FocusManager.GetFocusedElement(XamlRoot) is TextBox;

        try
        {
            var data = Clipboard.GetContent();
            bool hasBitmap = data.Contains(StandardDataFormats.Bitmap);
            bool hasImageFiles = false;
            if (!hasBitmap && data.Contains(StandardDataFormats.StorageItems))
            {
                var items = await data.GetStorageItemsAsync();
                hasImageFiles = items.OfType<StorageFile>()
                    .Any(f => SupportedImageExtensions.Contains(Path.GetExtension(f.Name)));
            }

            if (hasBitmap || hasImageFiles)
            {
                e.Handled = true;
                if (_isBusy) return;
                SwitchMode(DialogMode.Screenshot);
                await PasteScreenshotFromClipboardAsync(invokedFromShortcut: true);
                return;
            }

            // Clipboard has text (not an image): NEVER hijack TextBox paste!
            if (focusedInTextBox) return;

            if (_isScreenshotMode && data.Contains(StandardDataFormats.Text))
            {
                ShowStatus(UiText.Get("剪贴板当前是文本内容，可直接点击某行搜索框粘贴，或切到“按名称搜索”/“批量链接”标签。"));
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"Clipboard probe failed: {ex.GetType().Name}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Clipboard key handler failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task PasteScreenshotFromClipboardAsync(bool invokedFromShortcut)
    {
        if (_isBusy || _screenshotInputBusy || _dialogClosed) return;
        _screenshotInputBusy = true;
        try
        {
            var data = Clipboard.GetContent();
            if (data.Contains(StandardDataFormats.Bitmap))
            {
                var ct = _dialogLifetimeCts.Token;
                var streamRef = await data.GetBitmapAsync();
                if (_dialogClosed || ct.IsCancellationRequested) return;
                using var stream = await streamRef.OpenReadAsync();
                if (_dialogClosed || ct.IsCancellationRequested) return;
                var decoded = await ScreenshotOcrService.DecodeImageStreamAsync(stream, ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;
                if (decoded is null)
                {
                    ShowStatus(UiText.Get("无法读取剪贴板中的图片内容，请重新截图后再试。"));
                    return;
                }
                await ProcessDecodedScreenshotsAsync([(UiText.Get("剪贴板截图"), decoded)]);
                return;
            }

            if (data.Contains(StandardDataFormats.StorageItems))
            {
                var items = await data.GetStorageItemsAsync();
                if (_dialogClosed) return;
                var imageFiles = items.OfType<StorageFile>()
                    .Where(f => SupportedImageExtensions.Contains(Path.GetExtension(f.Name)))
                    .ToArray();
                if (imageFiles.Length > 0)
                {
                    await LoadImageFilesAsync(imageFiles);
                    return;
                }
            }

            if (!invokedFromShortcut && !_dialogClosed)
            {
                ShowStatus(data.Contains(StandardDataFormats.Text)
                    ? UiText.Get("剪贴板当前为文本而非图片。请截图后再粘贴，或切到“批量链接 / 合集订阅”粘贴文本。")
                    : UiText.Get("剪贴板中没有图片内容。"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
        {
            if (!_dialogClosed)
                ShowStatus(UiText.Format($"无法读取剪贴板图片。{ex.Message}"));
        }
        finally
        {
            _screenshotInputBusy = false;
        }
    }

    private async Task PickScreenshotFilesAsync()
    {
        if (_isBusy || _screenshotInputBusy || _dialogClosed) return;
        _screenshotInputBusy = true;
        try
        {
            var picker = new FileOpenPicker();
            foreach (string ext in SupportedImageExtensions)
                picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
            var files = await picker.PickMultipleFilesAsync();
            if (_dialogClosed || files is null || files.Count == 0) return;
            await LoadImageFilesAsync(files.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
            if (!_dialogClosed)
                ShowStatus(UiText.Format($"选择本地图片失败。{ex.Message}"));
        }
        finally
        {
            _screenshotInputBusy = false;
        }
    }

    private async Task LoadImageFilesAsync(IReadOnlyList<StorageFile> files)
    {
        if (_dialogClosed || files.Count == 0) return;
        var ct = _dialogLifetimeCts.Token;
        int cappedCount = Math.Min(files.Count, ScreenshotOcrService.MaxBatchImageFiles);
        bool truncated = files.Count > cappedCount;
        int skippedTooLarge = 0;

        var decodedList = new List<(string Label, DecodedImageBuffer Image)>(cappedCount);
        try
        {
            for (int i = 0; i < cappedCount; i++)
            {
                if (_dialogClosed || ct.IsCancellationRequested) return;
                var file = files[i];
                if (!string.IsNullOrWhiteSpace(file.Path))
                {
                    try
                    {
                        var fi = new FileInfo(file.Path);
                        if (fi.Exists && fi.Length > ScreenshotOcrService.MaxImageFileBytes)
                        {
                            skippedTooLarge++;
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        continue;
                    }
                }

                var decoded = await ScreenshotOcrService.DecodeImageFileAsync(file.Path, ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;
                if (decoded is not null)
                    decodedList.Add((file.Name, decoded));
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_dialogClosed || ct.IsCancellationRequested) return;
        if (decodedList.Count == 0)
        {
            ShowStatus(skippedTooLarge > 0
                ? UiText.Get("部分或全部图片超过 32 MB 体积上限，已自动跳过。")
                : UiText.Get("所选文件均无法作为图片读取。"));
            return;
        }

        await ProcessDecodedScreenshotsAsync(decodedList);
        if (!_dialogClosed && (truncated || skippedTooLarge > 0))
        {
            string note = truncated && skippedTooLarge > 0
                ? UiText.Get("已达到单次最多 16 张截图上限，仅加载前 16 张。") + " " + UiText.Get("部分或全部图片超过 32 MB 体积上限，已自动跳过。")
                : truncated
                    ? UiText.Get("已达到单次最多 16 张截图上限，仅加载前 16 张。")
                    : UiText.Get("部分或全部图片超过 32 MB 体积上限，已自动跳过。");
            ShowStatus(string.IsNullOrWhiteSpace(_statusText.Text) ? note : $"{_statusText.Text} {note}");
        }
    }

    private async Task ProcessDecodedScreenshotsAsync(IReadOnlyList<(string Label, DecodedImageBuffer Image)> images)
    {
        if (_isBusy || _dialogClosed) return;
        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        var coord = EnsureScreenshotCoordinator();
        try
        {
            int imgCount = images.Count;
            SetBusy(true, UiText.Format($"正在本地识别 {imgCount:N0} 张截图（不上传图片、不发 Steam 请求）…"));

            int totalNewCards = 0;
            OcrAvailabilityStatus? latestOcrStatus = null;

            foreach (var (label, image) in images)
            {
                ct.ThrowIfCancellationRequested();
                var recognized = await Task.Run(() => ScreenshotOcrService.RecognizeScreenshotAsync(image, label, ct), ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;
                latestOcrStatus = recognized.OcrStatus;

                var added = coord.AppendRecognizedBatch(label, recognized.Cards);
                totalNewCards += added.Count;

                // Encode cropped covers into BitmapImages for smooth UI display
                foreach (var card in added)
                {
                    if (_dialogClosed || ct.IsCancellationRequested) return;
                    if (card.CoverBgra.Length > 0 && card.CoverWidth > 0 && card.CoverHeight > 0)
                    {
                        byte[] pngBytes = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(card.CoverBgra, card.CoverWidth, card.CoverHeight);
                        if (_dialogClosed || ct.IsCancellationRequested) return;
                        if (pngBytes.Length > 0)
                        {
                            using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(pngBytes);
                            if (_dialogClosed || ct.IsCancellationRequested) return;
                            var bmp = new BitmapImage { DecodePixelHeight = 140, DecodePixelType = DecodePixelType.Physical };
                            await bmp.SetSourceAsync(ras);
                            if (_dialogClosed || ct.IsCancellationRequested) return;
                            CacheSourceCoverBitmap(card.Key, bmp);
                        }
                    }
                }
            }

            if (_dialogClosed || ct.IsCancellationRequested) return;
            if (latestOcrStatus is not null)
                UpdateOcrBanner(latestOcrStatus);

            RenderScreenshotGroups();
            UpdateSelectionSummary();

            int allCards = coord.Cards.Count;
            ShowStatus(totalNewCards > 0
                ? UiText.Format($"本次本地拆出 {totalNewCards:N0} 张卡片（当前共 {allCards:N0} 张）。请核对封面与搜索词，再点“批量搜索”。")
                : UiText.Get("未在截图中定位到可识别的卡片，请尝试截取完整卡片区域。"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(UiText.Format($"本地识别截图失败。{ex.Message}"));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private void UpdateOcrBanner(OcrAvailabilityStatus status)
    {
        _ocrProbed = true;
        if (!string.IsNullOrWhiteSpace(status.WarningMessage))
        {
            _ocrWarningText.Text = status.WarningMessage;
            _ocrWarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            _ocrWarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void CacheSourceCoverBitmap(string key, BitmapImage bitmap)
    {
        if (_sourceCoverLruNodes.TryGetValue(key, out var existingNode))
        {
            _sourceCoverLru.Remove(existingNode);
            _sourceCoverLruNodes.Remove(key);
        }
        while (_sourceCoverBitmaps.Count >= MaxSourceCoverBitmaps && _sourceCoverLru.First is { } oldest)
        {
            string evictKey = oldest.Value;
            _sourceCoverLru.RemoveFirst();
            _sourceCoverLruNodes.Remove(evictKey);
            _sourceCoverBitmaps.Remove(evictKey);
        }
        var node = _sourceCoverLru.AddLast(key);
        _sourceCoverLruNodes[key] = node;
        _sourceCoverBitmaps[key] = bitmap;
    }

    private void RemoveSourceCoverBitmap(string key)
    {
        if (_sourceCoverLruNodes.TryGetValue(key, out var node))
        {
            _sourceCoverLru.Remove(node);
            _sourceCoverLruNodes.Remove(key);
        }
        _sourceCoverBitmaps.Remove(key);
    }

    private void ClearSourceCoverBitmaps()
    {
        _sourceCoverBitmaps.Clear();
        _sourceCoverLru.Clear();
        _sourceCoverLruNodes.Clear();
    }

    private void ClearAllScreenshots()
    {
        _screenshotCoordinator?.ClearAll();
        ClearSourceCoverBitmaps();
        _localMatchResults.Clear();
        RenderScreenshotGroups();
        UpdateSelectionSummary();
        ShowStatus(UiText.Get("已清空截图识别列表。"));
    }

    private async Task RunBatchScreenshotSearchAsync()
    {
        if (_isBusy || _screenshotCoordinator is null) return;
        var targets = _screenshotCoordinator.Cards.Where(c => !c.IsSkipped).ToArray();
        if (targets.Length == 0)
        {
            ShowStatus(UiText.Get("没有可搜索的卡片（全部已跳过或列表为空）。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        var filter = BuildActiveCandidateFilter();
        _screenshotCoordinator.SetFilter(filter);
        var sort = (_sortBox.SelectedItem as SortChoice)?.Sort ?? WorkshopSearchSort.Relevance;
        string? typeTag = filter.SingleRequiredTypeTag;

        try
        {
            int count = targets.Length;
            SetBusy(true, UiText.Format($"正在为 {count:N0} 张卡片搜索工坊并比对封面…"));
            var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });

            await _screenshotCoordinator.SearchCardsAsync(
                targets,
                sort,
                typeTag,
                _ratingFilter,
                maxCandidatesPerCard: 4,
                progress,
                onCardUpdated: _ => DispatcherQueue.TryEnqueue(ScheduleScreenshotRedraw),
                ct);

            if (_dialogClosed || ct.IsCancellationRequested) return;
            _screenshotRedrawTimer?.Stop();
            _screenshotRedrawPending = false;
            RenderScreenshotGroups();
            UpdateSelectionSummary();

            var summary = _screenshotCoordinator.BuildSummary();
            int highCount = targets.Count(c => c.TopConfidence == ScreenshotMatchConfidence.High);
            int revCount = summary.NeedsReviewCount;
            ShowStatus(UiText.Format($"批量搜索与封面比对完成：高可信 {highCount:N0} 项，待确认 {revCount:N0} 项。核对无误后再点“订阅并下载所选”。"));
        }
        catch (OperationCanceledException)
        {
            if (!_dialogClosed)
            {
                RenderScreenshotGroups();
                UpdateSelectionSummary();
            }
        }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task RetrySingleScreenshotCardAsync(ScreenshotSourceCard card)
    {
        if (_isBusy || _dialogClosed || _screenshotCoordinator is null) return;
        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        var filter = BuildActiveCandidateFilter();
        _screenshotCoordinator.SetFilter(filter);
        var sort = (_sortBox.SelectedItem as SortChoice)?.Sort ?? WorkshopSearchSort.Relevance;
        string? typeTag = filter.SingleRequiredTypeTag;

        try
        {
            card.IsSkipped = false;
            string term = card.EditableQuery;
            SetBusy(true, string.IsNullOrWhiteSpace(term)
                ? UiText.Get("正在重搜当前卡片…")
                : UiText.Format($"正在重搜「{term}」并比对封面…"));
            await _screenshotCoordinator.SearchSingleCardAsync(card, sort, typeTag, _ratingFilter, maxCandidatesPerCard: 5, ct);
            if (_dialogClosed || ct.IsCancellationRequested) return;
            RenderScreenshotGroups();
            UpdateSelectionSummary();

            int found = card.Candidates.Count;
            ShowStatus(found > 0
                ? UiText.Format($"重搜完成：返回 {found:N0} 个候选并已按封面排序。")
                : UiText.Get("工坊未返回匹配结果，可尝试缩短关键词后再试。"));
        }
        catch (OperationCanceledException)
        {
            if (!_dialogClosed)
            {
                RenderScreenshotGroups();
                UpdateSelectionSummary();
            }
        }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task MatchCardAgainstLocalLibraryAsync(ScreenshotSourceCard card)
    {
        if (_isBusy || _dialogClosed || _screenshotCoordinator is null) return;
        if (card.CoverProfile is null)
        {
            ShowStatus(UiText.Get("该卡片缺少有效封面，无法与本地壁纸库预览比对。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            SetBusy(true, UiText.Get("正在与本地已入库壁纸预览进行视觉比对（不联网、不反搜工坊）…"));
            var allLocal = _viewModel.AllWallpapersSnapshot;
            var matches = await _screenshotCoordinator.MatchAgainstLocalLibraryAsync(
                card,
                allLocal,
                (path, token) => ScreenshotOcrService.DecodeImageFileAsync(path, token),
                maxMatches: 4,
                ct);
            if (_dialogClosed || ct.IsCancellationRequested) return;
            _localMatchResults[card.Key] = matches;
            RenderScreenshotGroups();
            int hitCount = matches.Count;
            ShowStatus(hitCount > 0
                ? UiText.Format($"本地壁纸库中找到 {hitCount:N0} 张相似预览图（仅比对本地已入库壁纸，不代表全工坊以图搜图）。")
                : UiText.Get("本地壁纸库中未找到相似预览图，可在左侧输入关键词搜索 Steam 工坊。"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(UiText.Format($"本地预览比对失败。{ex.Message}"));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private void SelectAllHighConfidenceScreenshot()
    {
        if (_screenshotCoordinator is null) return;
        int count = _screenshotCoordinator.SelectAllHighConfidence();
        RenderScreenshotGroups();
        UpdateSelectionSummary();
        ShowStatus(count > 0
            ? UiText.Format($"已勾选 {count:N0} 个高可信来源的首选壁纸（已自动跳过已入库、已订阅与待确认项）。")
            : UiText.Get("当前没有可自动勾选的未订阅高可信项，请人工核对候选项。"));
    }

    private void ClearScreenshotSelections()
    {
        _screenshotCoordinator?.ClearSelections();
        RenderScreenshotGroups();
        UpdateSelectionSummary();
    }

    private async Task SubscribeScreenshotSelectedAsync()
    {
        if (_isBusy || _dialogClosed || _screenshotCoordinator is null) return;
        var summary = _screenshotCoordinator.BuildSummary();
        if (summary.WillSubscribeIds.Length == 0)
        {
            ShowStatus(UiText.Get("当前没有需要新增订阅的壁纸。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            int count = summary.WillSubscribeIds.Length;
            SetBusy(true, UiText.Format($"正在提交 {count:N0} 张去重后的工坊订阅并触发下载…"));
            await ExecuteSubscribeIdsAsync(summary.WillSubscribeIds, expandCollections: false, singleAutoApply: false, ct);
            if (_dialogClosed || ct.IsCancellationRequested) return;
            RefreshScreenshotCandidateStates();
            UpdateSelectionSummary();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private void RefreshScreenshotCandidateStates()
    {
        if (!_isScreenshotMode) return;
        RenderScreenshotGroups();
        UpdateSelectionSummary();
    }

    private void UpdateScreenshotSelectionSummary()
    {
        if (_screenshotCoordinator is null || _screenshotCoordinator.Cards.Count == 0)
        {
            _selectionSummaryText.Text = UiText.Get("尚未导入截图");
            _subscribeSelectedButton.Content = UiText.Get("订阅并下载所选");
            _subscribeSelectedButton.IsEnabled = false;
            return;
        }

        var s = _screenshotCoordinator.BuildSummary();
        int selGroups = s.SelectedGroups;
        int unique = s.UniqueSelectedCount;
        int owned = s.AlreadyInstalledOrSubscribedCount;
        int review = s.NeedsReviewCount;
        int willNew = s.WillSubscribeCount;

        string baseSummary = selGroups != unique
            ? UiText.Format($"已选 {selGroups:N0} 来源（去重 {unique:N0} 张） · 已入库/订阅 {owned:N0} · 待确认 {review:N0} · 将新增 {willNew:N0}")
            : UiText.Format($"已选 {unique:N0} · 已入库/订阅 {owned:N0} · 待确认 {review:N0} · 将新增 {willNew:N0}");

        if (s.EstimatedDownloadBytes > 0 && willNew > 0)
        {
            string sizeStr = WallpaperDiskSize.FormatCompact(s.EstimatedDownloadBytes);
            _selectionSummaryText.Text = $"{baseSummary} · {sizeStr}";
        }
        else
        {
            _selectionSummaryText.Text = baseSummary;
        }

        _subscribeSelectedButton.Content = willNew > 0
            ? UiText.Format($"订阅并下载所选（{willNew:N0}）")
            : UiText.Get("订阅并下载所选");
        _subscribeSelectedButton.IsEnabled = !_isBusy && willNew > 0;
    }

    private void RenderScreenshotGroups()
    {
        if (!_isScreenshotMode || _dialogClosed) return;

        try { _screenshotRenderCts.Cancel(); }
        catch (ObjectDisposedException) { }
        _screenshotRenderCts.Dispose();
        _screenshotRenderCts = new CancellationTokenSource();

        if (!_ocrProbed)
            UpdateOcrBanner(ScreenshotOcrService.ProbeOcrAvailability());

        _screenshotGroupsHost.Children.Clear();
        _screenshotRowControls.Clear();
        _screenshotCardBorders.Clear();
        var cards = _screenshotCoordinator?.Cards;
        if (cards is null || cards.Count == 0)
        {
            _unmatchedAlertBanner.Visibility = Visibility.Collapsed;
            _emptyHint.Visibility = Visibility.Collapsed;
            _screenshotGroupsHost.Children.Add(BuildScreenshotEmptyDropZone());
            SetScreenshotBusy(_isBusy);
            return;
        }

        _emptyHint.Visibility = Visibility.Collapsed;
        var summary = _screenshotCoordinator!.BuildSummary();
        UpdateUnmatchedAlertBanner();
        var cardBrush = _cardBrush;
        var borderBrush = _cardBorderBrush ?? _borderHairlineBrush;
        var secBrush = _secondaryBrush;
        var badgeBgBrush = _badgeBgBrush;
        var badgeFgBrush = _badgeFgBrush;
        var badgeRadius = ResolveBadgeCornerRadius();
        var previewStretch = FillPreviewStretch();
        bool narrow = (XamlRoot?.Size.Width ?? 960) < 700;

        foreach (var card in cards)
        {
            _screenshotGroupsHost.Children.Add(BuildScreenshotGroupRow(
                card, summary, cardBrush, borderBrush, secBrush, badgeBgBrush, badgeFgBrush, badgeRadius, previewStretch, narrow));
        }
        SetScreenshotBusy(_isBusy);
    }

    private Border BuildScreenshotEmptyDropZone()
    {
        var cardBrush = _cardBrush;
        var borderBrush = _cardBorderBrush ?? _borderHairlineBrush;
        var accentBrush = Application.Current.Resources.TryGetValue("PrimaryBrush", out var p) ? p as Brush : null;
        var secBrush = _secondaryBrush;

        var heading = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.Children.Add(new FontIcon
        {
            Glyph = "\uE722",
            FontSize = 20,
            Foreground = accentBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        var title = new TextBlock
        {
            Text = UiText.Get("按 Ctrl+V 粘贴截图，或拖拽图片到此处"),
            FontSize = 15,
            LineHeight = 22,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(title, 1);
        heading.Children.Add(title);
        var subtitle = new TextBlock
        {
            Text = UiText.Get("支持 PNG / JPG / WebP / BMP，先本地拆卡识别标题，核对后再批量比对工坊封面。"),
            FontSize = 12,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = secBrush
        };

        var pasteCta = new Button
        {
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Content = MakeScreenshotButtonContent("\uE77F", UiText.Get("粘贴剪贴板截图"), semiBold: true),
            IsEnabled = !_isBusy
        };
        ApplyButtonStyle(pasteCta, "GlassPrimaryButtonStyle");
        pasteCta.Click += async (_, _) => await PasteScreenshotFromClipboardAsync(invokedFromShortcut: false);
        _screenshotRowControls.Add((pasteCta, true));

        var pickCta = new Button
        {
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Content = MakeScreenshotButtonContent("\uE8B9", UiText.Get("选择本地图片…")),
            IsEnabled = !_isBusy
        };
        ApplyGlassToolbarButtonStyle(pickCta);
        pickCta.Click += async (_, _) => await PickScreenshotFilesAsync();
        _screenshotRowControls.Add((pickCta, true));

        var actions = new StackPanel
        {
            Orientation = XamlRoot.Size.Width < 480 ? Orientation.Vertical : Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { pasteCta, pickCta }
        };

        var dropZone = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = cardBrush,
            Padding = new Thickness(20, 16, 20, 16),
            Margin = new Thickness(0, 4, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxWidth = 560,
            AllowDrop = true,
            Child = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { heading, subtitle, actions }
            }
        };
        if (borderBrush is not null) dropZone.BorderBrush = borderBrush;
        _screenshotCardBorders.Add(dropZone);

        dropZone.DragOver += (_, args) =>
        {
            if (_isBusy || _dialogClosed) return;
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                args.AcceptedOperation = DataPackageOperation.Copy;
                if (accentBrush is not null) dropZone.BorderBrush = accentBrush;
            }
        };
        dropZone.DragLeave += (_, _) =>
        {
            dropZone.BorderBrush = _cardBorderBrush ?? _borderHairlineBrush;
        };
        dropZone.Drop += async (_, args) =>
        {
            dropZone.BorderBrush = _cardBorderBrush ?? _borderHairlineBrush;
            if (_isBusy || _screenshotInputBusy || _dialogClosed) return;
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                if (_dialogClosed) return;
                var imageFiles = items.OfType<StorageFile>()
                    .Where(f => SupportedImageExtensions.Contains(Path.GetExtension(f.Name)))
                    .ToArray();
                if (imageFiles.Length > 0)
                    await LoadImageFilesAsync(imageFiles);
                else
                    ShowStatus(UiText.Get("未检测到支持的图片文件（PNG / JPG / WebP / BMP / GIF）。"));
            }
            catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
            {
                if (!_dialogClosed) ShowStatus(UiText.Format($"读取拖拽图片失败。{ex.Message}"));
            }
        };
        return dropZone;
    }

    private UIElement BuildScreenshotGroupRow(
        ScreenshotSourceCard card,
        ScreenshotSelectionSummary summary,
        Brush cardBrush,
        Brush? borderBrush,
        Brush secBrush,
        Brush badgeBgBrush,
        Brush badgeFgBrush,
        CornerRadius badgeRadius,
        Stretch previewStretch,
        bool narrow)
    {
        var rowGrid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        if (narrow)
        {
            rowGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rowGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        else
        {
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(252) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        // LEFT: Original screenshot card (cover + raw OCR + editable search term + actions)
        var leftPanel = new StackPanel { Spacing = 6 };
        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        badgeRow.Children.Add(MakeOverlayPill($"#{card.BatchNumber}-{card.CardIndexInBatch}", badgeBgBrush, badgeFgBrush, badgeRadius));

        if (card.IsSkipped)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("已跳过"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ExactWorkshopId)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("工坊 ID"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("疑似合集/展示"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.TruncatedOrIncomplete)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("底部残缺"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("仅封面无标题"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }

        foreach (string spec in card.Analysis.ExtractedSpecs.Take(3))
            badgeRow.Children.Add(MakeOverlayPill(spec, badgeBgBrush, badgeFgBrush, badgeRadius));
        leftPanel.Children.Add(badgeRow);

        var coverImg = new Image
        {
            Height = 148,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (_sourceCoverBitmaps.TryGetValue(card.Key, out var srcBmp))
            coverImg.Source = srcBmp;

        var coverBtn = new Button
        {
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = cardBrush,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 148,
            Content = coverImg
        };
        ToolTipService.SetToolTip(coverBtn, UiText.Get("点击放大查看原截图封面。"));
        coverBtn.Click += (_, _) => ShowZoomComparisonFlyout(coverBtn, card, candidate: null);
        leftPanel.Children.Add(coverBtn);

        if (!string.IsNullOrWhiteSpace(card.Analysis.NormalizedText))
        {
            string rawDisplay = card.Analysis.NormalizedText;
            var rawBlock = new TextBlock
            {
                Text = UiText.Format($"原文：{rawDisplay}"),
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            rawBlock.Foreground = secBrush;
            ToolTipService.SetToolTip(rawBlock, rawDisplay);
            leftPanel.Children.Add(rawBlock);
        }

        var queryBox = new TextBox
        {
            Text = card.EditableQuery,
            PlaceholderText = UiText.Get("搜索词或工坊 ID（修改后回车重搜）…"),
            Height = 32,
            MinHeight = 30,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = !card.IsSkipped
        };
        if (Application.Current?.Resources.TryGetValue("GlassCompactTextBoxStyle", out var queryBoxStyleObj) == true
            && queryBoxStyleObj is Style queryBoxStyle)
        {
            queryBox.Style = queryBoxStyle;
        }
        queryBox.TextChanged += (_, _) =>
        {
            _screenshotCoordinator?.UpdateEditableQuery(card, queryBox.Text);
        };
        queryBox.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Enter && !_isBusy)
            {
                args.Handled = true;
                await RetrySingleScreenshotCardAsync(card);
            }
        };
        leftPanel.Children.Add(queryBox);

        var compactBtnStyle = Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var cStyleObj) == true
            ? cStyleObj as Style
            : null;
        var leftActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var retryBtn = new Button
        {
            Content = UiText.Get("重搜"),
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            IsEnabled = !_isBusy && !card.IsSkipped
        };
        if (compactBtnStyle is not null) retryBtn.Style = compactBtnStyle;
        retryBtn.Click += async (_, _) => await RetrySingleScreenshotCardAsync(card);
        _screenshotRowControls.Add((retryBtn, !card.IsSkipped));
        leftActions.Children.Add(retryBtn);

        var skipBtn = new Button
        {
            Content = card.IsSkipped ? UiText.Get("恢复") : UiText.Get("跳过"),
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            IsEnabled = !_isBusy
        };
        if (compactBtnStyle is not null) skipBtn.Style = compactBtnStyle;
        skipBtn.Click += (_, _) =>
        {
            card.IsSkipped = !card.IsSkipped;
            if (card.IsSkipped) card.SelectedCandidateId = null;
            RenderScreenshotGroups();
            UpdateSelectionSummary();
        };
        _screenshotRowControls.Add((skipBtn, true));
        leftActions.Children.Add(skipBtn);

        if (card.CoverProfile is not null && (card.Analysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle || card.Candidates.Count == 0))
        {
            var localBtn = new Button
            {
                Content = UiText.Get("比对本地库"),
                Height = 32,
                MinWidth = 0,
                Padding = new Thickness(10, 0, 10, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Style = compactBtnStyle,
                CornerRadius = new CornerRadius(6),
                IsEnabled = !_isBusy
            };
            ToolTipService.SetToolTip(localBtn, UiText.Get("与本地已入库壁纸预览图比对（不会上传图片，也不能以图反搜整个工坊）。"));
            localBtn.Click += async (_, _) => await MatchCardAgainstLocalLibraryAsync(card);
            _screenshotRowControls.Add((localBtn, true));
            leftActions.Children.Add(localBtn);
        }

        var delBtn = new Button
        {
            Content = UiText.Get("移除"),
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            IsEnabled = !_isBusy
        };
        if (compactBtnStyle is not null) delBtn.Style = compactBtnStyle;
        delBtn.Click += (_, _) =>
        {
            _screenshotCoordinator?.RemoveCard(card.Key);
            RemoveSourceCoverBitmap(card.Key);
            _localMatchResults.Remove(card.Key);
            RenderScreenshotGroups();
            UpdateSelectionSummary();
        };
        _screenshotRowControls.Add((delBtn, true));
        leftActions.Children.Add(delBtn);
        leftPanel.Children.Add(leftActions);

        // RIGHT: Candidate results for THIS source card
        var rightPanel = new StackPanel { Spacing = 6 };
        if (card.IsSkipped)
        {
            var skippedText = new TextBlock { Text = UiText.Get("已跳过此卡片，批量搜索和订阅均会忽略。"), FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap };
            skippedText.Foreground = secBrush;
            rightPanel.Children.Add(skippedText);
        }
        else if (card.SearchState == ScreenshotCardSearchState.Searching)
        {
            var searchingText = new TextBlock { Text = UiText.Get("正在搜索工坊并比对封面…"), FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap };
            searchingText.Foreground = secBrush;
            rightPanel.Children.Add(searchingText);
        }
        else if (card.SearchState == ScreenshotCardSearchState.Failed)
        {
            string err = card.ErrorMessage ?? UiText.Get("搜索失败");
            var errText = new TextBlock
            {
                Text = UiText.Format($"该行搜索失败：{err}"),
                FontSize = 12,
                LineHeight = 18,
                Foreground = ThemeService.Brush("ErrorBrush"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            rightPanel.Children.Add(errText);
        }
        else if (card.SearchState == ScreenshotCardSearchState.Pending)
        {
            var pendingText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(card.ReviewNote)
                    ? UiText.Get("待搜索：请先核对左侧原封面与搜索词，再点击上方“批量搜索”或左侧“重搜”。")
                    : card.ReviewNote,
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            pendingText.Foreground = secBrush;
            rightPanel.Children.Add(pendingText);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(card.ReviewNote))
            {
                var noteText = new TextBlock
                {
                    Text = card.ReviewNote,
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = _reviewNoteFgBrush,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                rightPanel.Children.Add(noteText);
            }

            if (card.Candidates.Count == 0)
            {
                var noResText = new TextBlock
                {
                    Text = UiText.Get("未找到匹配候选，请修改左侧搜索词后点击“重搜”。"),
                    FontSize = 12,
                    LineHeight = 18,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                noResText.Foreground = secBrush;
                rightPanel.Children.Add(noResText);
            }
            else
            {
                foreach (var cand in card.Candidates)
                {
                    rightPanel.Children.Add(BuildScreenshotCandidateRow(
                        card, cand, summary, cardBrush, borderBrush, secBrush, badgeBgBrush, badgeFgBrush, badgeRadius, previewStretch));
                }
            }
        }

        // Local library preview match results (for image-only or unmatched cards)
        if (_localMatchResults.TryGetValue(card.Key, out var localHits) && localHits.Count > 0)
        {
            var localHeader = new TextBlock
            {
                Text = UiText.Get("本地已入库相似预览："),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 0)
            };
            rightPanel.Children.Add(localHeader);
            foreach (var (wp, score) in localHits)
            {
                int pct = Math.Clamp((int)MathF.Round(score * 100f), 0, 100);
                var hitRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                string wpTitle = string.IsNullOrWhiteSpace(wp.Title) ? (wp.WorkshopId ?? "") : wp.Title;
                var hitText = new TextBlock
                {
                    Text = UiText.Format($"{wpTitle}（本地已入库 · 封面 {pct}%）"),
                    FontSize = 12,
                    IsTextSelectionEnabled = true,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(hitText, FontNumeralAlignment.Tabular);
                hitRow.Children.Add(hitText);
                if (wp.ProjectJsonPath is { Length: > 0 } pPath)
                {
                    var openDir = new Button
                    {
                        Content = UiText.Get("本地目录"),
                        Height = 32,
                        Padding = new Thickness(12, 0, 12, 0),
                        VerticalContentAlignment = VerticalAlignment.Center,
                        FontSize = 12,
                        CornerRadius = new CornerRadius(6)
                    };
                    if (compactBtnStyle is not null) openDir.Style = compactBtnStyle;
                    openDir.Click += (_, _) => WallpaperItem.OpenWallpaperLocation(pPath);
                    hitRow.Children.Add(openDir);
                }
                rightPanel.Children.Add(hitRow);
            }
        }

        rowGrid.Children.Add(leftPanel);
        if (narrow) Grid.SetRow(rightPanel, 1);
        else Grid.SetColumn(rightPanel, 1);
        rowGrid.Children.Add(rightPanel);

        var outerBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Opacity = card.IsSkipped ? 0.62 : 1.0,
            Background = cardBrush,
            Child = rowGrid
        };
        if (borderBrush is not null) outerBorder.BorderBrush = borderBrush;
        _screenshotCardBorders.Add(outerBorder);
        return outerBorder;
    }

    private void SyncScreenshotCardBorders()
    {
        var brush = _cardBorderBrush ?? _borderHairlineBrush;
        foreach (var border in _screenshotCardBorders)
            border.BorderBrush = brush;
    }

    private UIElement BuildScreenshotCandidateRow(
        ScreenshotSourceCard sourceCard,
        RankedCandidateResult cand,
        ScreenshotSelectionSummary summary,
        Brush cardBrush,
        Brush? borderBrush,
        Brush secBrush,
        Brush badgeBgBrush,
        Brush badgeFgBrush,
        CornerRadius badgeRadius,
        Stretch previewStretch)
    {
        var item = cand.Item;
        bool isSelected = sourceCard.SelectedCandidateId == item.Id;
        var installedWp = _viewModel.FindInstalledWallpaperByWorkshopId(item.Id);
        _latestStatuses.TryGetValue(item.Id, out var live);

        bool locallyInstalled = installedWp is not null;
        bool steamInstalled = live?.IsInstalled == true || item.IsInstalledOnSteam;
        bool downloading = live?.IsDownloading == true;
        bool pending = live?.IsDownloadPending == true;
        bool subscribed = live?.IsSubscribed == true || item.IsSubscribedOnSteam || _trackedDownloads.Contains(item.Id);
        bool alreadyOwned = locallyInstalled || steamInstalled || subscribed;

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var activeFilter = BuildActiveCandidateFilter();
        bool overSize = activeFilter.IsOverSizeLimit(item);
        bool typeExcluded = activeFilter.IsTypeExcluded(item);
        bool blockedByFilter = overSize || typeExcluded;

        bool canSelectCandidate = !alreadyOwned && !blockedByFilter;
        var selectCheck = new CheckBox
        {
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = isSelected,
            IsEnabled = canSelectCandidate && !_isBusy
        };
        _screenshotRowControls.Add((selectCheck, canSelectCandidate));
        ToolTipService.SetToolTip(selectCheck, alreadyOwned
            ? UiText.Get("该壁纸已入库或已订阅，批量下载会自动跳过。")
            : overSize
                ? UiText.Get("该壁纸超过当前体积上限，已自动跳过（可调大体积上限后再勾选）。")
                : typeExcluded
                    ? UiText.Get("该壁纸类型不在当前勾选的筛选类型中。")
                    : UiText.Get("每个原卡最多勾选一个候选项；再次点击可取消选择。"));
        selectCheck.Click += (_, _) =>
        {
            if (_screenshotCoordinator is null) return;
            _screenshotCoordinator.SelectCandidate(sourceCard, selectCheck.IsChecked == true ? item.Id : null);
            RenderScreenshotGroups();
            UpdateSelectionSummary();
        };

        var thumbImg = new Image
        {
            Width = 128,
            Height = 90,
            Stretch = Stretch.Uniform
        };
        if (TryGetCachedBitmap(item.Id, out var cachedBmp))
        {
            AttachCachedBitmap(item.Id, thumbImg, cachedBmp);
        }
        else
        {
            byte[]? preloaded = _screenshotCoordinator is not null &&
                _screenshotCoordinator.TryGetCachedPreviewBytes(item.Id, out var cachedBytes) && cachedBytes is { Length: > 0 }
                ? cachedBytes : null;
            _ = LoadWorkshopPreviewAsync(item, thumbImg, decodeHeight: 180, preloaded, _screenshotRenderCts.Token);
        }

        var thumbBtn = new Button
        {
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Width = 128,
            Height = 90,
            CornerRadius = new CornerRadius(6),
            Background = cardBrush,
            Content = thumbImg
        };
        ToolTipService.SetToolTip(thumbBtn, UiText.Get("点击并排放大对照原截图封面与工坊预览。"));
        thumbBtn.Click += (_, _) => ShowZoomComparisonFlyout(thumbBtn, sourceCard, cand);

        // Info stack (show full title, size, type, resolution, approval, subscriptions, author & ID upfront)
        var infoStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = item.Title,
            FontSize = 12,
            LineHeight = 18,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            IsTextSelectionEnabled = true
        };
        string detailTip = BuildItemDetailTooltip(item, locallyInstalled, subscribed, live);
        ToolTipService.SetToolTip(titleBlock, detailTip);
        infoStack.Children.Add(titleBlock);

        string authorName = _viewModel.CachedWorkshopAuthorName(item.OwnerSteamId)
            ?? (item.OwnerSteamId != 0 ? item.OwnerSteamId.ToString(CultureInfo.InvariantCulture) : "-");
        var metaParts = new List<string>();
        string typeName = LocalizedTypeName(item.WallpaperType);
        if (typeName.Length > 0) metaParts.Add(typeName);
        if (item.FileSizeBytes > 0) metaParts.Add(WallpaperDiskSize.FormatCompact(item.FileSizeBytes));
        if (!string.IsNullOrEmpty(item.Resolution)) metaParts.Add(item.Resolution);
        string ratingShort = RatingLabels.WorkshopBadge(item.Rating);
        if (ratingShort.Length > 0) metaParts.Add(ratingShort);
        if (item.ApprovalPercent > 0)
        {
            int pct = item.ApprovalPercent;
            metaParts.Add(UiText.Format($"{pct}% 好评"));
        }
        if (item.Subscriptions > 0)
        {
            string subStr = FormatCompactCount(item.Subscriptions);
            metaParts.Add(UiText.Format($"{subStr} 订阅"));
        }
        metaParts.Add(UiText.Format($"作者：{authorName}"));
        metaParts.Add($"ID {item.Id}");

        var metaBlock = new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 12,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(metaBlock, FontNumeralAlignment.Tabular);
        metaBlock.Foreground = secBrush;
        infoStack.Children.Add(metaBlock);

        var pillRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        // Status pill (unified CoverBadge token)
        if (locallyInstalled || (steamInstalled && !downloading && !pending))
            pillRow.Children.Add(MakeOverlayPill(UiText.Get("已入库"), badgeBgBrush, badgeFgBrush, badgeRadius));
        else if (downloading)
            pillRow.Children.Add(MakeOverlayPill(UiText.Get("正在下载"), badgeBgBrush, badgeFgBrush, badgeRadius));
        else if (pending || subscribed)
            pillRow.Children.Add(MakeOverlayPill(pending ? UiText.Get("等待下载") : UiText.Get("已订阅"), badgeBgBrush, badgeFgBrush, badgeRadius));
        else
            pillRow.Children.Add(MakeOverlayPill(UiText.Get("未订阅"), badgeBgBrush, badgeFgBrush, badgeRadius));

        if (overSize)
        {
            string sz = WallpaperDiskSize.FormatCompact(item.FileSizeBytes);
            pillRow.Children.Add(MakeOverlayPill(UiText.Format($"超体积上限 ({sz})"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        if (typeExcluded)
            pillRow.Children.Add(MakeOverlayPill(UiText.Get("类型不符"), badgeBgBrush, badgeFgBrush, badgeRadius));
        if (_animatedPreviewIds.Contains(item.Id))
            pillRow.Children.Add(MakeOverlayPill("GIF", badgeBgBrush, badgeFgBrush, badgeRadius));

        pillRow.Children.Add(MakeOverlayPill(cand.EvidenceSummary, badgeBgBrush, badgeFgBrush, badgeRadius));

        if (isSelected && summary.SelectionRefCounts.TryGetValue(item.Id, out int refCount) && refCount > 1)
        {
            pillRow.Children.Add(MakeOverlayPill(UiText.Format($"共 {refCount:N0} 处来源 · 底部计 1 张"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        infoStack.Children.Add(pillRow);

        // Right actions (Zoom compare + Open Workshop page)
        var actionCol = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var zoomBtn = new Button
        {
            Content = UiText.Get("放大对照"),
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6)
        };
        ApplyButtonStyle(zoomBtn, "GlassCompactButtonStyle");
        zoomBtn.Click += (_, _) => ShowZoomComparisonFlyout(zoomBtn, sourceCard, cand);
        actionCol.Children.Add(zoomBtn);

        var pageLink = new HyperlinkButton
        {
            Content = UiText.Get("工坊页"),
            Padding = new Thickness(4, 1, 4, 1),
            FontSize = 12,
            NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={item.Id}")
        };
        actionCol.Children.Add(pageLink);

        grid.Children.Add(selectCheck);
        Grid.SetColumn(thumbBtn, 1);
        grid.Children.Add(thumbBtn);
        Grid.SetColumn(infoStack, 2);
        grid.Children.Add(infoStack);
        Grid.SetColumn(actionCol, 3);
        grid.Children.Add(actionCol);

        var candBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            Padding = new Thickness(6),
            Child = grid
        };
        if (isSelected && Application.Current.Resources.TryGetValue("PrimaryBrush", out var acc) && acc is Brush accBrush)
        {
            candBorder.BorderBrush = accBrush;
        }
        else if (borderBrush is not null)
        {
            candBorder.BorderBrush = borderBrush;
            _screenshotCardBorders.Add(candBorder);
        }

        return candBorder;
    }

    private void ShowZoomComparisonFlyout(FrameworkElement anchor, ScreenshotSourceCard sourceCard, RankedCandidateResult? candidate)
    {
        var flyout = UiFlyouts.Decorate(new Flyout());
        var cardBrush = _cardBrush;
        var root = new StackPanel { Spacing = 8, MaxWidth = 760 };

        var compareGrid = new Grid { ColumnSpacing = 12 };
        compareGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        if (candidate is not null)
            compareGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });

        var leftCol = new StackPanel { Spacing = 4 };
        var leftHeader = new TextBlock
        {
            Text = UiText.Format($"原截图封面（#{sourceCard.BatchNumber}-{sourceCard.CardIndexInBatch}）"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            IsTextSelectionEnabled = true
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(leftHeader, FontNumeralAlignment.Tabular);
        leftCol.Children.Add(leftHeader);
        var srcImg = new Image { Width = 340, Height = 192, Stretch = Stretch.Uniform };
        if (_sourceCoverBitmaps.TryGetValue(sourceCard.Key, out var srcBmp))
            srcImg.Source = srcBmp;
        leftCol.Children.Add(new Border
        {
            Background = cardBrush,
            CornerRadius = new CornerRadius(6),
            Child = srcImg
        });
        leftCol.Children.Add(new TextBlock
        {
            Text = sourceCard.Analysis.NormalizedText,
            FontSize = 12,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        compareGrid.Children.Add(leftCol);

        if (candidate is not null)
        {
            var rightCol = new StackPanel { Spacing = 4 };
            var rightHeader = new TextBlock
            {
                Text = UiText.Format($"工坊候选预览（ID {candidate.Item.Id}）"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                IsTextSelectionEnabled = true
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(rightHeader, FontNumeralAlignment.Tabular);
            rightCol.Children.Add(rightHeader);
            var candImg = new Image { Width = 340, Height = 192, Stretch = Stretch.Uniform };
            if (TryGetCachedBitmap(candidate.Item.Id, out var cBmp))
                AttachCachedBitmap(candidate.Item.Id, candImg, cBmp);
            else
            {
                byte[]? preloaded = _screenshotCoordinator is not null &&
                    _screenshotCoordinator.TryGetCachedPreviewBytes(candidate.Item.Id, out var cachedBytes) && cachedBytes is { Length: > 0 }
                    ? cachedBytes : null;
                _ = LoadWorkshopPreviewAsync(candidate.Item, candImg, decodeHeight: 320, preloaded, _screenshotRenderCts.Token);
            }
            rightCol.Children.Add(new Border
            {
                Background = cardBrush,
                CornerRadius = new CornerRadius(6),
                Child = candImg
            });
            string candType = LocalizedTypeName(candidate.Item.WallpaperType);
            string candSize = candidate.Item.FileSizeBytes > 0
                ? WallpaperDiskSize.FormatCompact(candidate.Item.FileSizeBytes)
                : UiText.Get("大小未知");
            string candRes = string.IsNullOrEmpty(candidate.Item.Resolution) ? "" : $" · {candidate.Item.Resolution}";
            string gifTag = _animatedPreviewIds.Contains(candidate.Item.Id) ? " · GIF" : "";
            var rightDetail = new TextBlock
            {
                Text = $"{candidate.Item.Title}\n{candType} · {candSize}{candRes}{gifTag} · {candidate.EvidenceSummary}",
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(rightDetail, FontNumeralAlignment.Tabular);
            rightCol.Children.Add(rightDetail);
            Grid.SetColumn(rightCol, 1);
            compareGrid.Children.Add(rightCol);
        }

        root.Children.Add(compareGrid);
        flyout.Content = root;
        flyout.ShowAt(anchor);
    }

    private void UpdateUnmatchedAlertBanner()
    {
        if (_screenshotCoordinator is null)
        {
            _unmatchedAlertBanner.Visibility = Visibility.Collapsed;
            return;
        }
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item));
        if (unmatched.Count == 0)
        {
            _unmatchedAlertBanner.Visibility = Visibility.Collapsed;
            return;
        }

        int failed = unmatched.Count(c => c.SearchState == ScreenshotCardSearchState.Failed);
        int noHit = unmatched.Count(c => c.SearchState != ScreenshotCardSearchState.Failed && c.Candidates.Count == 0);
        int needReview = Math.Max(0, unmatched.Count - failed - noHit);
        int totalUnmatched = unmatched.Count;
        _unmatchedAlertText.Text = UiText.Format($"提示：有 {totalUnmatched:N0} 张卡片未能自动确认（无匹配 {noHit:N0} · 失败 {failed:N0} · 待核对 {needReview:N0}），可导出清单或拼一张大图直接发给你的 AI 辅助找词。");
        _unmatchedAlertBanner.Visibility = Visibility.Visible;
    }

    private void CopyUnmatchedReportTextToClipboard()
    {
        if (_screenshotCoordinator is null) return;
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item));
        if (unmatched.Count == 0)
        {
            ShowStatus(UiText.Get("当前没有未匹配或失败的卡片。"));
            return;
        }

        try
        {
            string text = ScreenshotUnmatchedCollageExporter.BuildUnmatchedReportText(unmatched);
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            int cnt = unmatched.Count;
            ShowStatus(UiText.Format($"已复制 {cnt:N0} 张未匹配卡片的文字清单与 AI 提示词到剪贴板。"));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            ShowStatus(UiText.Format($"复制失败。{ex.Message}"));
        }
    }

    private async Task CopyUnmatchedCollageToClipboardAsync()
    {
        if (_screenshotCoordinator is null) return;
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item));
        var collage = ScreenshotUnmatchedCollageExporter.BuildCollage(unmatched);
        if (collage is null)
        {
            ShowStatus(UiText.Get("当前没有可拼图的未匹配卡片。"));
            return;
        }

        try
        {
            byte[] png = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(collage.BgraPixels, collage.Width, collage.Height);
            string tempFile = Path.Combine(Path.GetTempPath(), $"wallarchivist-unmatched-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            await File.WriteAllBytesAsync(tempFile, png);
            var storageFile = await StorageFile.GetFileFromPathAsync(tempFile);
            var pkg = new DataPackage();
            pkg.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(storageFile));
            pkg.SetText(collage.ReportText);
            Clipboard.SetContent(pkg);
            int cnt = collage.TileCount;
            ShowStatus(UiText.Format($"已将 {cnt:N0} 张未匹配壁纸拼成带编号大图并复制到剪贴板，可直接 Ctrl+V 发给 AI。"));
        }
        catch (Exception ex) when (ex is IOException or COMException or InvalidOperationException)
        {
            ShowStatus(UiText.Format($"复制未匹配拼图失败。{ex.Message}"));
        }
    }

    private async Task SaveUnmatchedCollageAndReportAsync()
    {
        if (_screenshotCoordinator is null) return;
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item));
        var collage = ScreenshotUnmatchedCollageExporter.BuildCollage(unmatched);
        if (collage is null)
        {
            ShowStatus(UiText.Get("当前没有可导出的未匹配卡片。"));
            return;
        }

        try
        {
            string filePrefix = UiText.IsEnglish ? "WallArchivist-unmatched-collage" : "WallArchivist-未匹配壁纸拼图";
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = $"{filePrefix}-{DateTime.Now:yyyyMMdd-HHmm}"
            };
            picker.FileTypeChoices.Add("PNG Image", [".png"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            byte[] png = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(collage.BgraPixels, collage.Width, collage.Height);
            await File.WriteAllBytesAsync(file.Path, png);

            string reportPath = Path.ChangeExtension(file.Path, ".txt");
            await File.WriteAllTextAsync(reportPath, collage.ReportText, new System.Text.UTF8Encoding(false));

            int cnt = collage.TileCount;
            string savedName = file.Name;
            ShowStatus(UiText.Format($"已保存 {cnt:N0} 张未匹配拼图（{savedName}）与同名文字清单，可直接发给 AI 识图。"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
            ShowStatus(UiText.Format($"保存未匹配拼图失败。{ex.Message}"));
        }
    }
}
