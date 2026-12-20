using System.IO;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private async void LibraryHealth_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || _editingClassification || ViewModel.IsLoading || XamlRoot is null) return;
        _batchOperationRunning = true;
        try
        {
            var wallpapers = ViewModel.WallpaperSetLibrary.ToArray();
            var steam = App.Current.Services.GetService(typeof(ISteamLibraryService)) as ISteamLibraryService;
            string? engineExe = WallpaperEngineExecutable();
            var manualOverrides = ViewModel.ManualOverridesSnapshot();
            var diskSizes = ViewModel.DiskSizesSnapshot();

            var report = await ShowBatchProgressAsync(
                UiText.Get("壁纸库健康检查"),
                UiText.Format($"正在只读扫描 {wallpapers.Length:N0} 张壁纸与本地配置…"),
                (_, cancellation) => Task.Run(() =>
                {
                    var roots = (steam?.GetAllSteamLibraryPaths() ?? [])
                        .Select(lib => Path.Combine(lib, "steamapps", "workshop", "content", "431960"))
                        .Where(Directory.Exists)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    return LibraryHealthScanner.Scan(
                        wallpapers, roots, LocalDataPaths.ProfileDirectory,
                        manualOverrides, diskSizes, engineExe, cancellation);
                }, cancellation));

            _batchOperationRunning = false;
            await ShowLibraryHealthDialogAsync(report);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("巡检失败"), error.Message);
        }
        finally { _batchOperationRunning = false; }
    }

    private async Task ShowLibraryHealthDialogAsync(LibraryHealthReport report)
    {
        if (XamlRoot is not { } root) return;

        string totalSize = report.TotalLibraryBytes > 0 ? WallpaperDiskSize.FormatCompact(report.TotalLibraryBytes) : "0 B";
        string weStatus = report.WallpaperEngineDetected ? UiText.Get("已检测到 WE") : UiText.Get("未检测到 WE");
        var summaryBlock = new TextBlock
        {
            Text = UiText.Format($"共 {report.TotalWallpapers:N0} 张壁纸 · 总占用 {totalSize} · {weStatus}\n残缺目录 {report.CorruptProjects.Length:N0} · 缺失预览 {report.MissingPreviews.Length:N0} · 孤立配置 {report.OrphanedRecords.Length:N0}"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        };

        var typeSummaryParts = report.SizeByType.Take(5)
            .Select(t => $"{HealthTypeLabel(t.WallpaperType)} {t.Count:N0} ({WallpaperDiskSize.FormatCompact(t.Bytes)})");
        var typeSummaryBlock = new TextBlock
        {
            Text = string.Join(" · ", typeSummaryParts),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.78,
            Visibility = report.SizeByType.Length > 0 ? Visibility.Visible : Visibility.Collapsed
        };

        var sectionPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                UiText.Format($"体积占用排行 Top {report.LargestWallpapers.Length:N0}"),
                UiText.Format($"损坏或残缺目录（{report.CorruptProjects.Length:N0}）"),
                UiText.Format($"缺失预览图（{report.MissingPreviews.Length:N0}）"),
                UiText.Format($"孤立本地配置记录（{report.OrphanedRecords.Length:N0}）")
            }
        };

        var contentHost = new StackPanel { Spacing = 8 };
        var orphanList = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 260 };
        var cleanButton = new Button
        {
            Content = UiText.Get("安全清理已勾选的孤立配置"),
            IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var orphanHint = new TextBlock
        {
            Text = UiText.Get("只清理配置 JSON 中的失效条目并自动留 .previous 备份，绝不删除任何壁纸文件。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8
        };
        var currentOrphans = report.OrphanedRecords.ToList();

        void PopulateOrphans()
        {
            orphanList.Items.Clear();
            foreach (var rec in currentOrphans)
                orphanList.Items.Add(new ListViewItem { Content = rec.Label, Tag = rec });
            cleanButton.IsEnabled = false;
        }
        orphanList.SelectionChanged += (_, _) => cleanButton.IsEnabled = orphanList.SelectedItems.Count > 0;
        PopulateOrphans();

        bool cleanedAny = false;
        cleanButton.Click += async (_, _) =>
        {
            var chosen = orphanList.SelectedItems.OfType<ListViewItem>()
                .Select(i => i.Tag).OfType<OrphanConfigRecord>().ToArray();
            if (chosen.Length == 0) return;
            try
            {
                int cleaned = await Task.Run(() => LibraryHealthScanner.CleanupOrphanRecords(LocalDataPaths.ProfileDirectory, chosen));
                if (cleaned > 0)
                {
                    cleanedAny = true;
                    var chosenSet = chosen.ToHashSet();
                    currentOrphans.RemoveAll(chosenSet.Contains);
                    PopulateOrphans();
                    ShowToastNotification(UiText.Get("孤立配置已清理"), UiText.Format($"已安全清理 {cleaned:N0} 条孤立配置记录（已保留 .previous 备份）。"));
                }
            }
            catch (Exception ex) when (IsBatchError(ex))
            {
                ShowToastNotification(UiText.Get("清理失败"), ex.Message);
            }
        };

        void RenderSection(int index)
        {
            contentHost.Children.Clear();
            switch (index)
            {
                case 0:
                    if (report.LargestWallpapers.Length == 0)
                    {
                        contentHost.Children.Add(new TextBlock { Text = UiText.Get("暂无体积统计数据。"), Opacity = 0.78 });
                        return;
                    }
                    foreach (var item in report.LargestWallpapers)
                    {
                        contentHost.Children.Add(BuildHealthRow(
                            item.Title,
                            $"{HealthTypeLabel(item.WallpaperType)} · {WallpaperDiskSize.FormatCompact(item.Bytes)}",
                            item.ProjectJsonPath,
                            item.WorkshopId));
                    }
                    break;
                case 1:
                    if (report.CorruptProjects.Length == 0)
                    {
                        contentHost.Children.Add(new TextBlock { Text = UiText.Get("未发现损坏或缺少 project.json 的工坊目录。"), Opacity = 0.78 });
                        return;
                    }
                    foreach (var item in report.CorruptProjects)
                        contentHost.Children.Add(BuildHealthRow(item.Title, item.Detail, item.LocalPath, item.WorkshopId));
                    break;
                case 2:
                    if (report.MissingPreviews.Length == 0)
                    {
                        contentHost.Children.Add(new TextBlock { Text = UiText.Get("所有已加载壁纸都有可读的预览图文件。"), Opacity = 0.78 });
                        return;
                    }
                    foreach (var item in report.MissingPreviews)
                        contentHost.Children.Add(BuildHealthRow(item.Title, item.Detail, item.LocalPath, item.WorkshopId));
                    break;
                case 3:
                    contentHost.Children.Add(orphanHint);
                    if (currentOrphans.Count == 0)
                    {
                        contentHost.Children.Add(new TextBlock { Text = UiText.Get("没有发现孤立的本地配置记录。"), Opacity = 0.78 });
                        return;
                    }
                    contentHost.Children.Add(orphanList);
                    contentHost.Children.Add(cleanButton);
                    break;
            }
        }

        sectionPicker.SelectionChanged += (_, _) =>
        {
            if (sectionPicker.SelectedIndex >= 0) RenderSection(sectionPicker.SelectedIndex);
        };
        sectionPicker.SelectedIndex = report.CorruptProjects.Length > 0 ? 1
            : report.MissingPreviews.Length > 0 ? 2
            : 0;

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(summaryBlock);
        body.Children.Add(typeSummaryBlock);
        body.Children.Add(sectionPicker);
        body.Children.Add(new ScrollViewer
        {
            Content = contentHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Clamp(root.Size.Height - 280, 180, 420)
        });

        var dialog = new ContentDialog
        {
            Title = UiText.Get("壁纸库健康检查"),
            XamlRoot = root,
            Content = body,
            CloseButtonText = UiText.Get("关闭"),
            DefaultButton = ContentDialogButton.Close
        };
        FitBatchDialog(dialog);
        await dialog.ShowAsync();

        if (cleanedAny)
        {
            await ViewModel.ReloadProfileAfterCleanupAsync();
            UpdateUI();
        }
    }

    private static Grid BuildHealthRow(string title, string detail, string? localPath, string? workshopId)
    {
        var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 2 };
        var titleBlock = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
        ToolTipService.SetToolTip(titleBlock, title);
        info.Children.Add(titleBlock);
        info.Children.Add(new TextBlock { Text = detail, FontSize = 12, Opacity = 0.78, TextWrapping = TextWrapping.Wrap });
        row.Children.Add(info);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            var openDir = new Button { Content = UiText.Get("本地目录"), Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
            string target = localPath;
            openDir.Click += (_, _) =>
            {
                if (File.Exists(target)) WallpaperItem.OpenWallpaperLocation(target);
                else if (Directory.Exists(target))
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true }); }
                    catch { }
                }
            };
            actions.Children.Add(openDir);
        }
        if (ClassificationReviewQueue.IsWorkshopId(workshopId))
        {
            var ws = new HyperlinkButton
            {
                Content = UiText.Get("工坊页面"),
                Foreground = ThemeService.Brush("PrimaryBrush"),
                Padding = new Thickness(4, 2, 4, 2),
                FontSize = 12,
                NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}")
            };
            actions.Children.Add(ws);
        }
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        return row;
    }

    private static string HealthTypeLabel(string type) => type.Trim().ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "preset" => UiText.Get("预设"),
        "image" => UiText.Get("图片"),
        _ => UiText.Get("其他")
    };
}
