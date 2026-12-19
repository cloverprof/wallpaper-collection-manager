using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        saveItem.Click += async (_, _) => await SavePresetDialogAsync();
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
            item.Click += async (_, _) => await ApplyPropertyMapAsync(captured.Properties, UiText.Format($"已加载预设“{captured.Name}”"));
            _presetsMenu.Items.Add(item);
        }

        var localPresets = presets.Where(p => !p.IsFromEngine).ToList();
        if (localPresets.Count > 0)
        {
            _presetsMenu.Items.Add(new MenuFlyoutSeparator());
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
        if (_document is null || XamlRoot is null) return;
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            string name = nameBox.Text.Trim();
            _store.SaveLocalPreset(_document.WallpaperFileKey, name, _values);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            SetStatus(UiText.Format($"已保存预设“{name}”（免重启 WE）"));
        }
        catch (InvalidOperationException ex)
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            SetStatus(ex.Message);
        }
    }

    private async Task OpenShareJsonDialogAsync()
    {
        if (_document is null || XamlRoot is null) return;

        var editor = new TextBox
        {
            Text = WallpaperPropertySerializer.ExportShareJson(_values),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 220, MinWidth = 360,
            FontFamily = new FontFamily("Consolas"), FontSize = 11.5
        };
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);

        var feedback = new TextBlock { FontSize = 11.5, Opacity = 0.85, Visibility = Visibility.Collapsed };
        var copyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var copyJsonBtn = new Button { Content = UiText.Get("复制 JSON"), Height = 30, FontSize = 12 };
        copyJsonBtn.Click += (_, _) =>
        {
            CopyToClipboard(WallpaperPropertySerializer.ExportShareJson(_values));
            feedback.Text = UiText.Get("已复制 JSON 到剪贴板");
            feedback.Visibility = Visibility.Visible;
        };
        copyRow.Children.Add(copyJsonBtn);

        var copyBase64Btn = new Button { Content = UiText.Get("复制 Base64"), Height = 30, FontSize = 12 };
        copyBase64Btn.Click += (_, _) =>
        {
            CopyToClipboard(WallpaperPropertySerializer.ExportShareBase64(_values));
            feedback.Text = UiText.Get("已复制 Base64 到剪贴板");
            feedback.Visibility = Visibility.Visible;
        };
        copyRow.Children.Add(copyBase64Btn);

        var pasteBtn = new Button { Content = UiText.Get("从剪贴板粘贴"), Height = 30, FontSize = 12 };
        pasteBtn.Click += async (_, _) =>
        {
            var data = Clipboard.GetContent();
            if (data.Contains(StandardDataFormats.Text))
                editor.Text = await data.GetTextAsync();
        };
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var parsed = WallpaperPropertySerializer.ParseSharePayload(editor.Text);
            await ApplyPropertyMapAsync(parsed, UiText.Get("已导入并应用分享预设"));
        }
        catch (FormatException ex) { SetStatus(ex.Message); }
    }

    private async Task ApplyPropertyMapAsync(IReadOnlyDictionary<string, JsonNode?> incoming, string successMessage)
    {
        if (_document is null) return;
        foreach (var (k, v) in incoming)
            _values[k] = v?.DeepClone();

        RefreshAllControlsFromValues();
        _store.RememberValues(_document.WallpaperFileKey, EffectiveMonitorIndex(), _values, _defaultValues);
        await ApplyWallpaperToTargetMonitorAsync(forceSwitch: !_isLoadedWallpaperActiveOnTarget);
        SetStatus(successMessage);
    }

    private async Task ResetAllPropertiesAsync()
    {
        if (_document is null || XamlRoot is null) return;
        var confirm = new ContentDialog
        {
            Title = UiText.Get("重置壁纸属性"),
            Content = UiText.Get("确定要将当前壁纸的所有通用和自定义属性恢复默认值吗？"),
            PrimaryButtonText = UiText.Get("重置"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        _values = _document.CreateDefaultValues();
        _store.ClearRememberedValues(_document.WallpaperFileKey, EffectiveMonitorIndex());
        RefreshAllControlsFromValues();
        await ApplyWallpaperToTargetMonitorAsync(forceSwitch: !_isLoadedWallpaperActiveOnTarget);
        SetStatus(UiText.Get("已恢复默认属性并应用"));
    }

    private async Task SyncCurrentToEngineAsync()
    {
        if (_document is null || XamlRoot is null) return;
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
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            SetStatus(UiText.Get("正在安全同步到 Wallpaper Engine…"));
            var presets = _store.ListPresets(_document.WallpaperFileKey, _wallpaperService.GetWallpaperEngineConfigPath());
            await _store.SyncToWallpaperEngineAsync(exe, _document.WallpaperFileKey, EffectiveMonitorIndex(), _values, presetsToSync: presets);
            SetStatus(UiText.Get("已同步写回 WE config.json 并重启 WE"));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task OpenApplyToAllDialogAsync()
    {
        if (_document is null || XamlRoot is null) return;
        string? exe = _wallpaperService.GetWallpaperEnginePath();
        if (string.IsNullOrEmpty(exe)) { SetStatus(UiText.Get("未找到 Wallpaper Engine。")); return; }

        var items = new (string Label, string[] Keys)[]
        {
            (UiText.Get("音量"), ["volume"]),
            (UiText.Get("播放速度"), ["rate"]),
            (UiText.Get("对齐与缩放"), ["alignment", "alignmentposition", "alignmentx", "alignmenty", "alignmentz", "alignmentfliph"]),
            (UiText.Get("颜色调整（亮度/对比度/饱和度/色相）"), ["wec_e", "wec_brs", "wec_con", "wec_sa", "wec_hue"]),
            (UiText.Get("图像滤镜与强度"), ["wcc_v", "wcc_amt"]),
            (UiText.Get("鼠标视差"), ["cameraparallax"])
        };

        var checkStack = new StackPanel { Spacing = 6 };
        checkStack.Children.Add(new TextBlock
        {
            Text = UiText.Get("勾选要批量写入全库壁纸的通用设置（写入 WE config.json 时会安全退出并重启 WE）："),
            TextWrapping = TextWrapping.Wrap, FontSize = 12
        });

        var boxes = new List<(CheckBox Box, string[] Keys)>();
        foreach (var (label, keys) in items)
        {
            var cb = new CheckBox { Content = label, IsChecked = keys[0] is "volume" or "alignment" };
            boxes.Add((cb, keys));
            checkStack.Children.Add(cb);
        }

        var dialog = new ContentDialog
        {
            Title = UiText.Get("应用通用设置到所有壁纸"),
            Content = checkStack,
            PrimaryButtonText = UiText.Get("写入全库"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var selectedProps = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cb, keys) in boxes)
        {
            if (cb.IsChecked != true) continue;
            foreach (string key in keys)
                if (_values.TryGetValue(key, out var val) && val is not null)
                    selectedProps[key] = val.DeepClone();
        }
        if (selectedProps.Count == 0) { SetStatus(UiText.Get("请至少勾选一项要应用的设置。")); return; }

        try
        {
            SetStatus(UiText.Get("正在写入全库壁纸默认设置…"));
            string[] fileKeys = await Task.Run(ResolveAllLibraryFileKeys);
            int monitorCount = Math.Max(1, _monitorService.GetMonitorCount());
            await _store.SyncToWallpaperEngineAsync(
                exe, _document.WallpaperFileKey, EffectiveMonitorIndex(), _values,
                applyToAllFileKeys: fileKeys, applyToAllProperties: selectedProps, monitorCount: monitorCount);
            SetStatus(UiText.Format($"已将所选设置写入 {fileKeys.Length} 张壁纸并重启 WE"));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus(ex.Message);
        }
    }

    private string[] ResolveAllLibraryFileKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in _viewModel.AllWallpapersSnapshot)
        {
            if (string.IsNullOrWhiteSpace(w.ProjectJsonPath) || !File.Exists(w.ProjectJsonPath)) continue;
            try
            {
                string dir = Path.GetDirectoryName(w.ProjectJsonPath)!;
                using var stream = File.OpenRead(w.ProjectJsonPath);
                using var doc = JsonDocument.Parse(stream);
                string type = doc.RootElement.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String
                    ? tp.GetString()?.Trim().ToLowerInvariant() ?? "scene" : "scene";
                keys.Add(WallpaperConfigSchema.ResolveWallpaperFileKey(w.ProjectJsonPath, dir, doc.RootElement, type));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return keys.ToArray();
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
        ApplyFilterAndConditions(fullPass: true);
    }

    private static void CopyToClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
