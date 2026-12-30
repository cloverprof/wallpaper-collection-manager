using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

/// <summary>
/// Shared lightweight F1 keyboard-shortcut cheatsheet dialog for standalone secondary windows.
/// Mirrors MainPage.Shortcuts styling, prevents overlapping dialogs per XamlRoot, and never steals Esc.
/// </summary>
internal static class ShortcutHelpDialog
{
    private static readonly HashSet<XamlRoot> ActiveRoots = [];

    internal static bool IsOpenFor(XamlRoot? root) => root is not null && ActiveRoots.Contains(root);

    internal static async Task ShowAsync(
        XamlRoot? root,
        string windowTitle,
        IReadOnlyList<(string Key, string Desc)> items)
    {
        if (root is null || items.Count == 0 || !ActiveRoots.Add(root)) return;
        try
        {
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is not ToolTip))
                return;

            var glassChrome = new DialogGlassChrome();
            var cardBgBrush = new SolidColorBrush();
            var keyBadgeBgBrush = new SolidColorBrush();
            var keyBadgeBorderBrush = new SolidColorBrush();
            var textPrimaryBrush = new SolidColorBrush();
            var shadowTargets = new List<TextBlock>(items.Count);
            var card = new Border
            {
                Background = cardBgBrush,
                BorderBrush = keyBadgeBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 8),
                MinWidth = Math.Min(420, Math.Max(260, root.Size.Width - 64))
            };
            var list = new StackPanel { Spacing = 8 };
            foreach (var (key, desc) in items)
            {
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var keyText = new TextBlock
                {
                    Text = key,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
                    Foreground = textPrimaryBrush,
                    IsTextSelectionEnabled = true
                };
                Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(keyText, FontNumeralAlignment.Tabular);
                var keyBadge = new Border
                {
                    Background = keyBadgeBgBrush,
                    BorderBrush = keyBadgeBorderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 3, 8, 3),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = keyText
                };
                var descText = new TextBlock
                {
                    Text = UiText.Get(desc),
                    FontSize = 13,
                    LineHeight = 19,
                    Foreground = textPrimaryBrush,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(descText, FontNumeralAlignment.Tabular);
                shadowTargets.Add(descText);
                Grid.SetColumn(descText, 1);
                row.Children.Add(keyBadge);
                row.Children.Add(descText);
                list.Children.Add(row);
            }
            card.Child = list;

            var scroll = new ScrollViewer
            {
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = card
            };
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                RequestedTheme = ThemeService.Active.Mode,
                Title = $"{UiText.Get(windowTitle)} · {UiText.Get("快捷键一览")}",
                CloseButtonText = UiText.Get("关闭"),
                DefaultButton = ContentDialogButton.Close
            };
            var host = glassChrome.WrapDialogContent(
                dialog,
                scroll,
                shadowTargets: null,
                extraRimTarget: card,
                scrollViewer: scroll,
                scrolledTargets: shadowTargets);
            dialog.Content = host;

            void SyncPalette()
            {
                var palette = glassChrome.ApplyToContentDialog(
                    dialog,
                    host,
                    shadowTargets: null,
                    extraRimTarget: card,
                    scrollViewer: scroll,
                    scrolledTargets: shadowTargets);
                WindowMaterialHelper.SetBrushColor(cardBgBrush, palette.Card);
                WindowMaterialHelper.SetBrushColor(keyBadgeBgBrush, palette.PanelSubtle);
                WindowMaterialHelper.SetBrushColor(keyBadgeBorderBrush, palette.BorderHairline);
                WindowMaterialHelper.SetBrushColor(textPrimaryBrush, palette.TextPrimary);
            }

            SyncPalette();
            bool closed = false;
            void OnThemeChanged(object? sender, EventArgs e)
            {
                if (closed) return;
                if (dialog.DispatcherQueue is { HasThreadAccess: false } queue)
                {
                    queue.TryEnqueue(() => OnThemeChanged(sender, e));
                    return;
                }
                SyncPalette();
            }

            ThemeService.Active.ThemeChanged += OnThemeChanged;
            try
            {
                await dialog.ShowAsync();
            }
            finally
            {
                closed = true;
                ThemeService.Active.ThemeChanged -= OnThemeChanged;
                glassChrome.Clear();
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"ShortcutHelpDialog skipped: {ex.Message}");
        }
        finally
        {
            ActiveRoots.Remove(root);
        }
    }
}
