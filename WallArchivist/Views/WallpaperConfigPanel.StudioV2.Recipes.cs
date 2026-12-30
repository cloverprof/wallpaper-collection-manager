using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    private static readonly FontFamily StudioMonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private DeckChipWrapPanel? _recipeChipsHost;
    private TextBlock? _recipeEmptyText;

    private void ResetRecipeReferences()
    {
        _recipeChipsHost = null;
        _recipeEmptyText = null;
    }

    // =========================================================================
    // CUSTOM FILTER RECIPES SHELF & UNIFIED SHARE SERIALIZATION
    // =========================================================================

    private FrameworkElement BuildRecipeShelf()
    {
        var root = new StackPanel { Spacing = 7 };
        _recipeShelf = root;
        // A. Custom Filter Recipes strip (unified WE Color/LUT + Desktop GPU FX recipes)
        var recipeHeader = new Grid { ColumnSpacing = 6 };
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var recipeTitle = new TextBlock
        {
            Text = UiText.Get("自定义滤镜"),
            FontSize = 13,
            LineHeight = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        };
        RegisterScrolledShadowTarget(recipeTitle);
        recipeHeader.Children.Add(recipeTitle);

        var importRecipeBtn = new Button
        {
            Content = UiText.Get("导入"),
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5)
        };
        importRecipeBtn.Click += async (_, _) => await SafeRunAsync(OpenImportFilterRecipeDialogAsync);
        SetColumn(importRecipeBtn, 1);
        recipeHeader.Children.Add(importRecipeBtn);

        root.Children.Add(recipeHeader);

        _recipeChipsHost = new DeckChipWrapPanel
        {
            HorizontalSpacing = 5,
            VerticalSpacing = 5
        };
        root.Children.Add(_recipeChipsHost);

        _recipeEmptyText = new TextBlock
        {
            Text = UiText.Get("暂无自定义滤镜，调整调色或桌面氛围特效后可一键保存复用。"),
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(_recipeEmptyText);

        RefreshRecipeChips();
        return root;
    }

    private void RefreshRecipeChips()
    {
        if (_recipeChipsHost is null || _recipeEmptyText is null) return;
        _recipeChipsHost.Children.Clear();

        var recipes = _store.ListFilterRecipes();
        var fxRecipes = _fxCoordinator?.Store.ListCustomRecipes() ?? [];
        var fxById = new Dictionary<string, CustomFxRecipe>(StringComparer.OrdinalIgnoreCase);
        var fxByName = new Dictionary<string, CustomFxRecipe>(StringComparer.OrdinalIgnoreCase);
        foreach (var fr in fxRecipes)
        {
            if (!string.IsNullOrWhiteSpace(fr.Id)) fxById[fr.Id] = fr;
            if (!string.IsNullOrWhiteSpace(fr.Name)) fxByName[fr.Name] = fr;
        }

        _recipeEmptyText.Visibility = recipes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var recipe in recipes)
        {
            bool hasFx = (fxById.TryGetValue(recipe.Id, out var matchedFx) || fxByName.TryGetValue(recipe.Name, out matchedFx))
                && matchedFx.FxProfile.IsActive;
            var lutDesc = WallpaperColorFilters.FindById(recipe.BaseLutId) ?? WallpaperColorFilters.AllDescriptors[0];
            var chipContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            chipContent.Children.Add(new Border
            {
                Width = 20, Height = 16, CornerRadius = new CornerRadius(3),
                Background = MoodSwatch(lutDesc.AccentHex),
                VerticalAlignment = VerticalAlignment.Center
            });
            chipContent.Children.Add(new TextBlock
            {
                Text = recipe.Name,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (hasFx)
            {
                chipContent.Children.Add(new FontIcon
                {
                    Glyph = "\uE734",
                    FontSize = 10,
                    Opacity = 0.82,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            var menu = UiFlyouts.CreateMenu();
            var captured = recipe;
            var renameItem = new MenuFlyoutItem { Text = UiText.Get("重命名"), Icon = new FontIcon { Glyph = "\uE8AC" } };
            renameItem.Click += async (_, _) => await SafeRunAsync(() => RenameFilterRecipeDialogAsync(captured));
            menu.Items.Add(renameItem);

            var shareItem = new MenuFlyoutItem { Text = UiText.Get("导出分享字符串…"), Icon = new FontIcon { Glyph = "\uE72D" } };
            shareItem.Click += async (_, _) => await SafeRunAsync(() => ExportFilterRecipeDialogAsync(captured));
            menu.Items.Add(shareItem);

            menu.Items.Add(new MenuFlyoutSeparator());
            var deleteItem = new MenuFlyoutItem { Text = UiText.Get("删除"), Icon = new FontIcon { Glyph = "\uE74D" } };
            deleteItem.Click += (_, _) =>
            {
                bool deletedWe = _store.DeleteFilterRecipe(captured.Id);
                _fxCoordinator?.Store.DeleteCustomRecipe(captured.Id);
                _fxCoordinator?.Store.DeleteCustomRecipe(captured.Name);
                if (deletedWe)
                {
                    RefreshRecipeChips();
                    SetStatus(UiText.Format($"已删除自定义滤镜“{captured.Name}”"));
                }
            };
            menu.Items.Add(deleteItem);

            var chipBtn = new Button
            {
                Height = 28,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(5),
                Background = _studioChipBgBrush,
                BorderBrush = _studioCardBorderBrush,
                BorderThickness = new Thickness(1),
                Content = chipContent,
                ContextFlyout = menu
            };
            ToolTipService.SetToolTip(chipBtn, hasFx
                ? UiText.Format($"左键应用“{recipe.Name}”（含桌面 GPU 氛围特效）· 右键重命名 / 导出 / 删除")
                : UiText.Format($"左键应用“{recipe.Name}” · 右键重命名 / 导出 / 删除"));
            chipBtn.Click += async (_, _) => await SafeRunAsync(() => ApplyFilterRecipeAsync(captured));
            _recipeChipsHost.Children.Add(chipBtn);
        }
    }

    private async Task ApplyFilterRecipeAsync(WallpaperFilterRecipe recipe)
    {
        if (_document is null || _disposed) return;
        _baseBrightness = recipe.Brightness;
        _baseContrast = recipe.Contrast;
        _shadowMood = recipe.ShadowMood;
        _activeLutId = recipe.BaseLutId;

        var delta = _store.ApplyFilterRecipeToConfig(recipe, _values);
        _suppressShadowMoodSync = true;
        _suppressEvents = true;
        try
        {
            if (_shadowMoodSlider is not null) _shadowMoodSlider.Value = Math.Round(_shadowMood * 100);
            UpdateShadowMoodLabel();
            foreach (var (key, node) in delta)
            {
                if (_bindingByKey.TryGetValue(key, out var binding))
                    binding.RefreshControl(node);
            }
            UpdateActiveLutCard();
            PopulateLutList();
        }
        finally
        {
            _suppressEvents = false;
            _suppressShadowMoodSync = false;
        }

        // Restore paired Desktop GPU Atmosphere FX profile (or reset cleanly if recipe has no GPU FX)
        var pairedFx = FindPairedFxRecipe(recipe.Id, recipe.Name);
        _fxProfile = pairedFx is not null ? pairedFx.FxProfile.CloneNormalized() : WallpaperFxProfile.CreateDefault();
        SyncFxStudioControlsFromProfile();
        CommitFxProfileImmediately();

        ApplyFilterAndConditions(fullPass: true);
        _store.RememberValues(
            _document.WallpaperFileKey,
            EffectiveMonitorIndex(),
            ClonePropertyMap(_values),
            ClonePropertyMap(_defaultValues),
            _wallpaperService.GetWallpaperEngineConfigPath());
        if (_isLoadedWallpaperActiveOnTarget)
            await ApplyWallpaperToTargetMonitorAsync(forceSwitch: false);
        if (!_disposed)
        {
            SetStatus(_isLoadedWallpaperActiveOnTarget
                ? UiText.Format($"已应用自定义滤镜“{recipe.Name}”")
                : UiText.Format($"已保存自定义滤镜“{recipe.Name}”（未切换桌面）"));
        }
    }

    private async Task OpenSaveFilterRecipeDialogAsync()
    {
        var capturedDoc = _document;
        if (capturedDoc is null || XamlRoot is null) return;
        var nameBox = new TextBox
        {
            PlaceholderText = UiText.Get("例如：夜间护眼冷调 / 日落胶片"),
            MinWidth = 280
        };
        var dialog = new ContentDialog
        {
            Title = UiText.Get("保存为自定义滤镜"),
            Content = nameBox,
            PrimaryButtonText = UiText.Get("保存"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (_disposed || !ReferenceEquals(_document, capturedDoc)) return;

        string name = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetStatus(UiText.Get("请输入滤镜名称。"));
            return;
        }

        try
        {
            // Respect wec_e: when WE color options are OFF, save neutral 50s instead of hidden stale slider values
            bool colorEnabled = ReadBool(_values.GetValueOrDefault("wec_e"), false);
            var recipe = new WallpaperFilterRecipe
            {
                Name = name,
                Brightness = colorEnabled ? _baseBrightness : 50,
                Contrast = colorEnabled ? _baseContrast : 50,
                Saturation = colorEnabled ? ReadIntValue(_values, "wec_sa", 50) : 50,
                HueShift = colorEnabled ? ReadIntValue(_values, "wec_hue", 50) : 50,
                ShadowMood = colorEnabled ? _shadowMood : 0.0,
                BaseLutId = ReadStringValue(_values, "wcc_v", ""),
                LutStrength = ReadIntValue(_values, "wcc_amt", 100)
            };
            var saved = _store.SaveFilterRecipe(recipe);

            if (_fxCoordinator is not null)
            {
                _fxCoordinator.Store.SaveCustomRecipe(new CustomFxRecipe
                {
                    Id = saved.Id,
                    Name = saved.Name,
                    FxProfile = _fxProfile.CloneNormalized(),
                    WeProperties = WallpaperColorFilters.ToWePropertyDelta(saved)
                });
            }

            RefreshRecipeChips();
            SetStatus(_fxProfile.IsActive
                ? UiText.Format($"已保存自定义滤镜“{name}”（含桌面 GPU 氛围特效）")
                : UiText.Format($"已保存自定义滤镜“{name}”"));
        }
        catch (InvalidOperationException ex) { SetStatus(ex.Message); }
    }

    private async Task RenameFilterRecipeDialogAsync(WallpaperFilterRecipe recipe)
    {
        if (XamlRoot is null) return;
        var nameBox = new TextBox { Text = recipe.Name, MinWidth = 260 };
        var dialog = new ContentDialog
        {
            Title = UiText.Get("重命名自定义滤镜"),
            Content = nameBox,
            PrimaryButtonText = UiText.Get("保存"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary || _disposed) return;
        string newName = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName)) return;

        try
        {
            string oldName = recipe.Name;
            var updated = recipe.CloneNormalized();
            updated.Name = newName;
            var saved = _store.SaveFilterRecipe(updated);

            if (_fxCoordinator is not null)
            {
                var paired = FindPairedFxRecipe(saved.Id, oldName);
                if (paired is not null)
                {
                    paired.Id = saved.Id;
                    paired.Name = saved.Name;
                    _fxCoordinator.Store.SaveCustomRecipe(paired);
                }
            }

            RefreshRecipeChips();
            SetStatus(UiText.Format($"已重命名为“{newName}”"));
        }
        catch (InvalidOperationException ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task ExportFilterRecipeDialogAsync(WallpaperFilterRecipe recipe)
    {
        if (XamlRoot is null) return;
        string json = BuildUnifiedRecipeShareJson(recipe, indented: true);
        string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(BuildUnifiedRecipeShareJson(recipe, indented: false)));

        var editor = new TextBox
        {
            Text = b64,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            Height = 140,
            MinWidth = 340,
            FontFamily = StudioMonoFont,
            FontSize = 12
        };
        var feedback = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.85,
            Visibility = Visibility.Collapsed,
            IsTextSelectionEnabled = true
        };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var copyB64 = CreateStudioCompactButton(UiText.Get("复制 Base64"));
        copyB64.Click += (_, _) =>
        {
            editor.Text = b64;
            bool copied = CopyToClipboard(b64);
            feedback.Text = copied ? UiText.Get("已复制 Base64 分享字符串") : UiText.Get("剪贴板正忙，请稍后重试");
            feedback.Visibility = Visibility.Visible;
        };
        var copyJson = CreateStudioCompactButton(UiText.Get("复制 JSON"));
        copyJson.Click += (_, _) =>
        {
            editor.Text = json;
            bool copied = CopyToClipboard(json);
            feedback.Text = copied ? UiText.Get("已复制 JSON 到剪贴板") : UiText.Get("剪贴板正忙，请稍后重试");
            feedback.Visibility = Visibility.Visible;
        };
        btns.Children.Add(copyB64);
        btns.Children.Add(copyJson);

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(btns);
        stack.Children.Add(editor);
        stack.Children.Add(feedback);

        var dialog = new ContentDialog
        {
            Title = UiText.Format($"导出滤镜：{recipe.Name}"),
            Content = stack,
            CloseButtonText = UiText.Get("关闭"),
            XamlRoot = XamlRoot
        };
        await TryShowDialogAsync(dialog);
    }

    private async Task OpenImportFilterRecipeDialogAsync()
    {
        if (XamlRoot is null) return;
        var inputBox = new TextBox
        {
            PlaceholderText = UiText.Get("粘贴自定义滤镜的 Base64 或 JSON 分享字符串…"),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 140,
            MinWidth = 340,
            FontFamily = StudioMonoFont,
            FontSize = 12
        };
        var dialog = new ContentDialog
        {
            Title = UiText.Get("导入自定义滤镜"),
            Content = inputBox,
            PrimaryButtonText = UiText.Get("导入并应用"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary || _disposed) return;

        try
        {
            var recipe = WallpaperColorFilters.ParseRecipeSharePayload(inputBox.Text);
            if (string.IsNullOrWhiteSpace(recipe.Name))
                recipe.Name = UiText.Format($"导入滤镜 {DateTime.Now:HHmm}");
            var saved = _store.SaveFilterRecipe(recipe);

            if (_fxCoordinator is not null && TryExtractSharedFxProfile(inputBox.Text) is { } importedFx)
            {
                _fxCoordinator.Store.SaveCustomRecipe(new CustomFxRecipe
                {
                    Id = saved.Id,
                    Name = saved.Name,
                    FxProfile = importedFx.CloneNormalized(),
                    WeProperties = WallpaperColorFilters.ToWePropertyDelta(saved)
                });
            }

            RefreshRecipeChips();
            await ApplyFilterRecipeAsync(saved);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException) { SetStatus(ex.Message); }
    }

    private CustomFxRecipe? FindPairedFxRecipe(string id, string name)
    {
        if (_fxCoordinator is null) return null;
        var list = _fxCoordinator.Store.ListCustomRecipes();
        return list.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private string BuildUnifiedRecipeShareJson(WallpaperFilterRecipe recipe, bool indented)
    {
        string baseJson = WallpaperColorFilters.ExportRecipeJson(recipe);
        var paired = FindPairedFxRecipe(recipe.Id, recipe.Name);
        if (paired is null || !paired.FxProfile.IsActive)
        {
            if (indented) return baseJson;
            return JsonNode.Parse(baseJson)?.ToJsonString(CompactJsonOptions) ?? baseJson;
        }

        if (JsonNode.Parse(baseJson) is JsonObject obj)
        {
            obj["fxProfile"] = JsonSerializer.SerializeToNode(
                paired.FxProfile.CloneNormalized(),
                AppStoresJsonContext.FxStore.WallpaperFxProfile);
            return obj.ToJsonString(indented ? IndentedJsonOptions : CompactJsonOptions);
        }
        return baseJson;
    }

    private static WallpaperFxProfile? TryExtractSharedFxProfile(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return null;
        string trimmed = rawInput.Trim();
        string jsonText = trimmed;
        if (!trimmed.StartsWith('{'))
        {
            try { jsonText = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(trimmed)).Trim(); }
            catch (FormatException) { return null; }
        }
        try
        {
            if (JsonNode.Parse(jsonText) is JsonObject obj && obj["fxProfile"] is JsonObject fxObj)
            {
                return JsonSerializer.Deserialize(
                    fxObj.ToJsonString(),
                    AppStoresJsonContext.FxStore.WallpaperFxProfile)?.CloneNormalized();
            }
        }
        catch (JsonException) { }
        return null;
    }
}
