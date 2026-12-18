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
        try
        {
            await ShowOnboardingGuideAsync(isFirstRun: false, initialModuleIndex: 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Onboarding failed: {ex}");
        }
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
                    UiText.Get("在「分类目录」选作品再按角色分组。搜索框旁点 ? 打开检索语法助手，快速插入 type:video、-r18、is:unclassified、size:>100m 等条件。"),
                    UiText.Get("顶栏下方「当前条件条」可点 × 逐项取消筛选或排序；按 Ctrl+F / Ctrl+K 搜索，按 Alt+↑/←/→ 穿梭目录，悬停封面可读全名。"),
                    UiText.Get("按 F1 或 Ctrl+/ 打开快捷键一览；点顶栏随机按钮（Ctrl+Shift+R）按当前筛选换壁纸或右键开临时轮播。")
                ], UiText.Get("打开快捷键一览"), "shortcuts"),
                new(UiText.Get("工坊搜索与截图找壁纸"), UiText.Get("在「创意工坊 → 搜索与订阅」按关键词搜封面、粘贴合集或直接从分享截图批匹配。"),
                [
                    UiText.Get("支持粘贴单个或多条工坊链接与合集，也能多选「视频 / 场景 / 网页 / 应用」与体积上限（50–500 MB），超限或已订阅条目会自动跳过。"),
                    UiText.Get("切到「从截图找壁纸」按 Ctrl+V 直接粘贴 B 站或分享长图，全本地拆卡 + OCR + 视觉打分（不上传原图），支持 GIF 动图封面预播。"),
                    UiText.Get("未匹配到的卡片可一键导出带编号拼图与 AI 搜词清单；Steam 下载完成后点「检查新订阅」核对新入库壁纸。")
                ], UiText.Get("打开工坊订阅"), "workshop"),
                new(UiText.Get("外观与封面"), UiText.Get("点右上角调色板换主题和配色。点左上角头像可导入自己的图标。"),
                [
                    UiText.Get("背景默认跟随当前桌面壁纸；自选背景图时可分别裁切顶部横幅和左栏配图，拖动定位，滚轮缩放。"),
                    UiText.Get("在「窗口材质」调玻璃效果。实时折射会在本机采集屏幕，默认关闭。"),
                    UiText.Get("在「轮播与性能」设置封面轮播和分级；进入文件夹右键壁纸可固定封面。低占用会暂停轮播、实时折射与背景特效。")
                ], UiText.Get("打开外观与性能"), "appearance"),
                new(UiText.Get("筛选、视图与壁纸集"), UiText.Get("用「保存的视图」固化路径与条件，用「壁纸集」与「播放列表」整理和多屏轮播。"),
                [
                    UiText.Get("「保存的视图」支持更新当前视图、重命名与「置顶到侧边栏」，置顶项可直接按 Ctrl+1..9 一键切换。"),
                    UiText.Get("「壁纸集」现已自带搜索（Ctrl+F/K）、排序、同步年龄分级与一级随机/临时轮播入口，便于按专题一键开播。"),
                    UiText.Get("「播放列表」支持指定目标显示器；多选「批量操作」可改标签/分级/壁纸集并支持 Ctrl+Z 撤销。")
                ]),
                new(UiText.Get("待确认标签与 AI 分类"), UiText.Get("新下载的壁纸可在「检查新订阅」后进入「待确认标签」集中核对，并支持一键确认当前可见项。"),
                [
                    UiText.Get("少量错标，右键「编辑标签…」即可。手动标签优先于个人规则和社区库。"),
                    UiText.Get("批量整理，去「规则与数据 → AI 分类与规则」导出未确认的作品或缺角色的壁纸。"),
                    UiText.Get("检查导出内容再发给 AI。只复制返回的增量 JSON，点「从剪贴板合并 AI 规则…」先看本库增删变动预览再应用。")
                ], UiText.Get("打开 AI 分类教程"), "ai"),
                new(UiText.Get("社区、相似排查与健康巡检"), UiText.Get("自带社区分类库支持一键更新与变动预览，搭配相似壁纸排查和只读健康巡检保护本地库。"),
                [
                    UiText.Get("「相似壁纸对比」显示分辨率、宽高比、匹配类型（全帧/裁切）以及所属壁纸集/播放列表引用提示，支持「并非相似」持久化忽略与分屏应用。"),
                    UiText.Get("「壁纸库健康巡检…」只读扫描损坏 project.json、缺图、孤立配置记录与超大体积 Top 20，仅安全清理勾选的孤立 JSON。"),
                    UiText.Get("大批修改前用「备份与还原」或「回滚历史快照…」，可在「分享与贡献」导出社区贡献包。")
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
            case "shortcuts": await ShowKeyboardShortcutsDialogAsync(); break;
            case "workshop": SubscribeWorkshopButton_Click(this, new RoutedEventArgs()); break;
            case "manual": await OpenUserGuideAsync(); break;
            case "appearance": await EditAppearanceAsync(); break;
            case "ai": await OpenAiTutorialAsync(); break;
            case "community": CommunityCatalogUpdate_Click(this, new RoutedEventArgs()); break;
        }
    }
}
