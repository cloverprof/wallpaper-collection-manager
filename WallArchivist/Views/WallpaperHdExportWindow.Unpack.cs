using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed partial class WallpaperHdExportWindow
{
    private const int ThumbnailDecodeMaxEdge = 200;
    private const int MaxCachedThumbnails = 120;

    private string _unpackFilter = "All";
    private bool _packageInspected;
    private bool _isInspectingPackage;
    private bool _isExtracting;
    private PkgPackageInfo? _packageInfo;
    private readonly List<PkgEntryViewModel> _allEntries = [];
    private readonly ObservableCollection<PkgEntryViewModel> _visibleEntries = [];
    private readonly Queue<PkgEntryViewModel> _thumbnailCacheOrder = new();
    private readonly SemaphoreSlim _thumbnailSemaphore = new(2, 2);
    private CancellationTokenSource? _thumbCts;

    private async Task EnsurePackageInspectedAsync()
    {
        if (_packageInspected || _isInspectingPackage || _isClosed || _isHidden) return;

        string? pkgPath = _source?.ScenePkgPath;
        if (string.IsNullOrWhiteSpace(pkgPath) || !File.Exists(pkgPath))
        {
            _packageInspected = true;
            UnpackEmptyText.Text = UiText.Get("当前壁纸不包含 PKG/MPKG 资源包。");
            UnpackEmptyPanel.Visibility = Visibility.Visible;
            UnpackEntryListView.Visibility = Visibility.Collapsed;
            UnpackPackageSummaryText.Text = string.Empty;
            return;
        }

        int epoch = _sessionEpoch;
        if (!TryGetWindowToken(out var windowCt)) return;
        _isInspectingPackage = true;
        UnpackLoadingRing.IsActive = true;
        UnpackLoadingRing.Visibility = Visibility.Visible;
        UnpackEmptyPanel.Visibility = Visibility.Collapsed;
        try
        {
            var pkg = await Task.Run(() => PkgTexUnpacker.InspectPackage(pkgPath), windowCt);
            if (_isClosed || _isHidden || epoch != _sessionEpoch || windowCt.IsCancellationRequested) return;

            _packageInfo = pkg;
            _packageInspected = true;
            _allEntries.Clear();
            foreach (var entry in pkg.Entries.OrderBy(e => e.Category).ThenByDescending(e => (long)(e.Width ?? 0) * (e.Height ?? 0)).ThenByDescending(e => e.Length))
            {
                _allEntries.Add(new PkgEntryViewModel(entry));
            }

            UnpackEntryListView.ItemsSource = _visibleEntries;
            UnpackPackageSummaryText.Text = UiText.Format(
                $"{Path.GetFileName(pkg.PackagePath)} · {pkg.VersionMagic} · {pkg.Entries.Count} 项 · {FormatFileSize(pkg.FileSizeBytes)}");

            ApplyUnpackFilter();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (_isClosed || _isHidden) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && !_isHidden && epoch == _sessionEpoch)
            {
                UnpackEmptyText.Text = ex.Message;
                UnpackEmptyPanel.Visibility = Visibility.Visible;
                UnpackEntryListView.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _isInspectingPackage = false;
            if (!_isClosed && !_isHidden && epoch == _sessionEpoch)
            {
                UnpackLoadingRing.IsActive = false;
                UnpackLoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplyUnpackFilter()
    {
        CancelThumbnailLoads();
        _visibleEntries.Clear();

        foreach (var vm in _allEntries)
        {
            bool match = _unpackFilter switch
            {
                "Visual" => vm.Entry.Category is PkgEntryCategory.Texture or PkgEntryCategory.Image,
                "Audio" => vm.Entry.Category == PkgEntryCategory.Audio,
                "Video" => vm.Entry.Category == PkgEntryCategory.Video,
                _ => true
            };
            if (match) _visibleEntries.Add(vm);
        }

        bool empty = _visibleEntries.Count == 0;
        UnpackEmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        UnpackEntryListView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (empty && _packageInfo is not null)
            UnpackEmptyText.Text = UiText.Get("当前筛选下没有资源项。");

        UpdateUnpackFilterStyles();
        UpdateUnpackSelectionSummary();
    }

    private void UpdateUnpackFilterStyles()
    {
        var selection = ThemeService.Brush("SelectionBrush");
        var primary = ThemeService.Brush("PrimaryBrush");
        var textPrimary = _darkLiveGlassActive ? _darkPrimaryTextBrush : ThemeService.Brush("TextPrimaryBrush");
        var idleBg = _darkLiveGlassActive ? _unselectedPillDarkBgBrush : _transparentBrush;
        var idleBorder = _darkLiveGlassActive ? _unselectedPillDarkBorderBrush : _transparentBrush;

        void StylePill(ToggleButton btn, bool active)
        {
            btn.IsChecked = active;
            btn.Background = active ? selection : idleBg;
            btn.BorderBrush = active ? primary : idleBorder;
            btn.Foreground = active ? primary : textPrimary;
        }

        StylePill(FilterAllButton, _unpackFilter == "All");
        StylePill(FilterVisualButton, _unpackFilter == "Visual");
        StylePill(FilterAudioButton, _unpackFilter == "Audio");
        StylePill(FilterVideoButton, _unpackFilter == "Video");
    }

    private void UnpackFilterButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string filter }) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _unpackFilter = filter;
        ApplyUnpackFilter();
    }

    private void SelectHighResButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        foreach (var vm in _allEntries)
        {
            bool isVisual = vm.Entry.Category is PkgEntryCategory.Texture or PkgEntryCategory.Image;
            int maxDim = Math.Max(vm.Entry.Width ?? 0, vm.Entry.Height ?? 0);
            vm.IsSelected = isVisual && maxDim >= 1024;
        }
        UpdateUnpackSelectionSummary();
    }

    private void SelectVisibleButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        foreach (var vm in _visibleEntries) vm.IsSelected = true;
        UpdateUnpackSelectionSummary();
    }

    private void ClearSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        foreach (var vm in _allEntries) vm.IsSelected = false;
        UpdateUnpackSelectionSummary();
    }

    private void EntryCheckBox_Changed(object sender, RoutedEventArgs e) => UpdateUnpackSelectionSummary();

    private void UpdateUnpackSelectionSummary()
    {
        int count = 0;
        long totalBytes = 0;
        foreach (var vm in _allEntries)
        {
            if (vm.IsSelected)
            {
                count++;
                totalBytes += vm.Entry.Length;
            }
        }

        UnpackSelectionSummaryText.Text = count > 0
            ? UiText.Format($"已选 {count} 项（{FormatFileSize(totalBytes)}）")
            : UiText.Get("未选择素材");
        ExtractSelectedButton.IsEnabled = !_isExtracting && count > 0 && _packageInfo is not null;
    }

    private void UnpackEntryListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (_isClosed || args.InRecycleQueue || args.Item is not PkgEntryViewModel vm) return;
        if (!vm.CanPreview || vm.Thumbnail is not null || vm.ThumbnailAttempted || _packageInfo is null) return;

        if (!TryGetOrCreateChildToken(ref _thumbCts, out var ct)) return;
        string pkgPath = _packageInfo.PackagePath;

        _ = LoadEntryThumbnailAsync(pkgPath, vm, ct);
    }

    private async Task LoadEntryThumbnailAsync(string pkgPath, PkgEntryViewModel vm, CancellationToken ct)
    {
        vm.ThumbnailAttempted = true;
        bool acquired = false;
        try
        {
            await _thumbnailSemaphore.WaitAsync(ct);
            acquired = true;
            if (ct.IsCancellationRequested || _isClosed || _isHidden)
            {
                if (!_isClosed && !_isHidden) vm.ThumbnailAttempted = false;
                return;
            }

            var frame = await Task.Run(
                () => PkgTexUnpacker.DecodeEntryPreviewBgra(pkgPath, vm.Entry, ThumbnailDecodeMaxEdge), ct);
            if (ct.IsCancellationRequested || _isClosed || _isHidden)
            {
                if (!_isClosed && !_isHidden) vm.ThumbnailAttempted = false;
                return;
            }
            if (frame is null) return;

            var wb = CreateWriteableBitmap(frame);
            vm.Thumbnail = wb;

            _thumbnailCacheOrder.Enqueue(vm);
            while (_thumbnailCacheOrder.Count > MaxCachedThumbnails)
            {
                var evicted = _thumbnailCacheOrder.Dequeue();
                if (!ReferenceEquals(evicted, vm))
                {
                    evicted.Thumbnail = null;
                    evicted.ThumbnailAttempted = false;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed && vm.Thumbnail is null)
                vm.ThumbnailAttempted = false;
        }
        catch (Exception)
        {
            // Leave fallback icon if an individual entry fails preview decode.
        }
        finally
        {
            if (acquired)
            {
                try { _thumbnailSemaphore.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async void ExtractSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_packageInfo is null || _isExtracting || _isClosed || _isHidden) return;
        var selected = _allEntries.Where(x => x.IsSelected).Select(x => x.Entry).ToList();
        if (selected.Count == 0) return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _isExtracting = true;
        ExtractSelectedButton.IsEnabled = false;
        StorageFolder? folder;
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SettingsIdentifier = "WallArchivist.HdExport.Unpack"
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            folder = await picker.PickSingleFolderAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            _isExtracting = false;
            if (!_isClosed)
            {
                UnpackProgressPanel.Visibility = Visibility.Visible;
                UnpackProgressText.Text = ex.Message;
                UpdateUnpackSelectionSummary();
            }
            return;
        }

        if (folder is null || _isClosed || _isHidden)
        {
            _isExtracting = false;
            if (!_isClosed && !_isHidden) UpdateUnpackSelectionSummary();
            return;
        }

        UnpackProgressPanel.Visibility = Visibility.Visible;
        UnpackProgressBar.Value = 0;
        OpenOutputFolderButton.Visibility = Visibility.Collapsed;

        bool convertTex = ConvertTexCheckBox.IsChecked == true;
        var progress = new Progress<PkgExtractProgress>(p =>
        {
            if (_isClosed || _isHidden) return;
            UnpackProgressBar.Value = p.TotalCount > 0 ? p.CompletedCount * 100.0 / p.TotalCount : 0;
            UnpackProgressText.Text = UiText.Format($"正在导出 {p.CompletedCount}/{p.TotalCount} · {Path.GetFileName(p.CurrentEntryPath)}");
        });

        if (!TryGetWindowToken(out var windowCt))
        {
            _isExtracting = false;
            if (!_isClosed && !_isHidden) UpdateUnpackSelectionSummary();
            return;
        }
        try
        {
            var result = await PkgTexUnpacker.ExtractEntriesAsync(
                _packageInfo.PackagePath, selected, folder.Path, convertTex, progress, windowCt);
            if (_isClosed || _isHidden) return;

            _lastOutputFolder = folder.Path;
            _exportPrefs = _exportPrefs with { LastUnpackDirectory = folder.Path };
            PersistExportPreferences();
            UnpackProgressBar.Value = 100;
            OpenOutputFolderButton.Visibility = Visibility.Visible;
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            UnpackProgressText.Text = result.FailedCount > 0
                ? UiText.Format($"已导出 {result.ExtractedCount} 项，失败 {result.FailedCount} 项。")
                : UiText.Format($"已导出 {result.ExtractedCount} 项。");
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (_isClosed) { }
        catch (Exception ex)
        {
            if (!_isClosed)
                UnpackProgressText.Text = ex.Message;
        }
        finally
        {
            _isExtracting = false;
            if (!_isClosed)
                UpdateUnpackSelectionSummary();
        }
    }

    private void OpenOutputFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastOutputFolder) || !Directory.Exists(_lastOutputFolder)) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _lastOutputFolder,
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Debug.WriteLine($"OpenOutputFolderButton_Click skipped: {ex.Message}");
        }
    }

    private void CancelThumbnailLoads() => CancelAndDisposeCts(ref _thumbCts);

    private void ClearUnpackResourcesForHide()
    {
        CancelThumbnailLoads();
        foreach (var vm in _allEntries)
            vm.Thumbnail = null;
        _thumbnailCacheOrder.Clear();
        _visibleEntries.Clear();
        _allEntries.Clear();
        UnpackEntryListView.ItemsSource = null;
        _packageInfo = null;
        _packageInspected = false;
        _isInspectingPackage = false;
        _isExtracting = false;
        UnpackLoadingRing.IsActive = false;
        UnpackLoadingRing.Visibility = Visibility.Collapsed;
        UnpackProgressPanel.Visibility = Visibility.Collapsed;
        OpenOutputFolderButton.Visibility = Visibility.Collapsed;
        UnpackPackageSummaryText.Text = string.Empty;
        UnpackSelectionSummaryText.Text = UiText.Get("未选择素材");
        ExtractSelectedButton.IsEnabled = false;
    }

    private void ClearUnpackResources()
    {
        ClearUnpackResourcesForHide();
        try { _thumbnailSemaphore.Dispose(); } catch { }
    }

    private sealed class PkgEntryViewModel(PkgEntryInfo entry) : INotifyPropertyChanged
    {
        private bool _isSelected;
        private ImageSource? _thumbnail;

        public PkgEntryInfo Entry { get; } = entry;
        public string FileName => Entry.FileName;
        public string RelativePath => Entry.FullPath;
        public string SizeText => FormatFileSize(Entry.Length);
        public string DimensionsText => Entry.Width > 0 && Entry.Height > 0 ? $"{Entry.Width} × {Entry.Height}" : "—";
        public bool CanPreview => Entry.Category is PkgEntryCategory.Texture or PkgEntryCategory.Image;
        public bool ThumbnailAttempted { get; set; }
        public Stretch PreviewStretch => Stretch.Uniform;

        public string CategoryLabel => Entry.Category switch
        {
            PkgEntryCategory.Texture => "TEX",
            PkgEntryCategory.Image => UiText.Get("图片"),
            PkgEntryCategory.Audio => UiText.Get("音频"),
            PkgEntryCategory.Video => UiText.Get("视频"),
            _ => UiText.Get("其他")
        };

        public string FallbackGlyph => Entry.Category switch
        {
            PkgEntryCategory.Texture or PkgEntryCategory.Image => "\uEB9F",
            PkgEntryCategory.Audio => "\uE8D6",
            PkgEntryCategory.Video => "\uE714",
            _ => "\uE8A5"
        };

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
            }
        }

        public ImageSource? Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (ReferenceEquals(_thumbnail, value)) return;
                _thumbnail = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
