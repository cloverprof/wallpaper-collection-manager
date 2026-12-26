using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _startupCommunityCheckStarted;
    private bool _communityBannerUpdating;
    private string? _deferredCommunityBannerText;

    private async Task CheckCommunityUpdateBannerOnStartupAsync()
    {
        if (_startupCommunityCheckStarted) return;
        _startupCommunityCheckStarted = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var manifest = await ViewModel.CheckCommunityUpdateManifestSilentlyAsync(cts.Token);
            if (!CanTouchUi || !IsLoaded || manifest is null) return;

            string text = UiText.Format($"发现新版社区分类库 {manifest.Version}（{manifest.WorkCount:N0} 作品 · {manifest.ItemCount:N0} 条壁纸标签，不覆盖个人规则与手动标签）");
            if (OnboardingState.ShouldShowCommunityUpdateBanner(IsFirstRunWelcomeBannerVisible()))
            {
                CommunityUpdateBannerText.Text = text;
                CommunityUpdateBanner.Visibility = Visibility.Visible;
            }
            else
            {
                _deferredCommunityBannerText = text;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Silent community manifest check skipped: {ex.Message}");
        }
    }

    private void ShowDeferredCommunityUpdateBannerIfReady()
    {
        if (_deferredCommunityBannerText is not { } text) return;
        if (!OnboardingState.ShouldShowCommunityUpdateBanner(IsFirstRunWelcomeBannerVisible())) return;
        _deferredCommunityBannerText = null;
        CommunityUpdateBannerText.Text = text;
        CommunityUpdateBanner.Visibility = Visibility.Visible;
    }

    private async void CommunityUpdateBannerApply_Click(object sender, RoutedEventArgs e)
    {
        if (_communityBannerUpdating || _editingClassification || ViewModel.IsLoading) return;
        _communityBannerUpdating = true;
        CommunityUpdateBannerApplyButton.IsEnabled = false;
        CommunityUpdateBannerDismissButton.IsEnabled = false;
        string previousBannerText = CommunityUpdateBannerText.Text;
        try
        {
            using var cts = new CancellationTokenSource();
            CommunityUpdateBannerText.Text = UiText.Get("正在下载并校验最新社区分类库…");
            var sync = await ViewModel.CheckAndUpdateCommunityCatalogAsync(forceDirect: false, cts.Token);
            CommunityUpdateBanner.Visibility = Visibility.Collapsed;
            UpdateUI();
            ShowClassificationNotice(sync.Updated
                ? UiText.Format($"社区分类库已热更至 {sync.Version}（{sync.WorkCount:N0} 作品、{sync.CharacterCount:N0} 角色、{sync.ItemCount:N0} 条壁纸标签，命中当前库 {sync.LocalItemHitCount:N0} 张）。")
                : UiText.Format($"当前已是最新社区分类库（{sync.Version}，命中当前库 {sync.LocalItemHitCount:N0} 张）。"));
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is HttpRequestException or InvalidOperationException or COMException)
        {
            CommunityUpdateBannerText.Text = previousBannerText;
            ShowClassificationNotice(UiText.Format($"社区分类库操作失败。{ex.Message}"));
        }
        finally
        {
            CommunityUpdateBannerApplyButton.IsEnabled = true;
            CommunityUpdateBannerDismissButton.IsEnabled = true;
            _communityBannerUpdating = false;
        }
    }

    private void CommunityUpdateBannerDismiss_Click(object sender, RoutedEventArgs e)
    {
        CommunityUpdateBanner.Visibility = Visibility.Collapsed;
    }

    private async void CommunityCatalogUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_communityBannerUpdating || _editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            var status = ViewModel.GetCommunityCatalogStatus();

            var enabledCheck = new CheckBox
            {
                Content = UiText.Get("启用社区公共分类库（只读底层，绝不覆盖本地规则与手动标签）"),
                IsChecked = status.Enabled
            };
            var statusText = new TextBlock
            {
                Text = FormatCommunityStatusText(status),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.88
            };
            var directCheck = new CheckBox
            {
                Content = UiText.Get("直连更新源（默认优先尝试国内可直连的 jsDelivr 镜像，失败再试 GitHub）"),
                IsChecked = false
            };

            var fileButton = new Button { Content = UiText.Get("从本地文件加载（.json / .gz）…") };
            var clipboardButton = new Button { Content = UiText.Get("从剪贴板识别短码 / 社区包") };
            var resetButton = new Button
            {
                Content = UiText.Get("恢复为随包内置版本"),
                Visibility = status.HasDownloadedPack ? Visibility.Visible : Visibility.Collapsed
            };
            var extraActionsRow1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            extraActionsRow1.Children.Add(fileButton);
            extraActionsRow1.Children.Add(clipboardButton);

            var guideLink = new HyperlinkButton
            {
                Foreground = ThemeService.Brush("PrimaryBrush"),
                Content = UiText.Get("查看社区共建与三层覆盖机制说明"),
                Padding = new Thickness(0, 2, 0, 0)
            };
            guideLink.Click += async (_, _) => await OpenCommunityGuideAsync();

            var quarkLink = new HyperlinkButton
            {
                Foreground = ThemeService.Brush("PrimaryBrush"),
                Content = UiText.Get("打开夸克网盘下载离线包与便携版（免 VPN）"),
                Padding = new Thickness(0, 2, 0, 0)
            };
            quarkLink.Click += async (_, _) =>
            {
                try { await Windows.System.Launcher.LaunchUriAsync(new Uri(CommunityClassification.QuarkDriveShareUrl)); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to open Quark link: {ex.Message}");
                }
            };

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(enabledCheck);
            body.Children.Add(statusText);
            body.Children.Add(directCheck);
            body.Children.Add(extraActionsRow1);
            if (status.HasDownloadedPack)
                body.Children.Add(resetButton);
            body.Children.Add(quarkLink);
            body.Children.Add(guideLink);

            var dialog = new ContentDialog
            {
                Title = UiText.Get("社区公共分类库与热更新"),
                XamlRoot = XamlRoot,
                Content = body,
                IsPrimaryButtonEnabled = status.Enabled,
                PrimaryButtonText = UiText.Get("在线检查更新"),
                CloseButtonText = UiText.Get("关闭"),
                DefaultButton = ContentDialogButton.Primary
            };
            enabledCheck.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
            enabledCheck.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
            FitBatchDialog(dialog);

            string pendingAction = "none";
            fileButton.Click += (_, _) =>
            {
                pendingAction = "import-file";
                dialog.Hide();
            };
            clipboardButton.Click += (_, _) =>
            {
                pendingAction = "import-clipboard";
                dialog.Hide();
            };
            resetButton.Click += (_, _) =>
            {
                pendingAction = "reset-bundled";
                dialog.Hide();
            };

            var choice = await dialog.ShowAsync();
            bool desiredEnabled = enabledCheck.IsChecked == true;
            if (desiredEnabled != status.Enabled && pendingAction == "none" && choice != ContentDialogResult.Primary)
            {
                await ViewModel.SetCommunityCatalogEnabledAsync(desiredEnabled);
                if (!desiredEnabled) CommunityUpdateBanner.Visibility = Visibility.Collapsed;
                UpdateUI();
                ShowClassificationNotice(desiredEnabled
                    ? UiText.Get("已启用社区公共分类库，壁纸已重新分类。")
                    : UiText.Get("已停用社区公共分类库，已无损切回仅本地规则。"));
                return;
            }

            if (pendingAction == "import-file")
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".json");
                picker.FileTypeFilter.Add(".gz");
                picker.FileTypeFilter.Add(".txt");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
                var file = await picker.PickSingleFileAsync();
                if (file is null) return;
                var inspection = await ViewModel.InspectCommunityFileAsync(file.Path);
                await ConfirmAndApplyCommunityInspectionAsync(inspection, "file");
                return;
            }

            if (pendingAction == "import-clipboard")
            {
                await ImportCommunityFromClipboardAsync(directCheck.IsChecked == true);
                return;
            }

            if (pendingAction == "reset-bundled")
            {
                var resetStatus = await ViewModel.ResetCommunityCatalogToBundledAsync();
                CommunityUpdateBanner.Visibility = Visibility.Collapsed;
                UpdateUI();
                ShowClassificationNotice(UiText.Format($"已恢复为随包内置社区底包（{resetStatus.WorkCount:N0} 作品、{resetStatus.ItemCount:N0} 条壁纸标签，命中当前库 {resetStatus.LocalItemHitCount:N0} 张）。"));
                return;
            }

            if (choice == ContentDialogResult.Primary)
            {
                if (!status.Enabled && desiredEnabled)
                    await ViewModel.SetCommunityCatalogEnabledAsync(true);

                using var cts = new CancellationTokenSource();
                ShowClassificationNotice(UiText.Get("正在检查社区分类库更新…"));
                var sync = await ViewModel.CheckAndUpdateCommunityCatalogAsync(directCheck.IsChecked == true, cts.Token);
                CommunityUpdateBanner.Visibility = Visibility.Collapsed;
                UpdateUI();
                if (sync.Updated)
                {
                    ShowClassificationNotice(UiText.Format($"社区分类库已热更至 {sync.Version}（{sync.WorkCount:N0} 作品、{sync.CharacterCount:N0} 角色、{sync.ItemCount:N0} 条壁纸标签，命中当前库 {sync.LocalItemHitCount:N0} 张）。"));
                }
                else
                {
                    ShowClassificationNotice(UiText.Format($"当前已是最新社区分类库（{sync.Version}，命中当前库 {sync.LocalItemHitCount:N0} 张）。"));
                }
            }
        }
        catch (OperationCanceledException)
        {
            ShowClassificationNotice(UiText.Get("已取消检查社区分类库更新。"));
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is HttpRequestException or InvalidOperationException or COMException)
        {
            ShowClassificationNotice(UiText.Format($"社区分类库操作失败。{ex.Message}"));
        }
        finally
        {
            _editingClassification = false;
        }
    }

    private async Task ImportCommunityFromClipboardAsync(bool forceDirect)
    {
        if (XamlRoot is null) return;
        var data = Clipboard.GetContent();
        if (!data.Contains(StandardDataFormats.Text))
        {
            ShowClassificationNotice(UiText.Get("剪贴板中没有文本。请先复制评论区压缩短码、社区包 JSON 或直链。"));
            return;
        }

        string rawText = await data.GetTextAsync();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            ShowClassificationNotice(UiText.Get("剪贴板中没有文本。请先复制评论区压缩短码、社区包 JSON 或直链。"));
            return;
        }

        if (!CommunityClassification.TryExtractCompactCode(rawText, out _, out _)
            && CommunityClassification.TryExtractDirectUrl(rawText, out string directUrl))
        {
            string host = Uri.TryCreate(directUrl, UriKind.Absolute, out var uri) ? uri.Host : directUrl;
            var urlConfirmDialog = new ContentDialog
            {
                Title = UiText.Get("确认从外部链接下载社区包"),
                XamlRoot = XamlRoot,
                Content = new TextBlock
                {
                    Text = UiText.Format($"检测到剪贴板包含外部链接（域名：{host}）：\n{directUrl}\n\n程序仅会按纯 JSON 规则校验加载，不会执行代码。确认从此地址下载吗？"),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = UiText.Get("确认下载"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(urlConfirmDialog);
            if (await urlConfirmDialog.ShowAsync() != ContentDialogResult.Primary)
            {
                ShowClassificationNotice(UiText.Get("已取消从外部链接下载。"));
                return;
            }
        }

        using var cts = new CancellationTokenSource();
        ShowClassificationNotice(UiText.Get("正在解析剪贴板中的社区分类内容…"));
        var inspection = await ViewModel.InspectCommunityClipboardAsync(rawText, forceDirect, cts.Token);
        await ConfirmAndApplyCommunityInspectionAsync(inspection, "clipboard");
    }

    private async Task ConfirmAndApplyCommunityInspectionAsync(CommunityClipboardInspection inspection, string sourceCode)
    {
        if (XamlRoot is null) return;
        var stats = CommunityClassification.CountStats(inspection.Rules);
        var impact = await Task.Run(() => ViewModel.PreviewCommunityImpact(inspection.Rules, inspection.RecommendMerge));

        string modeHint = inspection.RecommendMerge
            ? UiText.Get("建议选「增量合入社区层」，保留现有全部社区标签并只补充本次内容（不碰个人规则与手动标签）。")
            : UiText.Get("建议选「整包覆盖社区层」，用最新完整包干净替换旧社区缓存（不碰个人规则与手动标签）。");

        string previewText = UiText.Format($"解析通过：含 {stats.Works:N0} 个作品词条、{stats.Characters:N0} 个角色词条、{stats.Scenery:N0} 个景色词条、{stats.Items:N0} 条壁纸标签。\n{modeHint}")
            + "\n\n" + impact.FormatReadableSummary();

        var confirmDialog = new ContentDialog
        {
            Title = UiText.Format($"识别到{inspection.SourceKindLabel}"),
            XamlRoot = XamlRoot,
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = previewText, TextWrapping = TextWrapping.Wrap }
            },
            PrimaryButtonText = inspection.RecommendMerge ? UiText.Get("增量合入社区层（推荐）") : UiText.Get("整包覆盖社区层（推荐）"),
            SecondaryButtonText = inspection.RecommendMerge ? UiText.Get("整包覆盖社区层") : UiText.Get("增量合入社区层"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary
        };
        FitBatchDialog(confirmDialog);

        var confirm = await confirmDialog.ShowAsync();
        if (confirm is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
        {
            ShowClassificationNotice(UiText.Get("已取消导入社区分类内容。"));
            return;
        }

        bool mergeMode = confirm == ContentDialogResult.Primary ? inspection.RecommendMerge : !inspection.RecommendMerge;
        var updatedStatus = await ViewModel.ApplyCommunityCatalogRulesAsync(
            inspection.Rules,
            mergeIntoExisting: mergeMode,
            inspection.VersionLabel,
            sourceCode);
        CommunityUpdateBanner.Visibility = Visibility.Collapsed;
        UpdateUI();
        ShowClassificationNotice(mergeMode
            ? UiText.Format($"已增量合入社区分类库（现有 {updatedStatus.WorkCount:N0} 作品、{updatedStatus.ItemCount:N0} 条壁纸标签，命中当前库 {updatedStatus.LocalItemHitCount:N0} 张）。")
            : sourceCode == "file"
                ? UiText.Format($"已加载本地社区分类包（{updatedStatus.WorkCount:N0} 作品、{updatedStatus.ItemCount:N0} 条壁纸标签，命中当前库 {updatedStatus.LocalItemHitCount:N0} 张）。")
                : UiText.Format($"已覆盖更新社区分类库（{updatedStatus.WorkCount:N0} 作品、{updatedStatus.ItemCount:N0} 条壁纸标签，命中当前库 {updatedStatus.LocalItemHitCount:N0} 张）。"));
    }

    private async void CommunityExportSubmission_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            bool hasFilter = ViewModel.Wallpapers.Count > 0 && ViewModel.Wallpapers.Count < ViewModel.LibraryCount;
            var scopeChoices = new List<(bool FilteredOnly, string Label)>();
            if (hasFilter)
                scopeChoices.Add((true, UiText.Format($"当前筛选结果（{ViewModel.Wallpapers.Count:N0} 张）")));
            scopeChoices.Add((false, UiText.Format($"整个壁纸库（{ViewModel.LibraryCount:N0} 张）")));

            var scopeBox = new ComboBox
            {
                Header = UiText.Get("贡献范围"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = scopeChoices.Select(s => s.Label).ToArray(),
                SelectedIndex = 0
            };
            var excludeMatureCheck = new CheckBox
            {
                Content = new TextBlock { Text = UiText.Get("排除 R-18 壁纸与成人级词条"), TextWrapping = TextWrapping.Wrap },
                IsChecked = false
            };
            var past = ViewModel.PastContributions(excludeMature: false);
            var includePast = new CheckBox { IsChecked = true };
            var pastInfo = new TextBlock
            {
                FontSize = 12, Opacity = 0.85, TextWrapping = TextWrapping.Wrap,
                Text = ViewModel.HistoryStorageError
                    ? UiText.Get("历史文件读写失败，部分旧记录或分级可能缺失。请检查 classification.history.json。")
                    : UiText.Get("历史只在全库导出时加入。排除 R-18 时也会跳过分级未知的历史记录。")
            };
            void UpdateHistory()
            {
                bool available = scopeBox.SelectedIndex >= 0 && !scopeChoices[scopeBox.SelectedIndex].FilteredOnly;
                includePast.Visibility = available && past.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                pastInfo.Visibility = available && (past.Length > 0 || ViewModel.HistoryStorageError)
                    ? Visibility.Visible : Visibility.Collapsed;
                int count = excludeMatureCheck.IsChecked == true
                    ? ViewModel.PastContributions(excludeMature: true).Length : past.Length;
                includePast.Content = new TextBlock
                {
                    Text = UiText.Format($"包含已删除或退订的历史分类（{count:N0} 条）"),
                    TextWrapping = TextWrapping.Wrap
                };
                includePast.IsEnabled = count > 0;
            }
            scopeBox.SelectionChanged += (_, _) => UpdateHistory();
            excludeMatureCheck.Checked += (_, _) => UpdateHistory();
            excludeMatureCheck.Unchecked += (_, _) => UpdateHistory();
            UpdateHistory();
            var contributorBox = new TextBox
            {
                Header = UiText.Get("贡献者昵称（可选）"),
                PlaceholderText = UiText.Get("如昵称或 GitHub ID，可留空")
            };
            var noteBox = new TextBox
            {
                Header = UiText.Get("本次补充说明（可选）"),
                PlaceholderText = UiText.Get("如：补充 50 张鸣潮与崩铁角色标签")
            };
            var hintText = new TextBlock
            {
                Text = UiText.Get("导出时会自动剥离私人自定义标签、显示名称、壁纸标题与本地路径，只保留纯工坊 ID 与客观作品/角色/景色分类，并当场执行防误判体检。"),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.85
            };

            var copyEmailStatus = new TextBlock
            {
                Text = "",
                Opacity = 0.85,
                Visibility = Visibility.Collapsed
            };
            var copyEmailBtn = new Button
            {
                Content = UiText.Format($"复制投稿邮箱（{CommunityClassification.SubmissionEmail}）")
            };
            copyEmailBtn.Click += (_, _) =>
            {
                CopyPlainTextToClipboard(CommunityClassification.SubmissionEmail);
                copyEmailStatus.Text = UiText.Format($"已复制邮箱：{CommunityClassification.SubmissionEmail}（无 GitHub 账号也可直接发邮件投稿）");
                copyEmailStatus.Visibility = Visibility.Visible;
            };

            var issueLink = new HyperlinkButton
            {
                Foreground = ThemeService.Brush("PrimaryBrush"),
                Content = UiText.Get("或打开 GitHub 社区分类投稿页（支持直接粘贴或拖拽）"),
                Padding = new Thickness(0, 2, 0, 0)
            };
            issueLink.Click += async (_, _) =>
            {
                try { await Windows.System.Launcher.LaunchUriAsync(new Uri(CommunityClassification.RepoCommunityIssueUrl)); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to open community issue link: {ex.Message}");
                }
            };

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(scopeBox);
            body.Children.Add(excludeMatureCheck);
            body.Children.Add(includePast);
            body.Children.Add(pastInfo);
            body.Children.Add(contributorBox);
            body.Children.Add(noteBox);
            body.Children.Add(hintText);
            body.Children.Add(copyEmailBtn);
            body.Children.Add(copyEmailStatus);
            body.Children.Add(issueLink);

            var optionsDialog = new ContentDialog
            {
                Title = UiText.Get("导出社区分类贡献包"),
                XamlRoot = XamlRoot,
                Content = new ScrollViewer
                {
                    Content = body, MaxHeight = Math.Clamp(XamlRoot.Size.Height - 230, 160, 510),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                },
                PrimaryButtonText = UiText.Get("下一步：脱敏体检"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(optionsDialog);
            if (await optionsDialog.ShowAsync() != ContentDialogResult.Primary) return;

            bool filteredOnly = scopeChoices[Math.Clamp(scopeBox.SelectedIndex, 0, scopeChoices.Count - 1)].FilteredOnly;
            bool excludeMature = excludeMatureCheck.IsChecked == true;
            string? contributor = contributorBox.Text;
            string? note = noteBox.Text;

            var history = !filteredOnly && includePast.IsChecked == true && includePast.IsEnabled
                ? ViewModel.PastContributions(excludeMature) : [];
            var (json, report, candidateCount) = await Task.Run(() =>
                ViewModel.BuildCommunityContribution(filteredOnly, excludeMature, contributor, note, history));

            var stats = CommunityClassification.CountStats(report.Rules);
            if (report.HasErrors)
            {
                string errText = string.Join("\n", report.Diagnostics.Where(d => d.Severity == "error").Select(d => d.Message));
                ShowClassificationNotice(UiText.Format($"导出预检未通过：{errText}"));
                return;
            }
            if (stats.Works == 0 && stats.Scenery == 0 && stats.Items == 0)
            {
                ShowClassificationNotice(UiText.Get("当前范围内没有相对社区库新增或可贡献的客观分类数据。"));
                return;
            }

            string compactCode = CommunityClassification.EncodeCompactCode(report.Rules, isDelta: true);
            int jsonBytes = Encoding.UTF8.GetByteCount(json);
            bool smallEnoughForEmailBody = stats.Items <= 200 && jsonBytes <= 80 * 1024;

            var previewLines = new List<string>
            {
                UiText.Format($"已扫描 {candidateCount:N0} 张工坊壁纸，脱敏体检通过："),
                UiText.Format($"含 {stats.Works:N0} 个作品词条、{stats.Characters:N0} 个角色词条、{stats.Scenery:N0} 个景色词条、{stats.Items:N0} 条单张壁纸客观分类。")
            };
            int included = history.Count(entry => report.Rules.Items?.ContainsKey(entry.Id) == true);
            if (included > 0)
                previewLines.Add(UiText.Format($"已纳入 {included:N0} 条离库历史分类。发送前请核对工坊 ID。"));
            if (report.SkippedUnchangedItems > 0)
                previewLines.Add(UiText.Format($"已自动跳过 {report.SkippedUnchangedItems:N0} 条与当前社区库一致的壁纸，只导出新增或修正项。"));
            if (report.FilteredPoisonAliases > 0)
                previewLines.Add(UiText.Format($"已过滤 {report.FilteredPoisonAliases:N0} 个泛词别名。"));
            if (report.AutoGuardedShortAliases > 0)
                previewLines.Add(UiText.Format($"已为 {report.AutoGuardedShortAliases:N0} 个短英文角色名自动开启全词匹配防误判。"));
            if (report.FilteredExplicitAdultWorks > 0)
                previewLines.Add(UiText.Format($"已排除 {report.FilteredExplicitAdultWorks:N0} 个成人级词条。"));
            if (report.WarningCount > 0)
                previewLines.Add(UiText.Format($"另有 {report.WarningCount:N0} 条提醒，可在 PR 自动校验日志中查看细节。"));

            previewLines.Add(smallEnoughForEmailBody
                ? UiText.Format($"发邮件方式：先点下方复制邮箱 {CommunityClassification.SubmissionEmail}，再复制内容直接粘进邮件正文（或存成 .json 附件）发送即可。")
                : UiText.Format($"本次条目较多，推荐点「保存为 .json 文件…」作为附件发送到 {CommunityClassification.SubmissionEmail}，避免邮箱正文自动折行。"));

            var previewBody = new StackPanel { Spacing = 10 };
            previewBody.Children.Add(new TextBlock { Text = string.Join("\n", previewLines), TextWrapping = TextWrapping.Wrap });

            var previewFeedback = new TextBlock { Text = "", Opacity = 0.85, Visibility = Visibility.Collapsed };
            var quickButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var previewCopyEmail = new Button { Content = UiText.Format($"复制邮箱（{CommunityClassification.SubmissionEmail}）") };
            previewCopyEmail.Click += (_, _) =>
            {
                CopyPlainTextToClipboard(CommunityClassification.SubmissionEmail);
                previewFeedback.Text = UiText.Format($"已复制投稿邮箱：{CommunityClassification.SubmissionEmail}");
                previewFeedback.Visibility = Visibility.Visible;
            };
            quickButtons.Children.Add(previewCopyEmail);

            if (compactCode.Length <= 4000)
            {
                var copyCodeBtn = new Button { Content = UiText.Format($"复制评论区压缩短码（{compactCode.Length:N0} 字）") };
                copyCodeBtn.Click += (_, _) =>
                {
                    CopyPlainTextToClipboard(compactCode);
                    previewFeedback.Text = UiText.Get("已复制压缩短码，可直接贴进评论区或聊天框。");
                    previewFeedback.Visibility = Visibility.Visible;
                };
                quickButtons.Children.Add(copyCodeBtn);
            }

            previewBody.Children.Add(quickButtons);
            previewBody.Children.Add(previewFeedback);

            var previewDialog = new ContentDialog
            {
                Title = UiText.Get("社区贡献包脱敏体检完成"),
                XamlRoot = XamlRoot,
                Content = previewBody,
                PrimaryButtonText = UiText.Get("保存为 .json 文件…"),
                SecondaryButtonText = UiText.Get("复制到剪贴板"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(previewDialog);
            var saveChoice = await previewDialog.ShowAsync();

            if (saveChoice == ContentDialogResult.Secondary)
            {
                CopyPlainTextToClipboard(json);
                ShowClassificationNotice(UiText.Format($"已复制社区贡献包 JSON（{stats.Items:N0} 条壁纸标签），可直接粘贴发送到 {CommunityClassification.SubmissionEmail} 或 GitHub Issue。"));
                return;
            }
            if (saveChoice != ContentDialogResult.Primary) return;

            var picker = new FileSavePicker { SuggestedFileName = $"community-submission-{DateTime.Now:yyyyMMdd}" };
            picker.FileTypeChoices.Add(UiText.Get("社区分类贡献包"), new List<string> { ".json" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            await File.WriteAllTextAsync(file.Path, json, new UTF8Encoding(false));
            OpenExportDestination(file.Path);
            ShowClassificationNotice(UiText.Format($"已导出社区贡献包（{stats.Items:N0} 条壁纸标签），可发附件到 {CommunityClassification.SubmissionEmail}，或提交到 community/submissions/。"));
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is InvalidOperationException or COMException)
        {
            ShowClassificationNotice(UiText.Format($"导出社区贡献包失败。{ex.Message}"));
        }
        finally
        {
            _editingClassification = false;
        }
    }

    private static void CopyPlainTextToClipboard(string text)
    {
        var pkg = new DataPackage();
        pkg.SetText(text);
        Clipboard.SetContent(pkg);
    }

    private static string FormatCommunityStatusText(CommunityCatalogStatus status)
    {
        if (!status.Enabled)
            return UiText.Get("当前状态：已停用（仅使用你的本地规则与手动标签）。");
        return UiText.Format($"当前版本：{status.VersionLabel}（来源：{status.SourceLabel}）\n收录规模：{status.WorkCount:N0} 作品 · {status.CharacterCount:N0} 角色 · {status.SceneryCount:N0} 景色 · {status.ItemCount:N0} 条壁纸标签\n当前本地壁纸库精准命中：{status.LocalItemHitCount:N0} 张（另加标题关键词自动匹配）");
    }

    private async Task OpenCommunityGuideAsync()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, "Community-Classification.md"),
                Path.Combine(baseDir, "docs", "Community-Classification.md"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "docs", "Community-Classification.md"))
            ];
            string? localFile = candidates.FirstOrDefault(File.Exists);
            if (localFile is not null)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(localFile)
                {
                    UseShellExecute = true
                });
                return;
            }
            await Windows.System.Launcher.LaunchUriAsync(new Uri(CommunityClassification.RepoCommunityDocUrl));
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowClassificationNotice(UiText.Format($"无法打开社区规则说明。{ex.Message}"));
        }
    }
}
