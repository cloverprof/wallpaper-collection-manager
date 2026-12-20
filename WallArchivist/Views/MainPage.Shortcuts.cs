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

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var root = new StackPanel { Width = UiText.IsEnglish ? 420 : 356, Spacing = 10, Padding = new Thickness(2) };

        var header = new StackPanel { Spacing = 3 };
        header.Children.Add(new TextBlock
        {
            Text = UiText.Get("高级检索语法"),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextPrimaryBrush")
        });
        header.Children.Add(new TextBlock
        {
            Text = UiText.Get("点击标签快速插入或移除，支持多词空格 AND 与 -排除词。"),
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(header);

        var chipButtons = new List<(string Token, Button Btn, TextBlock Label)>();

        void RefreshChipStyles()
        {
            var currentTokens = (SearchBox.Text ?? "")
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            foreach (var (tok, btn, lbl) in chipButtons)
            {
                bool active = !tok.EndsWith(':') && currentTokens.Any(t => string.Equals(t, tok, StringComparison.OrdinalIgnoreCase));
                btn.Background = active ? ThemeService.Brush("SelectionBrush") : ThemeService.Brush("SurfaceBrush");
                btn.BorderBrush = active ? ThemeService.Brush("PrimaryBrush") : ThemeService.Brush("BorderBrush");
                lbl.Foreground = active ? ThemeService.Brush("PrimaryBrush") : ThemeService.Brush("TextPrimaryBrush");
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
                    var codeText = new TextBlock
                    {
                        Text = token,
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI")
                    };
                    var descText = new TextBlock
                    {
                        Text = UiText.Get(desc),
                        FontSize = 12,
                        Foreground = ThemeService.Brush("TextSecondaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    var stack = new Grid { ColumnSpacing = 6 };
                    stack.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    stack.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    Grid.SetColumn(descText, 1);
                    stack.Children.Add(codeText);
                    stack.Children.Add(descText);

                    var btn = new Button
                    {
                        Content = stack,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(8, 5, 8, 5),
                        CornerRadius = new CornerRadius(7),
                        BorderThickness = new Thickness(1)
                    };
                    string capturedToken = token;
                    btn.Click += (_, _) =>
                    {
                        SearchBox.Text = WallpaperSearchQuery.ToggleSyntaxToken(SearchBox.Text ?? "", capturedToken);
                        if (capturedToken.EndsWith(':'))
                        {
                            flyout.Hide();
                            SearchBox.Focus(FocusState.Programmatic);
                            SearchBox.Select(SearchBox.Text.Length, 0);
                        }
                        else
                        {
                            RefreshChipStyles();
                        }
                    };
                    Grid.SetColumn(btn, col);
                    row.Children.Add(btn);
                    chipButtons.Add((token, btn, codeText));
                }
                rows.Children.Add(row);
            }
            section.Children.Add(rows);
            root.Children.Add(section);
        }

        AddSection("类型与体积",
        [
            ("type:video", "视频壁纸"),
            ("type:scene", "场景壁纸"),
            ("type:web", "网页壁纸"),
            ("size:<50m", "小于 50 MB"),
            ("size:>100m", "大于 100 MB")
        ]);

        AddSection("状态与排除",
        [
            ("is:unclassified", "未分类"),
            ("is:fav", "本地收藏"),
            ("is:manual", "人工覆盖"),
            ("is:cached", "已有主题缓存"),
            ("is:themed", "已调主题取景"),
            ("-r18", "排除 R18"),
            ("-web", "排除网页")
        ]);

        bool en = UiText.IsEnglish;
        AddSection("视觉色调与氛围",
        en
            ? [
                ("tone:blue", "蓝调 / 青蓝"),
                ("tone:monochrome", "黑白单色"),
                ("brightness:dark", "深色护眼"),
                ("complexity:minimal", "留白极简"),
                ("complexity:intricate", "华丽繁复"),
                ("mood:melancholic", "忧郁静谧"),
                ("style:epic", "宏大史诗"),
                ("style:painterly", "厚涂华丽")
            ]
            : [
                ("色调:蓝", "蓝调 / 青蓝"),
                ("色调:黑白", "黑白单色"),
                ("明暗:深色", "深色护眼"),
                ("繁简:极简", "留白极简"),
                ("繁简:华丽", "华丽繁复"),
                ("氛围:忧郁", "忧郁静谧"),
                ("场面:宏大", "宏大史诗"),
                ("风格:厚涂", "厚涂华丽")
            ]);

        AddSection("指定字段（点击后继续输入词）",
        en
            ? [
                ("work:", "作品名"),
                ("char:", "角色名"),
                ("author:", "作者名"),
                ("tag:", "原始标签"),
                ("tone:", "主色调"),
                ("mood:", "情绪氛围"),
                ("style:", "场面与画风")
            ]
            : [
                ("work:", "作品名"),
                ("char:", "角色名"),
                ("author:", "作者名"),
                ("tag:", "原始标签"),
                ("色调:", "主色调"),
                ("氛围:", "情绪氛围"),
                ("风格:", "场面与画风")
            ]);

        var footer = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 2, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(new TextBlock
        {
            Text = UiText.Get("也可直接粘贴工坊链接或数字 ID（如 2948102345）。"),
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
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
                SearchBox.Text = "";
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
            var body = new StackPanel { Spacing = 14, Width = 472 };

            void AddGroup(string title, (string Keys, string Desc)[] rows)
            {
                var group = new StackPanel { Spacing = 6 };
                group.Children.Add(new TextBlock
                {
                    Text = UiText.Get(title),
                    FontSize = 12.5,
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
                            FontSize = 11.5,
                            FontWeight = FontWeights.SemiBold,
                            FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
                            Foreground = ThemeService.Brush("TextPrimaryBrush")
                        }
                    };
                    var descText = new TextBlock
                    {
                        Text = UiText.Get(desc),
                        FontSize = 12.5,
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
                ("Ctrl + 1 .. 9", "切换侧栏置顶的已保存视图"),
                ("Esc", "关闭弹窗、清空多选或退出当前模式")
            ]);

            AddGroup("浏览与历史",
            [
                ("Alt + ↑", "返回上一级分类目录"),
                ("Alt + ← / →", "后退或前进浏览历史"),
                ("Ctrl + Shift + R", "打开随机抽选（抽一批 / 二选一对比）")
            ]);

            AddGroup("编辑、工坊与帮助",
            [
                ("Ctrl + Z", "撤销上一次分类或收藏改动"),
                ("Ctrl + V", "在工坊订阅弹窗粘贴截图或批量链接"),
                ("F1 / Ctrl + /", "打开本快捷键一览")
            ]);

            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = UiText.Get("快捷键一览"),
                Content = new ScrollViewer
                {
                    MaxHeight = 460,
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
