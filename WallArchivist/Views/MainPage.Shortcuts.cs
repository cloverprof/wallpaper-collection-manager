using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _shortcutsDialogOpen;

    private void SearchSyntaxButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;

        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        var root = new StackPanel { Width = UiText.IsEnglish ? 420 : 356, Spacing = 10, Padding = new Thickness(2) };

        var header = new StackPanel { Spacing = 3 };
        header.Children.Add(new TextBlock
        {
            Text = UiText.Get("搜索与筛选小贴士"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextPrimaryBrush")
        });
        header.Children.Add(new TextBlock
        {
            Text = UiText.Get("输入关键词按回车会变成下方独立标签，可连续叠加；点标签上的 × 或点下方按钮即可添加/移除。词前加 -（如 -横屏）表示排除。"),
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(header);

        var chipButtons = new List<(string Token, Button Btn, TextBlock PrimaryLabel, TextBlock HintLabel)>();

        void RefreshChipStyles()
        {
            foreach (var (tok, btn, primaryLbl, hintLbl) in chipButtons)
            {
                bool isPrefixTok = tok.EndsWith(':') || tok.EndsWith('：');
                bool active = !isPrefixTok && _searchChips.ContainsActiveToken(tok);
                btn.Background = active ? ThemeService.Brush("SelectionBrush") : ThemeService.Brush("SurfaceBrush");
                btn.BorderBrush = active ? ThemeService.Brush("PrimaryBrush") : ThemeService.Brush("BorderBrush");
                primaryLbl.Foreground = active ? ThemeService.Brush("PrimaryBrush") : ThemeService.Brush("TextPrimaryBrush");
                hintLbl.Foreground = active ? ThemeService.Brush("PrimaryBrush") : ThemeService.Brush("TextSecondaryBrush");
            }
        }

        void AddSection(string title, (string Token, string Desc)[] items)
        {
            var section = new StackPanel { Spacing = 5 };
            section.Children.Add(new TextBlock
            {
                Text = UiText.Get(title),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });

            var rows = new StackPanel { Spacing = 5 };
            for (int i = 0; i < items.Length; i += 2)
            {
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                for (int col = 0; col < 2 && i + col < items.Length; col++)
                {
                    var (token, desc) = items[i + col];
                    var primaryText = new TextBlock
                    {
                        Text = UiText.Get(desc),
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    var hintText = new TextBlock
                    {
                        Text = token,
                        FontSize = 11,
                        Opacity = 0.85,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    var stack = new StackPanel { Spacing = 1 };
                    stack.Children.Add(primaryText);
                    stack.Children.Add(hintText);

                    var btn = new Button
                    {
                        Content = stack,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(9, 5, 9, 5),
                        CornerRadius = new CornerRadius(7),
                        BorderThickness = new Thickness(1)
                    };
                    ToolTipService.SetToolTip(btn, token);
                    string capturedToken = token;
                    btn.Click += (_, _) =>
                    {
                        ToggleSearchSyntaxChip(capturedToken, out bool isPrefix);
                        if (isPrefix)
                            flyout.Hide();
                        else
                            RefreshChipStyles();
                    };
                    Grid.SetColumn(btn, col);
                    row.Children.Add(btn);
                    chipButtons.Add((token, btn, primaryText, hintText));
                }
                rows.Children.Add(row);
            }
            section.Children.Add(rows);
            root.Children.Add(section);
        }

        bool en = UiText.IsEnglish;
        AddSection("按类型和文件大小",
        en
            ? [
                ("type:video", "视频壁纸"),
                ("type:scene", "场景壁纸"),
                ("type:web", "网页壁纸"),
                ("size:<50m", "小于 50 MB"),
                ("size:>100m", "大于 100 MB")
            ]
            : [
                ("类型:视频", "视频壁纸"),
                ("类型:场景", "场景壁纸"),
                ("类型:网页", "网页壁纸"),
                ("大小:<50m", "小于 50 MB"),
                ("大小:>100m", "大于 100 MB")
            ]);

        AddSection("按状态或排除",
        en
            ? [
                ("is:unclassified", "仅看未分类"),
                ("is:fav", "仅看本地收藏"),
                ("is:manual", "手动改过标签"),
                ("is:cached", "已缓存主题色"),
                ("is:themed", "已调主题取景"),
                ("-r18", "排除 R-18"),
                ("-web", "排除网页壁纸")
            ]
            : [
                ("状态:未分类", "仅看未分类"),
                ("状态:收藏", "仅看本地收藏"),
                ("状态:手动", "手动改过标签"),
                ("状态:已缓存", "已缓存主题色"),
                ("状态:已调主题", "已调主题取景"),
                ("-r18", "排除 R-18"),
                ("-类型:网页", "排除网页壁纸")
            ]);

        AddSection("按色调与画风",
        en
            ? [
                ("tone:blue", "Blue / Cyan"),
                ("tone:multicolor", "Multicolor"),
                ("tone:monochrome", "Monochrome B&W"),
                ("brightness:dark", "Dark / Night"),
                ("complexity:minimal", "Simple & Clean"),
                ("complexity:intricate", "Rich Detail"),
                ("style:anime", "Anime"),
                ("style:photo", "Photorealistic")
            ]
            : [
                ("色调:蓝", "蓝调 / 青蓝"),
                ("色调:多彩", "多彩"),
                ("色调:黑白", "黑白单色"),
                ("明暗:暗色", "暗色护眼"),
                ("繁简:简洁", "简洁留白"),
                ("繁简:丰富", "细节丰富"),
                ("画风:二次元", "二次元插画"),
                ("画风:写实", "写实摄影")
            ]);

        AddSection("按指定项目查找（点后继续输入）",
        en
            ? [
                ("work:", "Work"),
                ("char:", "Character"),
                ("author:", "Author"),
                ("tag:", "Tag"),
                ("tone:", "Color tone"),
                ("style:", "Art style")
            ]
            : [
                ("作品:", "作品名"),
                ("角色:", "角色名"),
                ("作者:", "作者名"),
                ("标签:", "原始标签"),
                ("色调:", "主色调"),
                ("画风:", "画风")
            ]);

        var footer = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 2, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(new TextBlock
        {
            Text = UiText.Get("也可以直接粘贴 Steam 工坊链接或数字编号，例如 2948102345。"),
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (HasActiveSearchQuery)
        {
            var clearBtn = new Button
            {
                Content = UiText.Get("清空"),
                FontSize = 12,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6)
            };
            clearBtn.Click += (_, _) =>
            {
                ClearAllSearchState(updateUi: true);
                flyout.Hide();
            };
            Grid.SetColumn(clearBtn, 1);
            footer.Children.Add(clearBtn);
        }
        root.Children.Add(footer);

        RefreshChipStyles();
        flyout.Content = new ScrollViewer
        {
            MaxHeight = 520,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = root
        };
        flyout.ShowAt(anchor);
    }

    private async Task ShowKeyboardShortcutsDialogAsync()
    {
        if (_shortcutsDialogOpen || XamlRoot is not { } root) return;
        if (VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is not ToolTip)) return;

        _shortcutsDialogOpen = true;
        try
        {
            var body = new StackPanel { Spacing = 14, MaxWidth = 472, Padding = new Thickness(0, 0, 0, 6) };

            void AddGroup(string title, (string Keys, string Desc)[] rows)
            {
                var group = new StackPanel { Spacing = 6 };
                group.Children.Add(new TextBlock
                {
                    Text = UiText.Get(title),
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeService.Brush("PrimaryBrush")
                });

                var card = new Border
                {
                    Background = ThemeService.Brush("SurfaceBrush"),
                    BorderBrush = ThemeService.Brush("BorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12, 8, 12, 8)
                };
                var list = new StackPanel { Spacing = 6 };
                foreach (var (keys, desc) in rows)
                {
                    var row = new Grid { ColumnSpacing = 12 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var keyBadge = new Border
                    {
                        Background = ThemeService.Brush("SideBrush"),
                        BorderBrush = ThemeService.Brush("BorderBrush"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(8, 3, 8, 3),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = keys,
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
                            Foreground = ThemeService.Brush("TextPrimaryBrush")
                        }
                    };
                    var descText = new TextBlock
                    {
                        Text = UiText.Get(desc),
                        FontSize = 13,
                        Foreground = ThemeService.Brush("TextPrimaryBrush"),
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(descText, 1);
                    row.Children.Add(keyBadge);
                    row.Children.Add(descText);
                    list.Children.Add(row);
                }
                card.Child = list;
                group.Children.Add(card);
                body.Children.Add(group);
            }

            AddGroup("检索与视图",
            [
                ("Ctrl + F / K", "聚焦搜索框（壁纸库与壁纸集通用）"),
                ("Ctrl + Shift + G", "一键开关公共场合模式（仅全年龄）"),
                ("Ctrl + 1 .. 9", "切换侧栏置顶的已保存视图"),
                ("Esc", "关闭弹窗、清空多选或退出当前模式")
            ]);

            AddGroup("浏览与历史",
            [
                ("Space", "按 Space 快速预览大图（←/→ 切图，Enter 应用）"),
                ("Alt + ↑", "返回上一级分类目录"),
                ("Alt + ← / →", "后退或前进浏览历史"),
                ("Ctrl + Shift + R", "打开随机抽选（抽一批 / 二选一对比）"),
                ("Ctrl + Shift + B", "回到上一张壁纸")
            ]);

            AddGroup("编辑、工坊与帮助",
            [
                ("Ctrl + Z", "撤销上一次分类或收藏改动"),
                ("Ctrl + V", "粘贴或拖入截图，直接从截图找壁纸"),
                ("F1 / Ctrl + /", "打开本快捷键一览")
            ]);

            var dialog = new ContentDialog
            {
                XamlRoot = root,
                RequestedTheme = ThemeService.Active.Mode,
                Title = UiText.Get("快捷键一览"),
                Content = new ScrollViewer
                {
                    MaxHeight = DialogLayout.HelpHeight(root.Size.Height),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = body
                },
                CloseButtonText = UiText.Get("关闭"),
                DefaultButton = ContentDialogButton.Close
            };
            await dialog.ShowAsync();
        }
        finally
        {
            _shortcutsDialogOpen = false;
        }
    }
}
