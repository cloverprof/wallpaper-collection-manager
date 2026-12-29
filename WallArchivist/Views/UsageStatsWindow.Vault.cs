using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed partial class UsageStatsWindow
{
    private void RenderVaultTab()
    {
        if (_options.DataVault is not { } vault)
        {
            _contentHost.Children.Add(BuildEmptyState("\uE72E", UiText.Get("数据备份暂不可用"),
                UiText.Get("备份服务尚未初始化。")));
            return;
        }

        // Inline feedback banner (if any)
        if (!string.IsNullOrWhiteSpace(_vaultMessage))
        {
            var banner = new InfoBar
            {
                IsOpen = true,
                IsClosable = true,
                Severity = _vaultMessageIsError ? InfoBarSeverity.Error : InfoBarSeverity.Success,
                Message = _vaultMessage
            };
            banner.Closed += (_, _) => _vaultMessage = null;
            _contentHost.Children.Add(banner);
        }

        var prefs = AppearanceSettings.Read(LocalDataPaths.ProfileDirectory);
        var snapshots = vault.ListAutoBackupSnapshots();
        var latest = snapshots.FirstOrDefault(s => s.IsLatest) ?? snapshots.FirstOrDefault();

        // Layer 1: Auto-Backup Guardian Card
        _contentHost.Children.Add(BuildAutoBackupCard(vault, prefs, snapshots, latest));

        // Layer 2: One-Click Export & Smart Migration Package (.wallarchivist-backup.zip)
        _contentHost.Children.Add(BuildMigrationPackageCard(vault));

        // Pending Import Preview Card (shown after picking a backup package or rollback snapshot)
        if (_pendingImport is { } inspection)
            _contentHost.Children.Add(BuildImportPreviewCard(vault, inspection));

        // Layer 3: External Cloud Sync Folder Mirror
        _contentHost.Children.Add(BuildExternalSyncCard(vault, prefs));

        // Recent Rollback Snapshots Card (pre-import safety net)
        var rollbacks = vault.ListRollbackSnapshots();
        if (rollbacks.Count > 0)
            _contentHost.Children.Add(BuildRollbackSnapshotsCard(vault, rollbacks));
    }

    private Border BuildAutoBackupCard(
        PersonalDataVaultService vault,
        AppearanceSettings prefs,
        System.Collections.Generic.IReadOnlyList<AutoBackupSnapshotInfo> snapshots,
        AutoBackupSnapshotInfo? latest)
    {
        var body = new StackPanel { Spacing = 10 };

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    Children =
                    {
                        new FontIcon { Glyph = "\uEA18", FontSize = 15, Foreground = prefs.AutoBackupEnabled ? _successBrush : _warningBrush },
                        new TextBlock { Text = UiText.Get("自动备份"), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush },
                        new Border
                        {
                            CornerRadius = new CornerRadius(4),
                            BorderBrush = _borderBrush,
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(6, 1, 6, 1),
                            Background = _cardSubtleBrush,
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = new TextBlock
                            {
                                Text = prefs.AutoBackupEnabled ? UiText.Get("已开启") : UiText.Get("已关闭"),
                                FontSize = 12,
                                FontWeight = FontWeights.Medium,
                                Foreground = _textSecondaryBrush
                            }
                        }
                    }
                },
                new TextBlock
                {
                    Text = UiText.Get("将统计、规则、标签、壁纸集、视图与主题设置保存为本地 JSON 快照。"),
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = _textSecondaryBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };
        header.Children.Add(titleStack);

        var autoBackupTile = new ToggleTileCard(
            UiText.Get("自动备份"),
            defaultValue: true,
            initialValue: prefs.AutoBackupEnabled,
            _glassBrushes)
        {
            MinWidth = 172,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !_isVaultBusy
        };
        autoBackupTile.Toggled += isOn =>
        {
            SaveVaultAppearancePatch(p => p with { AutoBackupEnabled = isOn });
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            RenderActiveTab(keepScroll: true);
        };
        Grid.SetColumn(autoBackupTile, 1);
        header.Children.Add(autoBackupTile);
        body.Children.Add(header);

        string latestInfo = latest is not null
            ? UiText.Format($"最新快照：{latest.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {UsageStatsFormatters.FormatBytes(latest.SizeBytes)} · 保留 {snapshots.Count} 份快照")
            : UiText.Get("尚未生成自动快照，点击「立即备份」即可创建。");
        var latestInfoBlock = new TextBlock
        {
            Text = latestInfo,
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(latestInfoBlock, FontNumeralAlignment.Tabular);
        var backupDirBlock = new TextBlock
        {
            Text = vault.AutoBackupDirectory,
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        ToolTipService.SetToolTip(backupDirBlock, vault.AutoBackupDirectory);
        body.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = _cardSubtleBrush,
            Padding = new Thickness(10, 7, 10, 7),
            Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    latestInfoBlock,
                    backupDirBlock
                }
            }
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var backupNowBtn = CreateActionButton("\uE74E", UiText.Get("立即备份"), primary: true, enabled: !_isVaultBusy);
        backupNowBtn.Click += (_, _) => RunVaultAsync(() => RunAutoBackupNowAsync(vault, prefs));
        actions.Children.Add(backupNowBtn);

        var openDirBtn = CreateActionButton("\uE8B7", UiText.Get("打开备份目录"), primary: false, enabled: true);
        openDirBtn.Click += (_, _) => OpenFolderInExplorer(vault.AutoBackupDirectory);
        actions.Children.Add(openDirBtn);

        if (latest is not null)
        {
            var restoreLatestBtn = CreateActionButton("\uE777", UiText.Get("预览恢复最新快照"), primary: false, enabled: !_isVaultBusy);
            restoreLatestBtn.Click += (_, _) => RunVaultAsync(() => InspectPackageForPreviewAsync(vault, latest.FilePath));
            actions.Children.Add(restoreLatestBtn);
        }

        body.Children.Add(actions);
        return CreateCard(body, new Thickness(14, 12, 14, 12), borderOverride: prefs.AutoBackupEnabled ? _borderStrongBrush : null);
    }

    private Border BuildMigrationPackageCard(PersonalDataVaultService vault)
    {
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE8B8", FontSize = 15, Foreground = _accentBrush },
                        new TextBlock { Text = UiText.Get("导出与导入备份包"), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush }
                    }
                },
                new TextBlock
                {
                    Text = UiText.Get("导出为带校验清单的 .wallarchivist-backup.zip 文件，可用于跨设备迁移。"),
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = _textSecondaryBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var exportBtn = CreateActionButton("\uEDE1", UiText.Get("导出备份包…"), primary: true, enabled: !_isVaultBusy);
        exportBtn.Click += (_, _) => RunVaultAsync(() => ExportMigrationPackageAsync(vault));
        actions.Children.Add(exportBtn);

        var importBtn = CreateActionButton("\uE8B5", UiText.Get("导入 / 迁移包…"), primary: false, enabled: !_isVaultBusy);
        importBtn.Click += (_, _) => RunVaultAsync(() => PickAndInspectImportPackageAsync(vault));
        actions.Children.Add(importBtn);

        body.Children.Add(actions);
        return CreateCard(body);
    }

    private Border BuildImportPreviewCard(PersonalDataVaultService vault, VaultInspectionResult inspection)
    {
        var manifest = inspection.Manifest;
        var body = new StackPanel { Spacing = 10 };

        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            Children =
            {
                new FontIcon { Glyph = "\uE890", FontSize = 15, Foreground = _accentBrush },
                new TextBlock { Text = UiText.Get("迁移包校验通过 · 请确认导入方式"), FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush }
            }
        });

        var headlineBlock = new TextBlock
        {
            Text = $"{Path.GetFileName(inspection.ZipPath)}  ·  {UsageStatsFormatters.FormatManifestHeadline(manifest)}",
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(headlineBlock, FontNumeralAlignment.Tabular);
        body.Children.Add(headlineBlock);

        // 4-column metrics grid
        var metrics = UsageStatsFormatters.BuildManifestMetrics(manifest);
        var metricsGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int c = 0; c < 4; c++)
            metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < metrics.Count; i++)
        {
            int r = i / 4;
            if (i % 4 == 0) metricsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var metricValBlock = new TextBlock
            {
                Text = metrics[i].Value,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textPrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Typography.SetNumeralAlignment(metricValBlock, FontNumeralAlignment.Tabular);
            var cell = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = _cardSubtleBrush,
                Padding = new Thickness(9, 6, 9, 6),
                Child = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = metrics[i].Label, FontSize = 12, Foreground = _textSecondaryBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                        metricValBlock
                    }
                }
            };
            Grid.SetRow(cell, r);
            Grid.SetColumn(cell, i % 4);
            metricsGrid.Children.Add(cell);
        }
        body.Children.Add(metricsGrid);

        // Merge vs Replace mode selector (Studio V2 SegmentedIconStrip)
        var importModeStrip = new SegmentedIconStrip(
            [
                new SegmentedOption(UiText.Get("合并导入")),
                new SegmentedOption(UiText.Get("完整覆盖"))
            ],
            _pendingImportMode == VaultImportMode.Merge ? 0 : 1,
            _glassBrushes,
            UiText.Get("导入方式"))
        {
            MaxWidth = 320,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var importModeDesc = new TextBlock
        {
            Text = _pendingImportMode == VaultImportMode.Merge
                ? UiText.Get("合并导入（推荐）：保留本机数据，合并规则、标签、视图与统计")
                : UiText.Get("完整覆盖：以迁移包内容完全替换当前个人数据（适合新机还原或回滚）"),
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.Wrap
        };
        importModeStrip.SelectionChanged += idx =>
        {
            _pendingImportMode = idx == 0 ? VaultImportMode.Merge : VaultImportMode.Replace;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            importModeDesc.Text = _pendingImportMode == VaultImportMode.Merge
                ? UiText.Get("合并导入（推荐）：保留本机数据，合并规则、标签、视图与统计")
                : UiText.Get("完整覆盖：以迁移包内容完全替换当前个人数据（适合新机还原或回滚）");
        };
        body.Children.Add(new StackPanel { Spacing = 6, Children = { importModeStrip, importModeDesc } });

        body.Children.Add(new TextBlock
        {
            Text = UiText.Get("导入前会自动保存当前配置快照。"),
            FontSize = 12,
            Foreground = _successBrush,
            TextWrapping = TextWrapping.Wrap
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var confirmBtn = CreateActionButton("\uE73E", UiText.Get("确认导入并刷新"), primary: true, enabled: !_isVaultBusy);
        confirmBtn.Click += (_, _) => RunVaultAsync(() => ConfirmImportPackageAsync(vault, inspection, _pendingImportMode));
        actions.Children.Add(confirmBtn);

        var cancelBtn = CreateActionButton("\uE711", UiText.Get("取消"), primary: false, enabled: !_isVaultBusy);
        cancelBtn.Click += (_, _) =>
        {
            _pendingImport = null;
            RenderActiveTab(keepScroll: true);
        };
        actions.Children.Add(cancelBtn);
        body.Children.Add(actions);

        return CreateCard(body, new Thickness(14, 12, 14, 12), borderOverride: _accentBrush);
    }

    private Border BuildExternalSyncCard(PersonalDataVaultService vault, AppearanceSettings prefs)
    {
        var body = new StackPanel { Spacing = 10 };
        bool hasFolder = !string.IsNullOrWhiteSpace(prefs.ExtraBackupFolder);

        body.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE753", FontSize = 15, Foreground = hasFolder ? _successBrush : _textSecondaryBrush },
                        new TextBlock { Text = UiText.Get("外部同步目录"), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush }
                    }
                },
                new TextBlock
                {
                    Text = UiText.Get("指定 OneDrive 等本地同步文件夹，自动复制最新备份包。"),
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = _textSecondaryBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        });

        var extPathBlock = new TextBlock
        {
            Text = hasFolder ? prefs.ExtraBackupFolder : UiText.Get("尚未设置外部同步目录"),
            FontSize = 12,
            LineHeight = 18,
            Foreground = hasFolder ? _textPrimaryBrush : _textSecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = hasFolder
        };
        if (hasFolder)
            ToolTipService.SetToolTip(extPathBlock, prefs.ExtraBackupFolder);
        body.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = _cardSubtleBrush,
            Padding = new Thickness(10, 7, 10, 7),
            Child = extPathBlock
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var pickBtn = CreateActionButton("\uE8DA", UiText.Get("选择同步目录…"), primary: !hasFolder, enabled: !_isVaultBusy);
        pickBtn.Click += (_, _) => RunVaultAsync(() => PickExternalSyncFolderAsync(vault));
        actions.Children.Add(pickBtn);

        if (hasFolder)
        {
            var syncBtn = CreateActionButton("\uE895", UiText.Get("立即同步"), primary: true, enabled: !_isVaultBusy);
            syncBtn.Click += (_, _) => RunVaultAsync(() => SyncExternalFolderNowAsync(vault, prefs.ExtraBackupFolder));
            actions.Children.Add(syncBtn);

            var openBtn = CreateActionButton("\uE8B7", UiText.Get("打开目录"), primary: false, enabled: true);
            openBtn.Click += (_, _) => OpenFolderInExplorer(prefs.ExtraBackupFolder);
            actions.Children.Add(openBtn);

            var clearBtn = CreateActionButton("\uE74D", UiText.Get("清除"), primary: false, enabled: !_isVaultBusy);
            clearBtn.Click += (_, _) =>
            {
                SaveVaultAppearancePatch(p => p with { ExtraBackupFolder = "" });
                SetVaultStatus(UiText.Get("已清除外部云盘同步目录。"), isError: false);
                RenderActiveTab(keepScroll: true);
            };
            actions.Children.Add(clearBtn);
        }

        body.Children.Add(actions);
        return CreateCard(body);
    }

    private Border BuildRollbackSnapshotsCard(
        PersonalDataVaultService vault,
        System.Collections.Generic.IReadOnlyList<AutoBackupSnapshotInfo> rollbacks)
    {
        var body = new StackPanel { Spacing = 8 };
        var rollbackTitle = new TextBlock
        {
            Text = UiText.Format($"导入前自动回滚快照（{rollbacks.Count} 份）"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush
        };
        Typography.SetNumeralAlignment(rollbackTitle, FontNumeralAlignment.Tabular);
        body.Children.Add(rollbackTitle);

        foreach (var snap in rollbacks.Take(5))
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBlock = new TextBlock
            {
                Text = snap.FileName,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textPrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            ToolTipService.SetToolTip(nameBlock, snap.FileName);
            var snapMeta = new TextBlock
            {
                Text = $"{snap.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {UsageStatsFormatters.FormatBytes(snap.SizeBytes)}",
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            Typography.SetNumeralAlignment(snapMeta, FontNumeralAlignment.Tabular);
            var infoStack = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    nameBlock,
                    snapMeta
                }
            };
            row.Children.Add(infoStack);
            var previewBtn = CreateActionButton("\uE777", UiText.Get("预览恢复"), primary: false, enabled: !_isVaultBusy);
            var path = snap.FilePath;
            previewBtn.Click += (_, _) => RunVaultAsync(() => InspectPackageForPreviewAsync(vault, path));
            Grid.SetColumn(previewBtn, 1);
            row.Children.Add(previewBtn);
            body.Children.Add(row);
        }

        return CreateCard(body, subtle: true);
    }

    private async void RunVaultAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"UsageStatsWindow Vault action failed: {ex.Message}");
            if (!_isClosed)
            {
                SetVaultStatus(ex.Message, isError: true);
                RenderActiveTab(keepScroll: true);
            }
        }
    }

    private Button CreateActionButton(string glyph, string label, bool primary, bool enabled)
    {
        var btn = new Button
        {
            IsEnabled = enabled,
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 0, 12, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = glyph, FontSize = 13 },
                    new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        if (primary)
        {
            if (Application.Current.Resources.TryGetValue("GlassPrimaryButtonStyle", out var acc) && acc is Style accStyle)
                btn.Style = accStyle;
        }
        else
        {
            if (Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out var ghost) && ghost is Style ghostStyle)
                btn.Style = ghostStyle;
            btn.BorderBrush = _borderBrush;
            btn.Foreground = _textPrimaryBrush;
        }
        return btn;
    }

    private async Task RunAutoBackupNowAsync(PersonalDataVaultService vault, AppearanceSettings prefs)
    {
        if (_isVaultBusy || _isClosed) return;
        _isVaultBusy = true;
        RenderActiveTab(keepScroll: true);
        try
        {
            _options.UsageTracker?.Flush();
            var result = await Task.Run(() => vault.RunAutoBackup(
                enabled: true,
                extraBackupFolder: prefs.ExtraBackupFolder,
                force: true,
                allowEmptyProfile: false));
            if (_isClosed || _isHidden) return;
            if (result.Performed)
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                string extSuffix = result.ExternalMirrored ? UiText.Get("，并已同步到外部云盘目录。") : "。";
                SetVaultStatus(UiText.Get("已完成本地自动快照备份") + extSuffix, isError: false);
            }
            else
            {
                string skipReason = result.SkipReason ?? "";
                SetVaultStatus(UiText.Format($"未执行备份：{skipReason}"), isError: true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && !_isHidden)
                SetVaultStatus(UiText.Format($"备份失败：{ex.Message}"), isError: true);
        }
        finally
        {
            _isVaultBusy = false;
            if (!_isClosed && !_isHidden)
            {
                UpdateFooterStatus();
                RenderActiveTab(keepScroll: true);
            }
        }
    }

    private async Task ExportMigrationPackageAsync(PersonalDataVaultService vault)
    {
        if (_isVaultBusy || _isClosed) return;
        _isVaultBusy = true;
        RenderActiveTab(keepScroll: true);
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedFileName = $"WallArchivist-Migration-{DateTime.Now:yyyyMMdd}.wallarchivist-backup"
            };
            picker.FileTypeChoices.Add(UiText.Get("WallArchivist 迁移备份包"), [".zip"]);
            InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file is null || _isClosed) return;

            _options.UsageTracker?.Flush();
            var manifest = await Task.Run(() => vault.ExportBackupPackage(LocalDataPaths.ProfileDirectory, file.Path));
            if (_isClosed || _isHidden) return;
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            SetVaultStatus(UiText.Format($"已导出迁移包 {file.Name} · {UsageStatsFormatters.FormatManifestCompactSummary(manifest)}"), isError: false);
            _options.NotifyToast?.Invoke(UiText.Get("迁移包导出成功"), file.Name);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (!_isClosed && !_isHidden)
                SetVaultStatus(UiText.Format($"导出迁移包失败：{ex.Message}"), isError: true);
        }
        finally
        {
            _isVaultBusy = false;
            if (!_isClosed && !_isHidden)
                RenderActiveTab(keepScroll: true);
        }
    }

    private async Task PickAndInspectImportPackageAsync(PersonalDataVaultService vault)
    {
        if (_isVaultBusy || _isClosed) return;
        _isVaultBusy = true;
        RenderActiveTab(keepScroll: true);
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".zip");
            InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is null || _isClosed || _isHidden) return;
            await InspectPackageForPreviewCoreAsync(vault, file.Path);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!_isClosed && !_isHidden)
                SetVaultStatus(UiText.Format($"选择备份包失败：{ex.Message}"), isError: true);
        }
        finally
        {
            _isVaultBusy = false;
            if (!_isClosed && !_isHidden)
                RenderActiveTab(keepScroll: true);
        }
    }

    private async Task InspectPackageForPreviewAsync(PersonalDataVaultService vault, string zipPath)
    {
        if (_isVaultBusy || _isClosed) return;
        _isVaultBusy = true;
        try
        {
            await InspectPackageForPreviewCoreAsync(vault, zipPath);
        }
        finally
        {
            _isVaultBusy = false;
            if (!_isClosed && !_isHidden)
                RenderActiveTab(keepScroll: true);
        }
    }

    private async Task InspectPackageForPreviewCoreAsync(PersonalDataVaultService vault, string zipPath)
    {
        var outcome = await Task.Run(() =>
        {
            bool ok = vault.TryInspectBackupPackage(zipPath, out var res, out var err);
            return (ok, res, err);
        });
        if (_isClosed || _isHidden) return;
        if (outcome.ok && outcome.res is not null)
        {
            _pendingImport = outcome.res;
            _pendingImportMode = VaultImportMode.Merge;
            _vaultMessage = null;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
        }
        else
        {
            _pendingImport = null;
            string inspectErr = outcome.err ?? UiText.Get("未知错误");
            SetVaultStatus(UiText.Format($"备份包校验失败：{inspectErr}"), isError: true);
        }
    }

    private async Task ConfirmImportPackageAsync(PersonalDataVaultService vault, VaultInspectionResult inspection, VaultImportMode mode)
    {
        if (_isVaultBusy || _isClosed) return;
        _isVaultBusy = true;
        RenderActiveTab(keepScroll: true);
        try
        {
            _options.UsageTracker?.Flush();
            var result = await Task.Run(() => vault.ImportBackupPackage(inspection.ZipPath, LocalDataPaths.ProfileDirectory, mode));
            _pendingImport = null;
            await _options.ReloadAfterVaultImportAsync();
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            string modeLabel = mode == VaultImportMode.Merge ? UiText.Get("合并导入") : UiText.Get("完整覆盖");
            _options.NotifyToast?.Invoke(UiText.Get("个人数据已恢复"), modeLabel);
            if (_isClosed || _isHidden) return;
            ApplyTheme(ThemeService.Active);
            SetVaultStatus(
                UiText.Format($"已完成{modeLabel}导入（写入 {result.FilesWritten} · 合并 {result.FilesMerged}）。导入前快照已保存为 {Path.GetFileName(result.RollbackBackupPath)}"),
                isError: false);
            _insights = _options.BuildInsights(_rankBy);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && !_isHidden)
                SetVaultStatus(UiText.Format($"导入失败：{ex.Message}"), isError: true);
        }
        finally
        {
            _isVaultBusy = false;
            if (!_isClosed && !_isHidden)
            {
                UpdateLiveHeaderPill();
                UpdateFooterStatus();
                RenderActiveTab(keepScroll: true);
            }
        }
    }

    private async Task PickExternalSyncFolderAsync(PersonalDataVaultService vault)
    {
        if (_isVaultBusy || _isClosed) return;
        _isVaultBusy = true;
        RenderActiveTab(keepScroll: true);
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, _hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || _isClosed || _isHidden) return;

            SaveVaultAppearancePatch(p => p with { ExtraBackupFolder = folder.Path });
            await SyncExternalFolderCoreAsync(vault, folder.Path);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!_isClosed && !_isHidden)
                SetVaultStatus(UiText.Format($"选择同步目录失败：{ex.Message}"), isError: true);
        }
        finally
        {
            _isVaultBusy = false;
            if (!_isClosed && !_isHidden)
                RenderActiveTab(keepScroll: true);
        }
    }

    private async Task SyncExternalFolderNowAsync(PersonalDataVaultService vault, string folderPath)
    {
        if (_isVaultBusy || _isClosed) return;
        _isVaultBusy = true;
        RenderActiveTab(keepScroll: true);
        try
        {
            await SyncExternalFolderCoreAsync(vault, folderPath);
        }
        finally
        {
            _isVaultBusy = false;
            if (!_isClosed && !_isHidden)
                RenderActiveTab(keepScroll: true);
        }
    }

    private async Task SyncExternalFolderCoreAsync(PersonalDataVaultService vault, string folderPath)
    {
        try
        {
            _options.UsageTracker?.Flush();
            var result = await Task.Run(() => vault.SyncExternalMirrorNow(folderPath));
            if (_isClosed || _isHidden) return;
            if (result.ExternalMirrored)
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                SetVaultStatus(UiText.Format($"已同步最新迁移包到：{result.ExternalMirrorPath ?? folderPath}"), isError: false);
            }
            else
            {
                SetVaultStatus(UiText.Format($"外部同步未完成：{result.SkipReason ?? folderPath}"), isError: true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && !_isHidden)
                SetVaultStatus(UiText.Format($"同步失败：{ex.Message}"), isError: true);
        }
    }

    private static void SaveVaultAppearancePatch(Func<AppearanceSettings, AppearanceSettings> patch)
    {
        string dir = LocalDataPaths.ProfileDirectory;
        var updated = patch(AppearanceSettings.Read(dir)).Normalize();
        updated.Save(dir);
        ThemeService.Active.RecordPersisted(updated);
    }

    private void SetVaultStatus(string message, bool isError)
    {
        _vaultMessage = message;
        _vaultMessageIsError = isError;
    }

    private void OpenFolderInExplorer(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetVaultStatus(UiText.Format($"无法打开目录：{ex.Message}"), isError: true);
            RenderActiveTab(keepScroll: true);
            return;
        }

        if (!ShellOpenHelper.TryOpenFolderOrSelectFile(path, out string? error))
        {
            SetVaultStatus(UiText.Format($"无法打开目录：{error ?? path}"), isError: true);
            RenderActiveTab(keepScroll: true);
        }
    }
}
