using Microsoft.UI.Xaml.Automation;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private sealed record GuideChapter(string Name, string Summary, string[] Steps, string? ActionLabel = null, string? ActionId = null);

    private bool _onboardingDialogOpen;
    private bool _firstRunBannerActive;
    private bool _firstRunUserInteracted;
    private bool _firstRunHasVisualIndex;
    private bool _firstRunCompactMode;
    private string _firstRunFullText = "";
    private string _firstRunShortText = "";

    private bool IsFirstRunWelcomeBannerVisible() =>
        _firstRunBannerActive && FirstRunWelcomeBanner is { Visibility: Visibility.Visible };

    private void MarkFirstRunUserInteracted()
    {
        _firstRunUserInteracted = true;
    }

    private async Task TryShowFirstRunWelcomeAsync()
    {
        if (_onboardingDialogOpen || XamlRoot is null || !IsLoaded) return;
        bool claimed = await Task.Run(() => OnboardingState.TryClaimFirstRun(LocalDataPaths.ProfileDirectory));
        if (!claimed || !IsLoaded || XamlRoot is null) return;

        bool interacted = _firstRunUserInteracted
            || _folderPath.Depth > 0
            || !string.IsNullOrEmpty(SearchBox.Text)
            || !string.IsNullOrEmpty(ClassificationFolderSearch.Text)
            || WallpaperSetsToggle.IsChecked == true
            || _showingPendingReviews
            || ViewModel.GeneralSceneryOnly;

        var decision = OnboardingState.DecideFirstRunSurface(
            isFirstRunClaimed: true,
            isLoaded: !ViewModel.IsLoading,
            libraryCount: ViewModel.LibraryCount,
            hasUserInteracted: interacted);

        if (decision != FirstRunWelcomeKind.WelcomeWithLibrary)
            return;

        // Compute community match count once (LocalItemHitCount deduplicates by Workshop ID).
        int total = ViewModel.LibraryCount;
        var community = ViewModel.GetCommunityCatalogStatus();
        int hits = community.LocalItemHitCount;
        _firstRunHasVisualIndex = ViewModel.HasVisualStyleIndex;

        if (hits > 0)
        {
            _firstRunFullText = UiText.Format($"已找到 {total:N0} 张壁纸 · 社区分类匹配 {hits:N0} 项");
            _firstRunShortText = UiText.Format($"{total:N0} 张壁纸 · 匹配 {hits:N0} 项");
        }
        else if (community.Enabled)
        {
            _firstRunFullText = UiText.Format($"已找到 {total:N0} 张壁纸，可按作品或作者浏览。");
            _firstRunShortText = UiText.Format($"已找到 {total:N0} 张壁纸");
        }
        else
        {
            _firstRunFullText = UiText.Format($"已找到 {total:N0} 张壁纸。");
            _firstRunShortText = UiText.Format($"已找到 {total:N0} 张壁纸");
        }

        UpdateFirstRunVisualActionLabel();
        _firstRunBannerActive = true;
        FirstRunWelcomeBanner.Visibility = Visibility.Visible;
        UpdateFirstRunWelcomeLayout(Workspace.ActualWidth);
    }

    private void UpdateFirstRunVisualActionLabel()
    {
        if (FirstRunVisualActionButton is null) return;
        FirstRunVisualActionButton.Content = _firstRunHasVisualIndex
            ? UiText.Get("按视觉色调")
            : UiText.Get("扫描色调与氛围…");
    }

    private void DismissFirstRunWelcomeBanner()
    {
        if (!_firstRunBannerActive && FirstRunWelcomeBanner.Visibility != Visibility.Visible)
            return;
        _firstRunBannerActive = false;
        FirstRunWelcomeBanner.Visibility = Visibility.Collapsed;
        ShowDeferredCommunityUpdateBannerIfReady();
    }

    private void FirstRunWelcomeBanner_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (FirstRunWelcomeBanner.Visibility == Visibility.Visible)
            UpdateFirstRunWelcomeLayout(Workspace.ActualWidth > 0 ? Workspace.ActualWidth : e.NewSize.Width);
    }

    private void UpdateFirstRunWelcomeLayout(double availableWidth)
    {
        if (FirstRunWelcomeBanner is null || FirstRunWelcomeBanner.Visibility != Visibility.Visible)
            return;

        bool dock = App.Current.IsDockMode;
        double narrowBreak = UiText.IsEnglish ? 640 : 560;
        double mediumBreak = UiText.IsEnglish ? 860 : 760;
        bool narrow = availableWidth > 0 && availableWidth < narrowBreak;
        bool medium = !narrow && availableWidth > 0 && availableWidth < mediumBreak;
        _firstRunCompactMode = dock || narrow;

        FirstRunWelcomeText.Text = (dock || narrow || medium) ? _firstRunShortText : _firstRunFullText;
        FirstRunAppearanceButton.Visibility = (dock || narrow || medium) ? Visibility.Collapsed : Visibility.Visible;
        FirstRunVisualActionButton.Visibility = dock ? Visibility.Collapsed : Visibility.Visible;

        if (narrow && !dock)
        {
            Grid.SetRow(FirstRunWelcomeText, 0);
            Grid.SetColumn(FirstRunWelcomeText, 0);
            Grid.SetColumnSpan(FirstRunWelcomeText, 2);

            Grid.SetRow(FirstRunWelcomeActions, 1);
            Grid.SetColumn(FirstRunWelcomeActions, 0);
            Grid.SetColumnSpan(FirstRunWelcomeActions, 3);
            FirstRunWelcomeActions.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            Grid.SetRow(FirstRunWelcomeText, 0);
            Grid.SetColumn(FirstRunWelcomeText, 0);
            Grid.SetColumnSpan(FirstRunWelcomeText, 1);

            Grid.SetRow(FirstRunWelcomeActions, 0);
            Grid.SetColumn(FirstRunWelcomeActions, 1);
            Grid.SetColumnSpan(FirstRunWelcomeActions, 1);
            FirstRunWelcomeActions.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    private async void FirstRunVisualAction_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_firstRunHasVisualIndex || ViewModel.HasVisualStyleIndex)
            {
                _firstRunHasVisualIndex = true;
                DismissFirstRunWelcomeBanner();
                if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
                SetClassificationPanelOpen(true);
                ApplyClassificationGrouping(FacetKind.ColorTone);
                return;
            }

            await OpenVisualVibeScanDialogAsync();
            if (ViewModel.HasVisualStyleIndex)
            {
                _firstRunHasVisualIndex = true;
                UpdateFirstRunVisualActionLabel();
                if (_firstRunCompactMode)
                    FirstRunVisualActionButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"First-run visual action failed: {ex}");
        }
    }

    private async void FirstRunAppearance_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await EditAppearanceAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"First-run appearance failed: {ex}");
        }
    }

    private async void FirstRunGuide_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DismissFirstRunWelcomeBanner();
            await ShowOnboardingGuideAsync(isFirstRun: false, initialModuleIndex: 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"First-run guide failed: {ex}");
        }
    }

    private void FirstRunDismiss_Click(object sender, RoutedEventArgs e) =>
        DismissFirstRunWelcomeBanner();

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
                ? UiText.Format($"已找到 {ViewModel.LibraryCount:N0} 张壁纸，社区分类匹配 {ViewModel.GetCommunityCatalogStatus().LocalItemHitCount:N0} 项。")
                : UiText.Get("还没有找到壁纸。在创意工坊订阅壁纸后，Steam 下载完成点「检查新订阅」。");
            GuideChapter[] chapters =
            [
                new(UiText.Get("浏览与搜索"), library,
                [
                    UiText.Get("在「分类目录」按作品、角色、作者或色调浏览；按 Ctrl+F / Ctrl+K 搜索，点 ? 查看检索语法。"),
                    UiText.Get("按 Alt+↑/←/→ 穿梭目录，按 F1 或 Ctrl+/ 查看全部快捷键。")
                ], UiText.Get("打开快捷键一览"), "shortcuts"),
                new(UiText.Get("工坊订阅与截图搜索"), UiText.Get("在「创意工坊 → 搜索与订阅」按关键词搜封面、粘贴链接或从截图找壁纸。"),
                [
                    UiText.Get("支持筛选类型与体积上限，也能在 B 站收藏导入窗口批量匹配收藏视频里的壁纸。"),
                    UiText.Get("Steam 下载完成后点「检查新订阅」即可核对新入库壁纸。")
                ], UiText.Get("打开工坊订阅"), "workshop"),
                new(UiText.Get("外观与封面"), UiText.Get("点右上角「主题外观」换主题与配色；背景默认跟随当前桌面壁纸。"),
                [
                    UiText.Get("可在自选背景图时分别裁切顶部横幅和左栏配图，并在「窗口材质」调整玻璃效果。"),
                    UiText.Get("在「轮播与性能」管理封面轮播与低占用模式；主题缓存管理位于此窗口内。")
                ], UiText.Get("打开外观与性能"), "appearance"),
                new(UiText.Get("筛选、视图与壁纸集"), UiText.Get("用「保存的视图」保存路径与筛选，用「壁纸集」和「播放列表」整理与轮播。"),
                [
                    UiText.Get("置顶到侧栏的视图可按 Ctrl+1..9 切换。"),
                    UiText.Get("批量操作支持修改标签、分级与壁纸集，并可按 Ctrl+Z 撤销。")
                ]),
                new(UiText.Get("标签与分类规则"), UiText.Get("新壁纸可在「待确认标签」集中核对，少量错标直接右键「编辑标签…」。"),
                [
                    UiText.Get("手动标签优先于个人规则和社区分类库。"),
                    UiText.Get("批量整理可在「规则与数据 → AI 分类与规则」导出待分类项并预览合并结果。")
                ], UiText.Get("打开 AI 分类教程"), "ai"),
                new(UiText.Get("社区分类与壁纸库维护"), UiText.Get("自带社区分类库支持更新与变动预览，并配有相似排查和健康检查。"),
                [
                    UiText.Get("「规则与数据 → 壁纸库检查」包含相似壁纸对比与只读健康检查。"),
                    UiText.Get("修改前可在「设置 → 数据备份与迁移」或「配置备份与还原 → 回滚历史快照…」做好备份。")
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
                Title = UiText.Get("功能指南"),
                Content = panel,
                SecondaryButtonText = UiText.Get("上一步"),
                CloseButtonText = UiText.Get("关闭"),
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
