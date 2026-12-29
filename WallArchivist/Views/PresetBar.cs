using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

/// <summary>
/// Shared compact preset selector bar (Height 30, CornerRadius 6) placed at the top of secondary window filter regions.
/// Uses <see cref="UiFlyouts"/> acrylic/solid menus and lightweight inline Flyout editors so it works safely inside
/// both standalone <see cref="Window"/> instances and modal <see cref="ContentDialog"/> hosts (zero nested ContentDialogs).
/// </summary>
internal sealed class PresetBar : Grid
{
    private readonly PresetBarState _state = new();
    private readonly Button _selectorButton;
    private readonly TextBlock _selectorLabel;
    private readonly FontIcon _chevron;
    private readonly Button _actionsButton;
    private readonly MenuFlyout _selectorMenu;
    private readonly MenuFlyout _actionsMenu;

    private Brush _surfaceBrush;
    private Brush _borderBrush;
    private Brush _textPrimaryBrush;
    private Brush _textSecondaryBrush;

    public event Action<PresetBarItem>? PresetSelected;
    public event Action<PresetBarItem>? SaveRequested;
    public event Action<string>? SaveAsRequested;
    public event Action<PresetBarItem, string>? RenameRequested;
    public event Action<PresetBarItem>? OverwriteRequested;
    public event Action<PresetBarItem>? DeleteRequested;

    public PresetBar()
    {
        Height = 30;
        ColumnSpacing = 4;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var palette = WindowMaterialHelper.ComputeSurfacePalette(
            WindowMaterialHelper.CaptureSecondaryThemeSignature(ThemeService.Active));
        _surfaceBrush = new SolidColorBrush(WindowMaterialHelper.ToWinUiColor(palette.PanelSubtle));
        _borderBrush = new SolidColorBrush(WindowMaterialHelper.ToWinUiColor(palette.BorderHairline));
        _textPrimaryBrush = new SolidColorBrush(WindowMaterialHelper.ToWinUiColor(palette.TextPrimary));
        _textSecondaryBrush = new SolidColorBrush(WindowMaterialHelper.ToWinUiColor(palette.TextSecondary));

        _selectorLabel = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textPrimaryBrush
        };

        _chevron = new FontIcon
        {
            Glyph = "\uE70D",
            FontSize = 10,
            Opacity = 0.72,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textSecondaryBrush
        };

        var labelGrid = new Grid { ColumnSpacing = 6 };
        labelGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        labelGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        labelGrid.Children.Add(_selectorLabel);
        SetColumn(_chevron, 1);
        labelGrid.Children.Add(_chevron);

        _selectorMenu = UiFlyouts.CreateMenu(FlyoutPlacementMode.BottomEdgeAlignedLeft);
        _selectorMenu.Opening += (_, _) => PopulateSelectorMenu();

        _selectorButton = new Button
        {
            Height = 30,
            MinWidth = 0,
            Padding = new Thickness(9, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = _surfaceBrush,
            BorderBrush = _borderBrush,
            Foreground = _textPrimaryBrush,
            Content = labelGrid,
            Flyout = _selectorMenu
        };
        AutomationProperties.SetName(_selectorButton, UiText.Get("切换预设"));
        ToolTipService.SetToolTip(_selectorButton, UiText.Get("切换预设"));

        _actionsMenu = UiFlyouts.CreateMenu(FlyoutPlacementMode.BottomEdgeAlignedRight);
        _actionsMenu.Opening += (_, _) => PopulateActionsMenu();

        _actionsButton = new Button
        {
            Width = 30,
            Height = 30,
            MinWidth = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = _surfaceBrush,
            BorderBrush = _borderBrush,
            Foreground = _textPrimaryBrush,
            Content = new FontIcon { Glyph = "\uE712", FontSize = 13 },
            Flyout = _actionsMenu
        };
        AutomationProperties.SetName(_actionsButton, UiText.Get("预设操作"));
        ToolTipService.SetToolTip(_actionsButton, UiText.Get("预设操作"));

        Children.Add(_selectorButton);
        SetColumn(_actionsButton, 1);
        Children.Add(_actionsButton);

        RefreshLabel();
    }

    public void UpdateState(IReadOnlyList<PresetBarItem> items, string? activePresetId, bool isDirty)
    {
        _state.Update(items, activePresetId, isDirty);
        RefreshLabel();
    }

    public void SetEnabled(bool enabled)
    {
        _selectorButton.IsEnabled = enabled;
        _actionsButton.IsEnabled = enabled;
    }

