using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    private void PopulatePresetsMenu()
    {
        _presetsMenu.Items.Clear();
        if (_document is null)
        {
            _presetsMenu.Items.Add(new MenuFlyoutItem { Text = UiText.Get("请先选择壁纸"), IsEnabled = false });
            return;
        }

        var saveItem = new MenuFlyoutItem
        {
            Text = UiText.Get("保存当前为预设…"),
            Icon = new FontIcon { Glyph = "\uE74E" }
        };
        saveItem.Click += async (_, _) => await SafeRunAsync(SavePresetDialogAsync);
        _presetsMenu.Items.Add(saveItem);
        _presetsMenu.Items.Add(new MenuFlyoutSeparator());

        var presets = _store.ListPresets(_document.WallpaperFileKey, _wallpaperService.GetWallpaperEngineConfigPath());
        if (presets.Count == 0)
        {
            _presetsMenu.Items.Add(new MenuFlyoutItem { Text = UiText.Get("暂无已保存预设"), IsEnabled = false });
            return;
        }

        foreach (var preset in presets)
        {
            var item = new MenuFlyoutItem { Text = preset.IsFromEngine ? $"{preset.Name}  [WE]" : preset.Name };
            var captured = preset;
            item.Click += async (_, _) => await SafeRunAsync(() => ApplyPropertyMapAsync(captured.Properties, UiText.Format($"已加载预设“{captured.Name}”")));
            _presetsMenu.Items.Add(item);
        }

        var localPresets = presets.Where(p => !p.IsFromEngine).ToList();
        if (localPresets.Count > 0)
        {
            _presetsMenu.Items.Add(new MenuFlyoutSeparator());
            var renameSub = new MenuFlyoutSubItem
            {
                Text = UiText.Get("重命名本地预设"),
                Icon = new FontIcon { Glyph = "\uE8AC" }
            };
            foreach (var local in localPresets)
            {
                var renameItem = new MenuFlyoutItem { Text = local.Name };
                string oldName = local.Name;
                renameItem.Click += async (_, _) => await SafeRunAsync(() => RenamePresetDialogAsync(oldName));
                renameSub.Items.Add(renameItem);
            }
            _presetsMenu.Items.Add(renameSub);

            var deleteSub = new MenuFlyoutSubItem
            {
                Text = UiText.Get("删除本地预设"),
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            foreach (var local in localPresets)
            {
                var delItem = new MenuFlyoutItem { Text = local.Name };
                string name = local.Name;
                delItem.Click += (_, _) =>
                {
                    if (_document is not null && _store.DeleteLocalPreset(_document.WallpaperFileKey, name))
                        SetStatus(UiText.Format($"已删除预设“{name}”"));
                };
                deleteSub.Items.Add(delItem);
            }
            _presetsMenu.Items.Add(deleteSub);
        }
    }

    private async Task SavePresetDialogAsync()
    {
        var capturedDoc = _document;
        if (capturedDoc is null || XamlRoot is null) return;
        var valuesSnapshot = ClonePropertyMap(_values);
        var nameBox = new TextBox { PlaceholderText = UiText.Get("输入预设名称（同名将覆盖）"), MinWidth = 280 };
        var dialog = new ContentDialog
        {
            Title = UiText.Get("保存壁纸预设"),
            Content = nameBox,
            PrimaryButtonText = UiText.Get("保存"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (_disposed || !ReferenceEquals(_document, capturedDoc)) return;

        try
        {
            string name = nameBox.Text.Trim();
            _store.SaveLocalPreset(capturedDoc.WallpaperFileKey, name, valuesSnapshot);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            SetStatus(UiText.Format($"已保存预设“{name}”（免重启 WE）"));
        }
        catch (InvalidOperationException ex)
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            SetStatus(ex.Message);
        }
    }

    private async Task RenamePresetDialogAsync(string oldName)
    {
        var capturedDoc = _document;
        if (capturedDoc is null || XamlRoot is null) return;

        var nameBox = new TextBox
        {
            Text = oldName,
            PlaceholderText = UiText.Get("预设名称…"),
            MaxLength = PresetBarState.MaxNameLength,
            MinWidth = 280
        };
        var errorText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 248, 113, 113)),
            Visibility = Visibility.Collapsed,
            IsTextSelectionEnabled = true
        };
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(nameBox);
        body.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = UiText.Get("重命名壁纸预设"),
            Content = body,
            PrimaryButtonText = UiText.Get("重命名"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string trimmed = PresetBarState.NormalizeName(nameBox.Text);
            if (trimmed.Length == 0)
            {
                args.Cancel = true;
                errorText.Text = UiText.Get("请输入预设名称。");
                errorText.Visibility = Visibility.Visible;
            }
        };
        dialog.Opened += (_, _) =>
        {
            nameBox.Focus(FocusState.Programmatic);
            nameBox.SelectAll();
        };

        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (_disposed || !ReferenceEquals(_document, capturedDoc)) return;

        string newName = PresetBarState.NormalizeName(nameBox.Text);
        if (string.Equals(newName, oldName, StringComparison.Ordinal)) return;

        try
        {
            if (_store.RenameLocalPreset(capturedDoc.WallpaperFileKey, oldName, newName))
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                SetStatus(UiText.Format($"已将预设“{oldName}”重命名为“{newName}”"));
            }
        }
        catch (InvalidOperationException ex)
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            SetStatus(ex.Message);
        }
    }

    private async Task OpenShareJsonDialogAsync()
    {
        var capturedDoc = _document;
        if (capturedDoc is null || XamlRoot is null) return;
        var valuesSnapshot = ClonePropertyMap(_values);

        var editor = new TextBox
        {
            Text = WallpaperPropertySerializer.ExportShareJson(valuesSnapshot),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 220, MinWidth = 360,
            FontFamily = new FontFamily("Consolas"), FontSize = 12
        };
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);

        var feedback = new TextBlock { FontSize = 12, Opacity = 0.85, Visibility = Visibility.Collapsed, IsTextSelectionEnabled = true };
        var copyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var compactBtnStyle = TryGetAppStyle("GlassCompactButtonStyle");
        var copyJsonBtn = new Button
        {
            Style = compactBtnStyle,
            Content = UiText.Get("复制 JSON"),
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        copyJsonBtn.Click += (_, _) =>
        {
            bool copied = CopyToClipboard(WallpaperPropertySerializer.ExportShareJson(valuesSnapshot));
            feedback.Text = copied ? UiText.Get("已复制 JSON 到剪贴板") : UiText.Get("剪贴板正忙，请稍后重试");
            feedback.Visibility = Visibility.Visible;
        };
        copyRow.Children.Add(copyJsonBtn);

        var copyBase64Btn = new Button
        {
            Style = compactBtnStyle,
            Content = UiText.Get("复制 Base64"),
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        copyBase64Btn.Click += (_, _) =>
        {
            bool copied = CopyToClipboard(WallpaperPropertySerializer.ExportShareBase64(valuesSnapshot));
            feedback.Text = copied ? UiText.Get("已复制 Base64 到剪贴板") : UiText.Get("剪贴板正忙，请稍后重试");
            feedback.Visibility = Visibility.Visible;
        };
        copyRow.Children.Add(copyBase64Btn);

        var pasteBtn = new Button
        {
            Style = compactBtnStyle,
            Content = UiText.Get("从剪贴板粘贴"),
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        pasteBtn.Click += async (_, _) => await SafeRunAsync(async () =>
        {
            try
            {
                var data = Clipboard.GetContent();
                if (data.Contains(StandardDataFormats.Text))
                    editor.Text = await data.GetTextAsync();
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
            {
                feedback.Text = UiText.Get("无法读取剪贴板，请稍后重试");
                feedback.Visibility = Visibility.Visible;
            }
        });
        copyRow.Children.Add(pasteBtn);

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = UiText.Get("支持直接复制或粘贴 Wallpaper Engine 的 JSON / Base64 分享预设。"),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.82
        });
        content.Children.Add(copyRow);
        content.Children.Add(editor);
        content.Children.Add(feedback);

        var dialog = new ContentDialog
        {
            Title = UiText.Get("分享与导入壁纸预设"),
            Content = content,
            PrimaryButtonText = UiText.Get("应用预设"),
            CloseButtonText = UiText.Get("关闭"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (_disposed || !ReferenceEquals(_document, capturedDoc)) return;

        try
        {
            var parsed = WallpaperPropertySerializer.ParseSharePayload(editor.Text);
            await ApplyPropertyMapAsync(parsed, UiText.Get("已导入并应用分享预设"));
        }
        catch (FormatException ex) { SetStatus(ex.Message); }
    }

    private async Task ApplyPropertyMapAsync(IReadOnlyDictionary<string, JsonNode?> incoming, string successMessage)
    {
        if (_document is null || _disposed) return;
        foreach (var (k, v) in incoming)
            _values[k] = v?.DeepClone();

        RefreshAllControlsFromValues();
        _store.RememberValues(
            _document.WallpaperFileKey,
            EffectiveMonitorIndex(),
            ClonePropertyMap(_values),
            ClonePropertyMap(_defaultValues),
            _wallpaperService.GetWallpaperEngineConfigPath());
        await ApplyWallpaperToTargetMonitorAsync(forceSwitch: !_isLoadedWallpaperActiveOnTarget);
        if (!_disposed) SetStatus(successMessage);
    }

    private async Task ResetAllPropertiesAsync()
    {
        var capturedDoc = _document;
        if (capturedDoc is null || XamlRoot is null) return;
        bool hasFx = _fxProfile.HasAnyEffect;
        var resetFxCheck = hasFx
            ? new CheckBox
            {
                Content = UiText.Get("同时重置桌面 GPU 氛围特效"),
                IsChecked = true,
                FontSize = 13
            }
            : null;
        var dialogBody = new StackPanel { Spacing = 10 };
        dialogBody.Children.Add(new TextBlock
        {
            Text = hasFx
                ? UiText.Get("确定要将当前壁纸的所有通用与自定义属性恢复默认值吗？")
                : UiText.Get("确定要将当前壁纸的所有通用、自定义属性及桌面 GPU 氛围特效全部恢复默认值吗？"),
            TextWrapping = TextWrapping.Wrap
        });
        if (resetFxCheck is not null)
            dialogBody.Children.Add(resetFxCheck);

        var confirm = new ContentDialog
        {
            Title = UiText.Get("重置壁纸属性"),
            Content = dialogBody,
            PrimaryButtonText = UiText.Get("重置"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(confirm) != ContentDialogResult.Primary) return;
        if (_disposed || !ReferenceEquals(_document, capturedDoc)) return;

        bool alsoResetFx = resetFxCheck?.IsChecked == true;
        _values = capturedDoc.CreateDefaultValues();
        _defaultValues = capturedDoc.CreateDefaultValues();
        // Persist explicit default overrides where WE config.json holds non-default values so Reset never reverts on next load
        _store.RememberValues(
            capturedDoc.WallpaperFileKey,
            EffectiveMonitorIndex(),
            ClonePropertyMap(_values),
            ClonePropertyMap(_defaultValues),
            _wallpaperService.GetWallpaperEngineConfigPath());
        if (alsoResetFx)
            ResetFxProfileToDefault(commitImmediately: true);
        RefreshAllControlsFromValues();
        await ApplyWallpaperToTargetMonitorAsync(forceSwitch: !_isLoadedWallpaperActiveOnTarget);
        if (!_disposed) SetStatus(alsoResetFx
            ? UiText.Get("已恢复默认属性与氛围特效并应用")
            : UiText.Get("已恢复默认壁纸属性并应用（已保留桌面氛围特效）"));
    }

    private async Task SyncCurrentToEngineAsync()
    {
        var capturedDoc = _document;
        if (capturedDoc is null || XamlRoot is null) return;
        string? exe = _wallpaperService.GetWallpaperEnginePath();
        if (string.IsNullOrEmpty(exe)) { SetStatus(UiText.Get("未找到 Wallpaper Engine。")); return; }

        var confirm = new ContentDialog
        {
            Title = UiText.Get("同步写回 Wallpaper Engine"),
            Content = UiText.Get("将把当前壁纸的属性和本地预设安全写入 Wallpaper Engine 的 config.json（自动备份）。如果 WE 正在运行，会先从托盘安全退出并在写完后静默重启。"),
            PrimaryButtonText = UiText.Get("同步并写回"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(confirm) != ContentDialogResult.Primary) return;
        if (_disposed || !ReferenceEquals(_document, capturedDoc)) return;

        try
        {
            SetStatus(UiText.Get("正在安全同步到 Wallpaper Engine…"));
            var valuesSnapshot = ClonePropertyMap(_values);
            int effMon = EffectiveMonitorIndex();
            var presets = _store.ListPresets(capturedDoc.WallpaperFileKey, _wallpaperService.GetWallpaperEngineConfigPath());
            await _store.SyncToWallpaperEngineAsync(exe, capturedDoc.WallpaperFileKey, effMon, valuesSnapshot, presetsToSync: presets);
            if (!_disposed) SetStatus(UiText.Get("已同步写回 WE config.json 并重启 WE"));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!_disposed) SetStatus(ex.Message);
        }
    }

    private async Task OpenApplyToAllDialogAsync()
    {
        var capturedDoc = _document;
        if (capturedDoc is null || XamlRoot is null) return;
        string? exe = _wallpaperService.GetWallpaperEnginePath();

        var allLibrary = _viewModel.AllWallpapersSnapshot;
        var filteredList = FilteredWallpapersProvider?.Invoke() ?? _viewModel.Wallpapers.ToArray();
        var selectedList = SelectedWallpapersProvider?.Invoke() ?? [];
        var savedPresets = _store.ListPresets(capturedDoc.WallpaperFileKey, _wallpaperService.GetWallpaperEngineConfigPath());
        var currentValuesSnapshot = ClonePropertyMap(_values);
        var currentFxSnapshot = _fxProfile.CloneNormalized();
        bool hasFxCoordinator = _fxCoordinator is not null;

        var content = new StackPanel { Spacing = 10, MinWidth = 370 };

        // 1. Source selector (current wallpaper or any saved preset)
        var sourceStack = new StackPanel { Spacing = 4 };
        sourceStack.Children.Add(new TextBlock
        {
            Text = UiText.Get("参数来源"),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        var sourceCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
        sourceCombo.Items.Add(new ComboBoxItem
        {
            Content = UiText.Get("当前壁纸参数"),
            Tag = (IReadOnlyDictionary<string, JsonNode?>)currentValuesSnapshot
        });
        foreach (var preset in savedPresets)
        {
            string label = preset.IsFromEngine ? $"{preset.Name}  [WE]" : preset.Name;
            sourceCombo.Items.Add(new ComboBoxItem
            {
                Content = UiText.Format($"预设：{label}"),
                Tag = preset.Properties
            });
        }
        sourceCombo.SelectedIndex = 0;
        sourceStack.Children.Add(sourceCombo);
        content.Children.Add(sourceStack);

        // 2. Module mask checkboxes (including unified Desktop GPU Atmosphere FX!)
        var moduleStack = new StackPanel { Spacing = 4 };
        moduleStack.Children.Add(new TextBlock
        {
            Text = UiText.Get("勾选要应用的模块"),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        var moduleGrid = new Grid { ColumnSpacing = 12, RowSpacing = 2 };
        moduleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        moduleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        moduleGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        moduleGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        moduleGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var cbColor = new CheckBox { Content = UiText.Get("调色与滤镜"), IsChecked = false, FontSize = 12 };
        var cbAlign = new CheckBox { Content = UiText.Get("画面对齐与缩放"), IsChecked = true, FontSize = 12 };
        var cbPlayback = new CheckBox { Content = UiText.Get("播放与音量"), IsChecked = true, FontSize = 12 };
        var cbParallax = new CheckBox { Content = UiText.Get("视差与其他"), IsChecked = false, FontSize = 12 };
        var cbGpuFx = new CheckBox
        {
            Content = currentFxSnapshot.IsActive
                ? UiText.Get("桌面 GPU 氛围特效（应用当前特效）")
                : UiText.Get("桌面 GPU 氛围特效（清除特效）"),
            IsChecked = hasFxCoordinator && currentFxSnapshot.IsActive,
            IsEnabled = hasFxCoordinator,
            FontSize = 12
        };
        SetColumn(cbColor, 0); SetRow(cbColor, 0); moduleGrid.Children.Add(cbColor);
        SetColumn(cbAlign, 1); SetRow(cbAlign, 0); moduleGrid.Children.Add(cbAlign);
        SetColumn(cbPlayback, 0); SetRow(cbPlayback, 1); moduleGrid.Children.Add(cbPlayback);
        SetColumn(cbParallax, 1); SetRow(cbParallax, 1); moduleGrid.Children.Add(cbParallax);
        SetColumn(cbGpuFx, 0); SetRow(cbGpuFx, 2); SetColumnSpan(cbGpuFx, 2); moduleGrid.Children.Add(cbGpuFx);
        moduleStack.Children.Add(moduleGrid);
        content.Children.Add(moduleStack);

        // 3. Target scope selector
        var scopeStack = new StackPanel { Spacing = 4 };
        scopeStack.Children.Add(new TextBlock
        {
            Text = UiText.Get("应用范围"),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        var rbFiltered = new RadioButton
        {
            Content = UiText.Format($"当前主列表筛选结果 ({filteredList.Count} 张)"),
            GroupName = "BatchScope",
            IsChecked = filteredList.Count > 0 && selectedList.Count == 0,
            IsEnabled = filteredList.Count > 0,
            FontSize = 12
        };
        var rbSelected = new RadioButton
        {
            Content = UiText.Format($"当前多选壁纸 ({selectedList.Count} 张)"),
            GroupName = "BatchScope",
            IsChecked = selectedList.Count > 0,
            IsEnabled = selectedList.Count > 0,
            FontSize = 12
        };
        var rbAspect = new RadioButton
        {
            Content = UiText.Get("按画面比例筛选"),
            GroupName = "BatchScope",
            FontSize = 12
        };
        var aspectCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
            Margin = new Thickness(28, 0, 0, 2),
            IsEnabled = false,
            PlaceholderText = UiText.Get("正在统计各比例壁纸数量…")
        };
        var rbLibrary = new RadioButton
        {
            Content = UiText.Format($"全部在库壁纸 ({allLibrary.Count} 张)"),
            GroupName = "BatchScope",
            IsChecked = filteredList.Count == 0 && selectedList.Count == 0,
            FontSize = 12
        };
        scopeStack.Children.Add(rbFiltered);
        scopeStack.Children.Add(rbSelected);
        scopeStack.Children.Add(rbAspect);
        scopeStack.Children.Add(aspectCombo);
        scopeStack.Children.Add(rbLibrary);
        content.Children.Add(scopeStack);

        // 4. Dry-run summary & backup notice
        var previewText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(previewText, FontNumeralAlignment.Tabular);
        var backupNotice = new TextBlock
        {
            Text = UiText.Get("写入前将自动备份 Wallpaper Engine 的 config.json（.previous）。如 WE 正在运行，将安全退出并在完成后静默重启。"),
            FontSize = 12,
            Foreground = _glassBrushes.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var summaryCard = new Border
        {
            Background = _studioCardBgBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 7, 9, 7),
            Child = new StackPanel { Spacing = 3, Children = { previewText, backupNotice } }
        };
        content.Children.Add(summaryCard);

        var dialog = new ContentDialog
        {
            Title = UiText.Get("批量应用预设与通用设置"),
            Content = content,
            PrimaryButtonText = UiText.Get("确认写入"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        WallpaperConfigModuleMask GetMask()
        {
            var mask = WallpaperConfigModuleMask.None;
            if (cbColor.IsChecked == true) mask |= WallpaperConfigModuleMask.ColorAndFilter;
            if (cbAlign.IsChecked == true) mask |= WallpaperConfigModuleMask.AlignmentAndZoom;
            if (cbPlayback.IsChecked == true) mask |= WallpaperConfigModuleMask.PlaybackAndAudio;
            if (cbParallax.IsChecked == true) mask |= WallpaperConfigModuleMask.ParallaxAndMisc;
            return mask;
        }

        WallpaperBatchTargetScope GetScope() =>
            rbSelected.IsChecked == true ? WallpaperBatchTargetScope.CurrentSelection
            : rbAspect.IsChecked == true ? WallpaperBatchTargetScope.AspectRatioBucket
            : rbLibrary.IsChecked == true ? WallpaperBatchTargetScope.EntireLibrary
            : WallpaperBatchTargetScope.CurrentFilteredList;

        WallpaperAspectBucket GetBucket() =>
            aspectCombo.SelectedItem is ComboBoxItem { Tag: WallpaperAspectBucket b } ? b : WallpaperAspectBucket.Standard16x9;

        IReadOnlyDictionary<string, JsonNode?> GetSourceProps() =>
            sourceCombo.SelectedItem is ComboBoxItem { Tag: IReadOnlyDictionary<string, JsonNode?> dict } ? dict : currentValuesSnapshot;

        Dictionary<WallpaperAspectBucket, int>? cachedBucketCounts = null;
        int monitorCount = Math.Max(1, _monitorService.GetMonitorCount());

        void UpdateSummary()
        {
            aspectCombo.IsEnabled = rbAspect.IsChecked == true && cachedBucketCounts is not null;
            var mask = GetMask();
            var scope = GetScope();
            var sourceProps = GetSourceProps();
            var extracted = WallpaperConfigStore.ExtractModuleProperties(sourceProps, mask);
            bool includeGpuFx = hasFxCoordinator && cbGpuFx.IsChecked == true;
            bool hasWeWrites = mask != WallpaperConfigModuleMask.None && extracted.Count > 0;

            if (!hasWeWrites && !includeGpuFx)
            {
                previewText.Text = UiText.Get("请至少勾选一个包含有效参数的模块。");
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            if (hasWeWrites && string.IsNullOrEmpty(exe))
            {
                previewText.Text = UiText.Get("未找到 Wallpaper Engine，仅可单独批量应用桌面 GPU 氛围特效。");
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            int estCount = scope switch
            {
                WallpaperBatchTargetScope.CurrentFilteredList => filteredList.Count,
                WallpaperBatchTargetScope.CurrentSelection => selectedList.Count,
                WallpaperBatchTargetScope.AspectRatioBucket => cachedBucketCounts is not null && cachedBucketCounts.TryGetValue(GetBucket(), out int c) ? c : 0,
                WallpaperBatchTargetScope.EntireLibrary => allLibrary.Count,
                _ => 0
            };

            if (scope == WallpaperBatchTargetScope.AspectRatioBucket && cachedBucketCounts is null)
            {
                previewText.Text = UiText.Get("正在统计各画面比例壁纸数量…");
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            if (estCount == 0)
            {
                previewText.Text = UiText.Get("当前范围没有可写入的壁纸。");
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            if (hasWeWrites && includeGpuFx)
            {
                previewText.Text = UiText.Format($"预计写入 {estCount} 张壁纸 · {extracted.Count} 项 WE 参数 + GPU 氛围特效（覆盖 {monitorCount} 个显示器槽位）");
                backupNotice.Text = UiText.Get("写入前将自动备份 Wallpaper Engine 的 config.json（.previous）。如 WE 正在运行，将安全退出并在完成后静默重启。");
            }
            else if (includeGpuFx)
            {
                previewText.Text = UiText.Format($"预计为 {estCount} 张壁纸即时套用当前桌面 GPU 氛围特效");
                backupNotice.Text = UiText.Get("仅写入桌面 GPU 氛围特效，免重启 Wallpaper Engine 并立即生效。");
            }
            else
            {
                previewText.Text = UiText.Format($"预计写入 {estCount} 张壁纸 · {extracted.Count} 项参数（覆盖 {monitorCount} 个显示器槽位）");
                backupNotice.Text = UiText.Get("写入前将自动备份 Wallpaper Engine 的 config.json（.previous）。如 WE 正在运行，将安全退出并在完成后静默重启。");
            }
            dialog.IsPrimaryButtonEnabled = true;
        }

        // Wire live summary updates
        sourceCombo.SelectionChanged += (_, _) => UpdateSummary();
        cbColor.Click += (_, _) => UpdateSummary();
        cbAlign.Click += (_, _) => UpdateSummary();
        cbPlayback.Click += (_, _) => UpdateSummary();
        cbParallax.Click += (_, _) => UpdateSummary();
        cbGpuFx.Click += (_, _) => UpdateSummary();
        rbFiltered.Checked += (_, _) => UpdateSummary();
        rbSelected.Checked += (_, _) => UpdateSummary();
        rbAspect.Checked += (_, _) => UpdateSummary();
        rbLibrary.Checked += (_, _) => UpdateSummary();
        aspectCombo.SelectionChanged += (_, _) => UpdateSummary();

        // Populate aspect-ratio buckets lazily off the UI thread so dialog opens instantaneously
        using var bucketCts = new System.Threading.CancellationTokenSource();
        var bucketToken = bucketCts.Token;
        _ = Task.Run(() => WallpaperAspectClassifier.Shared.SummarizeBuckets(allLibrary), bucketToken)
            .ContinueWith(t =>
            {
                if (t.IsCanceled || t.IsFaulted || bucketToken.IsCancellationRequested) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (bucketToken.IsCancellationRequested || _disposed) return;
                    cachedBucketCounts = t.Result;
                    aspectCombo.Items.Clear();
                    var orderedBuckets = new[]
                    {
                        WallpaperAspectBucket.Standard16x9,
                        WallpaperAspectBucket.Tall16x10,
                        WallpaperAspectBucket.Ultrawide21x9,
                        WallpaperAspectBucket.Classic4x3OrSquare,
                        WallpaperAspectBucket.Portrait,
                        WallpaperAspectBucket.Unknown
                    };
                    int bestIdx = 0;
                    int bestCount = -1;
                    for (int i = 0; i < orderedBuckets.Length; i++)
                    {
                        var b = orderedBuckets[i];
                        int cnt = cachedBucketCounts.GetValueOrDefault(b, 0);
                        if (cnt == 0 && b == WallpaperAspectBucket.Unknown) continue;
                        aspectCombo.Items.Add(new ComboBoxItem
                        {
                            Content = UiText.Format($"{WallpaperAspectClassifier.GetBucketLabel(b)} · {cnt} 张"),
                            Tag = b
                        });
                        if (cnt > bestCount) { bestCount = cnt; bestIdx = aspectCombo.Items.Count - 1; }
                    }
                    if (aspectCombo.Items.Count > 0) aspectCombo.SelectedIndex = Math.Max(0, bestIdx);
                    aspectCombo.PlaceholderText = UiText.Get("选择画面比例");
                    UpdateSummary();
                });
            }, TaskScheduler.Default);

        UpdateSummary();
        var result = await TryShowDialogAsync(dialog);
        bucketCts.Cancel();
        if (result != ContentDialogResult.Primary || _disposed) return;

        var selectedMask = GetMask();
        bool applyGpuFx = hasFxCoordinator && cbGpuFx.IsChecked == true;
        var sourcePropsSnapshot = ClonePropertyMap(GetSourceProps());
        var extractedWeProps = WallpaperConfigStore.ExtractModuleProperties(sourcePropsSnapshot, selectedMask);
        bool applyWe = selectedMask != WallpaperConfigModuleMask.None && extractedWeProps.Count > 0;
        if (!applyWe && !applyGpuFx) return;

        var request = new WallpaperBatchRequest
        {
            Scope = GetScope(),
            ModuleMask = selectedMask,
            SourceProperties = sourcePropsSnapshot,
            TargetAspectBucket = GetBucket(),
            FilteredWallpapers = filteredList,
            SelectedWallpapers = selectedList,
            AllLibraryWallpapers = allLibrary,
            IncludeCurrentWallpaper = true,
            MonitorCount = monitorCount
        };

        try
        {
            int fxUpdated = 0;
            if (applyGpuFx && _fxCoordinator is not null)
            {
                var dryRun = await Task.Run(() => WallpaperConfigStore.BuildBatchDryRunPreview(request));
                var targetKeys = dryRun.Targets.Select(t => t.WallpaperFileKey).ToArray();
                fxUpdated = _fxCoordinator.BatchApplyAndRefresh(targetKeys, currentFxSnapshot);
            }

            if (applyWe && !string.IsNullOrEmpty(exe))
            {
                SetStatus(UiText.Get("正在安全批量写入所选壁纸…"));
                bool sourceIsCurrent = sourceCombo.SelectedIndex == 0;
                var applyResult = await _store.ApplyBatchToWallpaperEngineAsync(
                    exe,
                    request,
                    currentWallpaperFileKey: sourceIsCurrent ? capturedDoc.WallpaperFileKey : null,
                    currentMonitorIndex: EffectiveMonitorIndex(),
                    currentValues: sourceIsCurrent ? currentValuesSnapshot : null);
                if (!_disposed)
                {
                    SetStatus(applyResult.Cancelled
                        ? UiText.Get("已取消批量写入")
                        : applyGpuFx
                            ? UiText.Format($"已批量写入 {applyResult.UpdatedWallpapers} 张壁纸（{applyResult.AppliedPropertyKeys.Count} 项参数 + GPU 氛围特效）并重启 WE")
                            : UiText.Format($"已批量写入 {applyResult.UpdatedWallpapers} 张壁纸（{applyResult.AppliedPropertyKeys.Count} 项参数）并重启 WE"));
                }
            }
            else if (applyGpuFx && !_disposed)
            {
                SetStatus(UiText.Format($"已为 {fxUpdated} 张壁纸应用桌面 GPU 氛围特效（免重启 WE）"));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!_disposed) SetStatus(ex.Message);
        }
    }

    private void RefreshAllControlsFromValues()
    {
        _suppressEvents = true;
        try
        {
            foreach (var binding in _bindings)
            {
                if (!binding.Definition.IsValueProperty) continue;
                _values.TryGetValue(binding.Definition.Key, out var node);
                binding.RefreshControl(node);
            }
        }
        finally { _suppressEvents = false; }
        SyncStudioV2AfterFullRefresh();
        ApplyFilterAndConditions(fullPass: true);
    }

    private static bool CopyToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch (COMException)
        {
            return false;
        }
    }
}
