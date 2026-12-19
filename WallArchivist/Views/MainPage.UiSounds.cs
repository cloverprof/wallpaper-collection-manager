using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using WallArchivist.Services;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _uiSoundsWired;
    private IWallpaperService? _uiSoundWallpaperService;

    private ButtonBase[] UiSoundTapControls =>
    [
        // Sidebar navigation
        ClassificationToggle,
        AllWallpapersTab,
        WallpaperSetsToggle,
        GalleryViewsButton,
        SubscribeWorkshopButton,
        BilibiliHarvestButton,
        CheckWorkshopButton,
        PendingReviewButton,
        GalleryNamingButton,
        ClassificationDataButton,
        SchedulePlayButton,
        WallpaperConfigButton,
        OpenWallpaperEngineButton,
        SettingsButton,
        EditIconButton,

        // Masthead & compact header expand/context actions
        MenuButton,
        CompactSearchButton,
        CompactExpandButton,
        AppearanceButton,
        WindowModeButton,

        // Toolbar & filter toggles
        SearchSyntaxButton,
        MicrophoneButton,
        QuickRandomButton,
        RandomDeckButton,
        GallerySortButton,
        BatchOperationsButton,
        EveryoneRating,
        GuidanceRating,
        MatureRating,
        UnknownRating,
        MissingCharacterToggle,
        UnclassifiedOnlyToggle,
        WorkshopFavoritesToggle,
        ThemeCachedOnlyToggle,
        SceneryModeToggle,
        SceneryShortcutButton
    ];

    private ButtonBase[] UiSoundSoftBackControls =>
    [
        CompactBackButton,
        ClassificationUp,
        CloseSidebarButton,
        ClearSceneryShortcutButton,
        CommunityUpdateBannerDismissButton
    ];

    private void InitializeUiSoundHooks()
    {
        if (_uiSoundsWired) return;
        _uiSoundsWired = true;

        foreach (var control in UiSoundTapControls)
            control.Click += OnUiSoundTap;

        foreach (var control in UiSoundSoftBackControls)
            control.Click += OnUiSoundSoftBack;

        _uiSoundWallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        if (_uiSoundWallpaperService is not null)
            _uiSoundWallpaperService.WallpaperSwitched += OnWallpaperSwitchedSound;
    }

    private void ReleaseUiSoundHooks()
    {
        if (!_uiSoundsWired) return;
        _uiSoundsWired = false;

        foreach (var control in UiSoundTapControls)
            control.Click -= OnUiSoundTap;

        foreach (var control in UiSoundSoftBackControls)
            control.Click -= OnUiSoundSoftBack;

        if (_uiSoundWallpaperService is not null)
        {
            _uiSoundWallpaperService.WallpaperSwitched -= OnWallpaperSwitchedSound;
            _uiSoundWallpaperService = null;
        }
    }

    private static void OnUiSoundTap(object sender, RoutedEventArgs e) =>
        UiSoundService.Shared.Play(UiSoundCue.Tap);

    private static void OnUiSoundSoftBack(object sender, RoutedEventArgs e) =>
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);

    private static void OnWallpaperSwitchedSound(string projectJsonPath) =>
        UiSoundService.Shared.Play(UiSoundCue.Confirm);

    private sealed partial class AppearanceEditor
    {
        private readonly ToggleSwitch _uiSounds = new();
        private readonly ComboBox _soundPack = new();
        private readonly Button _soundPreviewBtn = new();
        private readonly Slider _soundVolume = new() { Minimum = 0, Maximum = 100, StepFrequency = 5, SnapsTo = SliderSnapsTo.StepValues };
        private readonly StackPanel _customSoundPanel = new() { Spacing = 6, Visibility = Visibility.Collapsed };
        private readonly TextBlock _customSoundPathText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private readonly Button _pickSoundFolderBtn = new();
        private readonly Button _clearSoundFolderBtn = new();
        private readonly TextBlock _soundHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private bool _soundVolumeDirty;

        private void BuildUiSounds()
        {
            _performance.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush") });

            _uiSounds.OffContent = _uiSounds.OnContent = "";
            _uiSounds.MinWidth = 0;
            _uiSounds.Width = 54;
            AutomationProperties.SetName(_uiSounds, UiText.Get("按钮提示音"));
            _uiSounds.Toggled += (_, _) =>
            {
                if (_syncing) return;
                bool turningOn = _uiSounds.IsOn;
                Preview(Current with { UiSoundsEnabled = turningOn });
                if (turningOn && Current.CanPlayUiSounds)
                    UiSoundService.Shared.PlayPreviewCue(UiSoundCue.Tap);
            };
            _performance.Children.Add(Row(new TextBlock { Text = UiText.Get("按钮提示音"), TextWrapping = TextWrapping.Wrap }, _uiSounds));

            string[] packIds = UiSoundPackIds.All;
            _soundPack.ItemsSource = packIds.Select(UiSoundPackIds.DisplayName).ToArray();
            _soundPack.HorizontalAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(_soundPack, UiText.Get("音效风格"));
            _soundPack.SelectionChanged += (_, _) =>
            {
                if (_syncing || _soundPack.SelectedIndex < 0 || _soundPack.SelectedIndex >= packIds.Length) return;
                Preview(Current with { UiSoundPack = packIds[_soundPack.SelectedIndex] });
                if (Current.CanPlayUiSounds)
                    UiSoundService.Shared.PlayPreviewCue(UiSoundCue.Tap);
            };

            _soundPreviewBtn.Content = UiText.Get("试听");
            ToolTipService.SetToolTip(_soundPreviewBtn, UiText.Get("试听点击与确认音效"));
            AutomationProperties.SetName(_soundPreviewBtn, UiText.Get("试听"));
            _soundPreviewBtn.Click += (_, _) => UiSoundService.Shared.PlayPreviewPair();

            var packControls = new Grid { ColumnSpacing = 6 };
            packControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            packControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_soundPreviewBtn, 1);
            packControls.Children.Add(_soundPack);
            packControls.Children.Add(_soundPreviewBtn);
            _performance.Children.Add(Row(new TextBlock { Text = UiText.Get("音效风格"), VerticalAlignment = VerticalAlignment.Center }, packControls));

            AutomationProperties.SetName(_soundVolume, UiText.Get("提示音音量"));
            _soundVolume.ValueChanged += (_, _) =>
            {
                if (_syncing) return;
                int percent = (int)Math.Round(_soundVolume.Value);
                _soundVolume.Header = UiText.Format($"提示音音量 · {percent}%");
                _soundVolumeDirty = true;
                Preview(Current with { UiSoundVolume = percent / 100.0 });
            };
            // Play a single preview cue on pointer release / value commit rather than spamming during drag.
            _soundVolume.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => CommitVolumePreview()), handledEventsToo: true);
            _soundVolume.PointerCaptureLost += (_, _) => CommitVolumePreview();
            _soundVolume.KeyUp += (_, args) =>
            {
                if (args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
                    or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown)
                    CommitVolumePreview();
            };
            _performance.Children.Add(_soundVolume);

            _customSoundPathText.Foreground = ThemeService.Brush("TextSecondaryBrush");
            _pickSoundFolderBtn.Content = UiText.Get("选择音频文件夹…");
            _pickSoundFolderBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            _pickSoundFolderBtn.Click += async (_, _) => await PickCustomSoundFolderAsync();

            _clearSoundFolderBtn.Content = UiText.Get("清除");
            _clearSoundFolderBtn.Click += (_, _) =>
            {
                Preview(Current with { UiSoundCustomFolder = "" });
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            };

            _customSoundPanel.Children.Add(_customSoundPathText);
            _customSoundPanel.Children.Add(Row(_pickSoundFolderBtn, _clearSoundFolderBtn));
            _customSoundPanel.Children.Add(new TextBlock
            {
                Text = UiText.Get("支持在文件夹内放置 tap.wav、confirm.wav、back.wav（标准 PCM WAV，单个 ≤ 1 MB），缺失或无效文件自动回退至柔玻璃。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            _performance.Children.Add(_customSoundPanel);

            _soundHint.Foreground = ThemeService.Brush("TextSecondaryBrush");
            _performance.Children.Add(_soundHint);
        }

        private void CommitVolumePreview()
        {
            if (!_soundVolumeDirty) return;
            _soundVolumeDirty = false;
            if (Current.CanPlayUiSounds)
                UiSoundService.Shared.PlayPreviewCue(UiSoundCue.Tap);
        }

        private async Task PickCustomSoundFolderAsync()
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
                if (await picker.PickSingleFolderAsync() is not { Path: { Length: > 0 } path }) return;
                Preview(Current with { UiSoundCustomFolder = path });
                if (Current.CanPlayUiSounds)
                    UiSoundService.Shared.PlayPreviewCue(UiSoundCue.Confirm);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"{UiText.Get("选择自定义音频文件夹失败")}: {ex.Message}");
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            }
        }

        private void SyncUiSounds()
        {
            bool lowMemory = Current.LowMemory;
            bool soundsOn = Current.UiSoundsEnabled;
            bool controlsActive = soundsOn && !lowMemory;
            int volumePercent = (int)Math.Round(Math.Clamp(Current.UiSoundVolume, 0d, 1d) * 100.0);

            _uiSounds.IsOn = soundsOn;
            _uiSounds.IsEnabled = !lowMemory;

            int packIndex = Array.IndexOf(UiSoundPackIds.All, UiSoundPackIds.Normalize(Current.UiSoundPack));
            _soundPack.SelectedIndex = packIndex >= 0 ? packIndex : 0;
            _soundPack.IsEnabled = controlsActive;
            _soundPreviewBtn.IsEnabled = controlsActive && volumePercent > 0;

            _soundVolume.Header = UiText.Format($"提示音音量 · {volumePercent}%");
            _soundVolume.Value = volumePercent;
            _soundVolume.IsEnabled = controlsActive;

            bool isCustom = string.Equals(Current.UiSoundPack, UiSoundPackIds.Custom, StringComparison.Ordinal);
            _customSoundPanel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            bool hasFolder = !string.IsNullOrWhiteSpace(Current.UiSoundCustomFolder);
            _customSoundPathText.Text = hasFolder
                ? Current.UiSoundCustomFolder
                : UiText.Get("未选择文件夹（缺失音效将回退至「柔玻璃」）");
            _pickSoundFolderBtn.IsEnabled = controlsActive;
            _clearSoundFolderBtn.IsEnabled = controlsActive && hasFolder;

            _soundHint.Text = lowMemory
                ? UiText.Get("低占用模式下已自动静音，不占用音频内存与句柄。")
                : UiText.Get("默认关闭；采用轻量共享音频播放，不干扰壁纸音频，空闲 12 秒自动释放内存与句柄。");
        }
    }
}