    public void ApplyTheme(
        Brush surface,
        Brush border,
        Brush textPrimary,
        Brush textSecondary,
        Brush accent)
    {
        _surfaceBrush = surface;
        _borderBrush = border;
        _textPrimaryBrush = textPrimary;
        _textSecondaryBrush = textSecondary;
        _ = accent;

        _selectorButton.Background = surface;
        _selectorButton.BorderBrush = border;
        _selectorButton.Foreground = textPrimary;
        _actionsButton.Background = surface;
        _actionsButton.BorderBrush = border;
        _actionsButton.Foreground = textPrimary;
        _selectorLabel.Foreground = textPrimary;
        _chevron.Foreground = textSecondary;
    }

    private void RefreshLabel()
    {
        string name = _state.GetDisplayName(UiText.Get("未保存"));
        _selectorLabel.Text = UiText.Format($"预设：{name}");
        ToolTipService.SetToolTip(_selectorButton, _selectorLabel.Text);
    }

    private void PopulateSelectorMenu()
    {
        _selectorMenu.Items.Clear();
        var items = _state.Items;
        if (items.Count == 0)
        {
            _selectorMenu.Items.Add(new MenuFlyoutItem
            {
                Text = UiText.Get("暂无已保存预设"),
                IsEnabled = false
            });
            return;
        }

        string? activeId = _state.ActivePreset?.Id;
        bool hasLocked = items.Any(static i => i.IsLocked);
        bool hasUser = items.Any(static i => !i.IsLocked);

        foreach (var item in items.Where(static i => i.IsLocked))
            _selectorMenu.Items.Add(CreatePresetMenuItem(item, activeId));

        if (hasLocked && hasUser)
            _selectorMenu.Items.Add(new MenuFlyoutSeparator());

        foreach (var item in items.Where(static i => !i.IsLocked))
            _selectorMenu.Items.Add(CreatePresetMenuItem(item, activeId));
    }

    private MenuFlyoutItem CreatePresetMenuItem(PresetBarItem item, string? activeId)
    {
        bool isActive = activeId is not null && string.Equals(item.Id, activeId, StringComparison.OrdinalIgnoreCase);
        var menuItem = new MenuFlyoutItem
        {
            Text = item.Name,
            Icon = isActive
                ? new FontIcon { Glyph = "\uE73E", FontSize = 12 }
                : item.IsLocked
                    ? new FontIcon { Glyph = "\uE72E", FontSize = 12, Opacity = 0.68 }
                    : null
        };
        var captured = item;
        menuItem.Click += (_, _) => PresetSelected?.Invoke(captured);
        return menuItem;
    }

    private void PopulateActionsMenu()
    {
        _actionsMenu.Items.Clear();
        var menuState = _state.ComputeMenuState();
        var active = _state.ActivePreset;

        if (menuState.ShowSave)
        {
            var saveItem = new MenuFlyoutItem
            {
                Text = UiText.Get("保存"),
                Icon = new FontIcon { Glyph = "\uE74E", FontSize = 12 },
                IsEnabled = menuState.CanSave
            };
            saveItem.Click += (_, _) =>
            {
                if (active is null)
                    ShowNameFlyout(UiText.Get("保存为预设"), "", UiText.Get("保存"), name => SaveAsRequested?.Invoke(name));
                else
                    SaveRequested?.Invoke(active);
            };
            _actionsMenu.Items.Add(saveItem);
        }

        if (menuState.ShowSaveAs)
        {
            var saveAsItem = new MenuFlyoutItem
            {
                Text = UiText.Get("另存为…"),
                Icon = new FontIcon { Glyph = "\uE792", FontSize = 12 }
            };
            string suggested = active is null ? "" : UiText.Format($"{active.Name} 副本");
            saveAsItem.Click += (_, _) =>
                ShowNameFlyout(UiText.Get("另存为新预设"), suggested, UiText.Get("保存"), name => SaveAsRequested?.Invoke(name));
            _actionsMenu.Items.Add(saveAsItem);
        }

        if (active is not null && (menuState.ShowRename || menuState.ShowOverwrite))
        {
            _actionsMenu.Items.Add(new MenuFlyoutSeparator());
            if (menuState.ShowRename)
            {
                var renameItem = new MenuFlyoutItem
                {
                    Text = UiText.Get("重命名…"),
                    Icon = new FontIcon { Glyph = "\uE8AC", FontSize = 12 }
                };
                var captured = active;
                renameItem.Click += (_, _) =>
                    ShowNameFlyout(
                        UiText.Get("重命名预设"),
                        captured.Name,
                        UiText.Get("重命名"),
                        newName => RenameRequested?.Invoke(captured, newName),
                        excludeId: captured.Id);
                _actionsMenu.Items.Add(renameItem);
            }

            if (menuState.ShowOverwrite)
            {
                var overwriteItem = new MenuFlyoutItem
                {
                    Text = UiText.Get("用当前覆盖"),
                    Icon = new FontIcon { Glyph = "\uE72C", FontSize = 12 }
                };
                var captured = active;
                overwriteItem.Click += (_, _) => OverwriteRequested?.Invoke(captured);
                _actionsMenu.Items.Add(overwriteItem);
            }
        }

        if (active is not null && menuState.ShowDelete)
        {
            _actionsMenu.Items.Add(new MenuFlyoutSeparator());
            var deleteItem = new MenuFlyoutItem
            {
                Text = UiText.Get("删除"),
                Icon = new FontIcon { Glyph = "\uE74D", FontSize = 12 }
            };
            var captured = active;
            deleteItem.Click += (_, _) => ShowDeleteConfirmFlyout(captured);
            _actionsMenu.Items.Add(deleteItem);
        }
    }

