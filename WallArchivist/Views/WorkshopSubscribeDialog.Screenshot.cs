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
}
