using Microsoft.UI.Xaml.Automation;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private sealed record GuideChapter(string Name, string Summary, string[] Steps, string? ActionLabel = null, string? ActionId = null);

    private bool _onboardingDialogOpen;

    private async Task TryShowFirstRunOnboardingAsync()
    {
        if (_onboardingDialogOpen || XamlRoot is null) return;
        bool shouldShow = await Task.Run(() => OnboardingState.TryClaimFirstRun(LocalDataPaths.ProfileDirectory));
        if (!shouldShow) return;
        await ShowOnboardingGuideAsync(isFirstRun: true, initialModuleIndex: 0);
    }

    private async void OnboardingGuide_Click(object sender, RoutedEventArgs e)
    {
        await ShowOnboardingGuideAsync(isFirstRun: false, initialModuleIndex: 0);
    }

    internal async Task ShowOnboardingGuideAsync(bool isFirstRun, int initialModuleIndex = 0)
    {
        if (_onboardingDialogOpen || XamlRoot is null) return;
        _onboardingDialogOpen = true;
        string? followUpAction = null;

        try
        {
            var library = ViewModel.LibraryCount > 0
                ? UiText.Format($"已找到 {ViewModel.LibraryCount:N0} 张壁纸，其中 {ViewModel.GetCommunityCatalogStatus().LocalItemHitCount:N0} 张匹配到社区库的工坊 ID。")
                : UiText.Get("暂时没找到壁纸。请确认 Steam 已下载工坊壁纸，然后点「检查新订阅」。");
            GuideChapter[] chapters =
            [
                new(UiText.Get("找一张壁纸"), library,
                [
                    UiText.Get("在「分类目录」选作品，再按角色分组。侧栏导航在左上角。"),
                    UiText.Get("按 Ctrl+F / Ctrl+K 搜索（支持 type:video -r18 或工坊链接），按 Alt+↑/←/→ 穿梭目录。悬停封面可读全名。"),
                    UiText.Get("右键壁纸可切换桌面，点顶栏随机按钮（Ctrl+Shift+R）按当前筛选换壁纸或右键开临时轮播。「用作应用主题…」只改应用外观。")
                ], UiText.Get("打开使用指南"), "manual"),
                new(UiText.Get("外观与封面"), UiText.Get("点右上角调色板换主题和配色。点左上角头像可导入自己的图标。"),
                [
                    UiText.Get("背景默认跟随当前桌面壁纸；自选背景图时可分别裁切顶部横幅和左栏配图，拖动定位，滚轮缩放。"),
                    UiText.Get("在「窗口材质」调玻璃效果。实时折射会在本机采集屏幕，默认关闭。"),
                    UiText.Get("在「轮播与性能」设置封面轮播和分级。低占用会暂停轮播、实时折射和背景特效。")
                ], UiText.Get("打开外观与性能"), "appearance"),
                new(UiText.Get("筛选与收藏"), UiText.Get("用「筛选」组合年龄分级、未归类或 WE 收藏快捷项，用「排序」选择大小、热度或订阅时间等条件。"),
                [
                    UiText.Get("点「保存的视图」记住当前路径、筛选和排序。"),
                    UiText.Get("进入文件夹，右键一张壁纸可固定封面。固定后这张封面不再轮播。"),
                    UiText.Get("「批量操作」支持批量加/移标签、恢复自动标签、改分级或加入壁纸集，改完可按 Ctrl+Z 撤销。退订和删除会影响实际文件。")
                ]),
                new(UiText.Get("标签与 AI 分类"), UiText.Get("新下载的壁纸可在「检查新订阅」后进入「待确认标签」核对。"),
                [
                    UiText.Get("少量错标，右键「编辑标签…」即可。手动标签优先于个人规则和社区库。"),
                    UiText.Get("批量整理，去「规则与数据 → AI 分类与规则」导出未确认的作品或缺角色的壁纸。"),
                    UiText.Get("检查导出内容再发给 AI。只复制返回的增量 JSON，点「从剪贴板合并 AI 规则…」先看本库增删变动预览再应用。")
                ], UiText.Get("打开 AI 分类教程"), "ai"),
                new(UiText.Get("社区与备份"), UiText.Get("程序自带一份社区分类库。启动会检查新版，点「一键更新」才会下载更新包。"),
                [
                    UiText.Get("在「规则与数据」中可检查更新、预览并加载本地社区库、停用社区分类，或用「壁纸库健康巡检…」只读排查异常。"),
                    UiText.Get("想投稿可在「分享与贡献」导出社区贡献包。发送前检查工坊 ID 和分级。"),
                    UiText.Get("大批修改前用「备份与还原」导出配置，出错可直接「回滚历史快照…」。另存整份资料库可保留自选图片和图标。")
                ], UiText.Get("管理社区分类库"), "community")
            ];

            var selector = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = chapters.Select((page, i) => $"{i + 1} / {chapters.Length}    {page.Name}").ToArray()
            };
            AutomationProperties.SetName(selector, UiText.Get("选择章节"));
            var progress = new ProgressBar { Maximum = chapters.Length, Height = 3 };
            var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var steps = new StackPanel { Spacing = 10 };
            var open = new Button { HorizontalAlignment = HorizontalAlignment.Left };
            var body = new StackPanel { Spacing = 14, Margin = new Thickness(0, 0, 10, 2) };
            body.Children.Add(summary);
            body.Children.Add(steps);
            body.Children.Add(open);
            var scroll = new ScrollViewer
            {
                MaxHeight = Math.Clamp(XamlRoot.Size.Height - 320, 125, 352),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = body
            };
            var panel = new StackPanel
            {
                Spacing = 12,
                Width = Math.Clamp(XamlRoot.Size.Width - 100, 194, 460)
            };
            panel.Children.Add(selector);
            panel.Children.Add(progress);
            panel.Children.Add(scroll);
            panel.Children.Add(new TextBlock { Text = UiText.Get("随时可在「设置」中重看。"), FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = UiText.Get("快速开始"),
                Content = panel,
                SecondaryButtonText = UiText.Get("上一步"),
                CloseButtonText = isFirstRun ? UiText.Get("跳过") : UiText.Get("关闭"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(dialog);
            progress.Foreground = ThemeService.Brush("PrimaryBrush");

            void ShowChapter()
            {
                int index = selector.SelectedIndex;
                if (index < 0) return;
                var page = chapters[index];
                progress.Value = index + 1;
                summary.Text = page.Summary;
                steps.Children.Clear();
                for (var i = 0; i < page.Steps.Length; ++i)
                {
                    var row = new Grid { ColumnSpacing = 10 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.Children.Add(new TextBlock { Text = $"{i + 1}.", Foreground = ThemeService.Brush("PrimaryBrush") });
                    var label = new TextBlock { Text = page.Steps[i], TextWrapping = TextWrapping.Wrap };
                    Grid.SetColumn(label, 1);
                    row.Children.Add(label);
                    steps.Children.Add(row);
                }
                open.Content = page.ActionLabel;
                open.Visibility = page.ActionId is null ? Visibility.Collapsed : Visibility.Visible;
                dialog.IsSecondaryButtonEnabled = index > 0;
                dialog.PrimaryButtonText = index == chapters.Length - 1 ? UiText.Get("完成") : UiText.Get("下一步");
                scroll.ChangeView(null, 0, null, disableAnimation: true);
            }
            selector.SelectionChanged += (_, _) => ShowChapter();
            selector.SelectedIndex = Math.Clamp(initialModuleIndex, 0, chapters.Length - 1);
            ShowChapter();
            open.Click += (_, _) =>
            {
                followUpAction = chapters[selector.SelectedIndex].ActionId;
                dialog.Hide();
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (selector.SelectedIndex == chapters.Length - 1) return;
                args.Cancel = true;
                selector.SelectedIndex++;
            };
            dialog.SecondaryButtonClick += (_, args) =>
            {
                args.Cancel = true;
                if (selector.SelectedIndex > 0) selector.SelectedIndex--;
            };
            await dialog.ShowAsync();
        }
        finally
        {
            _onboardingDialogOpen = false;
        }

        switch (followUpAction)
        {
            case "manual": await OpenUserGuideAsync(); break;
            case "appearance": await EditAppearanceAsync(); break;
            case "ai": await OpenAiTutorialAsync(); break;
            case "community": CommunityCatalogUpdate_Click(this, new RoutedEventArgs()); break;
        }
    }
}