    private void ShowNameFlyout(
        string heading,
        string initialText,
        string confirmText,
        Action<string> onConfirm,
        string? excludeId = null)
    {
        var themeMode = ThemeService.Active.Mode;
        bool isLight = themeMode == ElementTheme.Light;
        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        var nameBox = new TextBox
        {
            Text = initialText,
            PlaceholderText = UiText.Get("预设名称…"),
            MaxLength = PresetBarState.MaxNameLength,
            MinWidth = 228,
            FontSize = 13
        };
        var errorText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(isLight
                ? Windows.UI.Color.FromArgb(255, 185, 28, 28)
                : Windows.UI.Color.FromArgb(255, 248, 113, 113)),
            Visibility = Visibility.Collapsed
        };
        var cancelBtn = new Button
        {
            Content = UiText.Get("取消"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            Style = Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var cancelRes) == true
                ? cancelRes as Style
                : null
        };
        var confirmBtn = new Button
        {
            Content = confirmText,
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            Style = Application.Current?.Resources.TryGetValue("GlassPrimaryButtonStyle", out var res) == true
                ? res as Style
                : null
        };

        void Submit()
        {
            string? errKey = PresetBarState.ValidateName(nameBox.Text, _state.Items, excludeId);
            if (errKey is not null)
            {
                errorText.Text = UiText.Get(errKey);
                errorText.Visibility = Visibility.Visible;
                return;
            }
            string clean = PresetBarState.NormalizeName(nameBox.Text);
            flyout.Hide();
            onConfirm(clean);
        }

        cancelBtn.Click += (_, _) => flyout.Hide();
        confirmBtn.Click += (_, _) => Submit();
        nameBox.TextChanged += (_, _) => errorText.Visibility = Visibility.Collapsed;
        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                Submit();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                flyout.Hide();
            }
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(confirmBtn);

        var body = new StackPanel { Spacing = 8, Padding = new Thickness(2), Width = 248, RequestedTheme = themeMode };
        body.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush
        });
        body.Children.Add(nameBox);
        body.Children.Add(errorText);
        body.Children.Add(buttons);

        flyout.Content = body;
        flyout.Opened += (_, _) =>
        {
            nameBox.Focus(FocusState.Programmatic);
            nameBox.SelectAll();
        };
        flyout.ShowAt(_actionsButton);
    }

    private void ShowDeleteConfirmFlyout(PresetBarItem target)
    {
        var themeMode = ThemeService.Active.Mode;
        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        var cancelBtn = new Button
        {
            Content = UiText.Get("取消"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            Style = Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var cancelRes) == true
                ? cancelRes as Style
                : null
        };
        var deleteBtn = new Button
        {
            Content = UiText.Get("删除"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            Style = Application.Current?.Resources.TryGetValue("GlassPrimaryButtonStyle", out var res) == true
                ? res as Style
                : null
        };
        cancelBtn.Click += (_, _) => flyout.Hide();
        deleteBtn.Click += (_, _) =>
        {
            flyout.Hide();
            DeleteRequested?.Invoke(target);
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(deleteBtn);

        var body = new StackPanel { Spacing = 8, Padding = new Thickness(2), Width = 248, RequestedTheme = themeMode };
        body.Children.Add(new TextBlock
        {
            Text = UiText.Format($"删除预设“{target.Name}”？"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = _textPrimaryBrush
        });
        body.Children.Add(buttons);

        flyout.Content = body;
        flyout.ShowAt(_actionsButton);
    }
}
