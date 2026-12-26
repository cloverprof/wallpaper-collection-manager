# WallArchivist AI 开发者指引（架构、排坑与扩展）

这份文档随仓库公开，也随安装包/便携包附带在 `WallArchivist.exe` 同级目录，方便有本地 AI Harness（Claude Code、Codex、Antigravity、Cursor、DeepSeek 等）的用户直接让 AI 看懂代码结构、修 bug 或加自定义功能。先读完本页，再按需求跳转到具体模块。

- **开源仓库地址**：`https://github.com/cloverprof/wallpaper-collection-manager`

[AI 分类执行协议](AI-Classification.md) · [AI 补标签教程](AI-Classification-Tutorial.md) · [社区分类库](Community-Classification.md) · [分类与检索规则](library-classification.md)

## 1. 从安装包目录出发的 4 步闭环（含快速起步提示）

只下载了安装包或便携版的用户，可以直接把 `WallArchivist.exe` 所在目录（含本文件）交给本地 AI Harness，按下面 4 步闭环：

1. **定位程序与数据目录**：确认 `WallArchivist.exe` 目录与本文件；按第 4 节解析用户数据目录（安装版默认 `%LOCALAPPDATA%\WallArchivist`，便携版看 `WallArchivist.profile.txt`）。
2. **`git clone` 源码**：在独立工作目录拉取开源仓库：`git clone https://github.com/cloverprof/wallpaper-collection-manager.git`（已在仓库内则跳过）。
3. **复现修 Bug / 加功能**：先用最小搜索确认目标模块，使用隔离参数 `--profile "$env:TEMP\WallArchivist-DevProfile" --windowed` 复现与验证，严禁触碰用户 `Library`、Steam 原文件或 `classification.manual.json`。
4. **快验与热更新**：按第 7 节跑 Release x64 零警告编译与 `ClassificationChecks`；如需让本地程序用上新改动，先提醒用户退出运行中的 `WallArchivist.exe` 并留好备份，再替换或从构建目录启动测试。

可以直接给 AI 助手发这段话：

```text
请先阅读 AI-Developer-Guide.md（仓库内位于 docs/AI-Developer-Guide.md），遵守里面的工程红线与本机数据安全要求。
开源仓库：https://github.com/cloverprof/wallpaper-collection-manager（如当前只有安装目录，请先 git clone 到独立目录）。
我要改动的功能是：<描述目标>。
改动前先用最小搜索确认相关文件，改完后运行 ClassificationChecks 和 Release x64 编译验证；
不要触碰用户的 Library 或 Steam 工坊原始文件，不要创建桌面快捷方式，也不要擅自发 B 站外网请求。
```

如果任务涉及看图识别未分类壁纸或截图，提醒助手：接 DeepSeek API 时务必使用支持原生识图的 `deepseek-flash`（DeepSeek-V4.1-Flash，兼容 OpenAI/Anthropic 接口，约 384 tokens/图），不要用旧纯文本 `deepseek-chat` 或 `deepseek-reasoner`。

## 2. 技术栈与目录结构

- **框架**：`.NET 10`（`net10.0-windows10.0.19041.0`）+ `WinUI 3`（模块化 `Windows App SDK 1.8`，非打包模式 `WindowsPackageType=None`），支持简体中文与英文（`WallArchivist/Assets/UiText.json`）。
- **核心目录**：
  - `WallArchivist/Classification/`：规则引擎、索引、壁纸集 V2、智能集查询、分享包、撤销栈、健康巡检、社区词库校验与合并。
  - `WallArchivist/Services/`：本机路径、外观与主题预设、材质状态、B 站导入与封面匹配 V2、创意工坊三通道、原生 GPU 滤镜、高清导出与 PKG/TEX 解包、三层数据保险箱、离线视觉推理。
  - `WallArchivist/ViewModels/`：主窗口视图模型及分类、社区、视觉、壁纸集、备份拆分文件。
  - `WallArchivist/Views/`：主页面（按模块拆分为 `MainPage.*.cs`）、壁纸卡片（`WallpaperItem.*.cs`）、8 个独立业务子窗口（连同 `InputDialog` 与 `enableLiveGlass: false` 的 `ToastNotificationWindow`，共 10 个 `WindowMaterialHelper.Sync` 调用点）与共享控件。
  - `WallArchivist/Assets/`：`ClassificationRules.json`（与 `community/community-classification.json` 字节一致）、`UiText.json`、主题图集与 `Models/` 下的 5 个离线视觉资产。
  - `native/WallGlass/`：可选 Rust 原生实时桌面折射模块（`wall_glass.dll`）。
  - `community/`：社区分类库 `community-classification.json`、`manifest.json`（当前 `v2026.12.25.2`：179 作品、988 角色、21 景色、1,827 条目）与投稿目录。
  - `tests/WallArchivist.ClassificationChecks/`：纯 .NET 回归测试套件、静态源码守卫检查（`MenuFlyoutGuardChecks`、`NativeImageStreamGuardChecks`）以及 `CommunityCli`。
  - `scripts/`：打包、邮件收稿与镜像同步脚本。

## 3. 核心模块地图

| 模块 | 关键文件 | 当前实现要点 |
| --- | --- | --- |
| 主界面、卡片布局与 5 层字形阴影 | `Styles/GlassControls.xaml`, `Views/MainPage.*.cs`, `Views/MainPage.QuickLook.cs`, `Views/WallpaperItem.xaml`, `Views/WallpaperItem.Layout.cs`, `Views/WallpaperItem.GlyphShadow.cs`, `Services/CardLayoutSpec.cs` | 统一玻璃控件样式与 `4/6/8/10/12` 圆角阶梯（零 `999` 胶囊）。默认 `1:1` 封面，支持 `Footer`（题注）/ `Overlay`（磨砂叠加）/ `CleanOverlay`（极净叠加）/ `Minimal`（纯图）。`CleanOverlay` 用统一白字加 5 层 GPU `DropShadow`（高亮度 `MeanLuma >= 0.72` 或高繁杂度自动增强至 `0.86`/`0.92`），共享单个 `TextBlock.GetAlphaMask()`。支持主画廊 `Space` 零常驻液态玻璃快速预览、主窗口 `Ctrl+V` 粘贴与外部拖图直接进入截图找壁纸 |
| 上一张回退、主动内存回收与通用基础设施 | `Services/WallpaperSwitchHistory.cs`, `Services/MemoryTrimHelper.cs`, `Services/ShellOpenHelper.cs`, `Services/SteamLibraryService.cs`, `Views/ShortcutHelpDialog.cs`, `Views/PlaylistEditorDialog.xaml.cs` | `WallpaperSwitchHistory` 提供 `Ctrl+Shift+B` 20 步壁纸回退栈（Toast/随机下拉/托盘联动并守卫公共场合模式）；`MemoryTrimHelper` 负责关闭重副窗及冷启动 4 秒后的温和 LOH/工作集回收；`ShellOpenHelper` 统一走系统默认文件管理器（零 `explorer.exe` 硬编码）；`SteamLibraryService` 探测 `HKCU`/`WOW6432Node`/`HKLM` 并支持 `custom-steam-paths.json` 手动目录；`ShortcutHelpDialog` 供全 7 副窗按 `F1` 查快捷键；`PlaylistEditorDialog` 合一双页签（已移除旧 `EnginePlaylistEditorDialog`） |
| 液态玻璃与子窗口材质 | `native/WallGlass/`, `Services/DesktopGlass.cs`, `Services/WindowMaterialState.cs`, `Views/WindowMaterialHelper.cs` | 可选 `wall_glass.dll` 提供 DComp 实时折射，默认关闭；共 10 个 `WindowMaterialHelper.Sync` 调用点（8 个独立业务子窗口 + `InputDialog` + `enableLiveGlass: false` 的 `ToastNotificationWindow`）统一接入 `WindowMaterialHelper`，单槽位让渡防止主/子窗口抢占折射，不可用或低占用模式自动回退 `FrostedBackdrop` |
| 分类引擎与视觉 V2 | `Classification/ClassificationFolderPath.cs`, `Classification/ClassificationIndex.cs`, `Services/VisualStyleTaxonomy.cs`, `Services/VisualStyleIndex.cs`, `Services/VisualPixelStyleAnalyzer.cs`, `Services/VisualVibeClassifier.cs` | 13 个活跃维度（9 常规 + 4 视觉；已移除 `Mood`）。双栏无滚动条分组选单（`ClassificationRegularColumn` / `ClassificationVisualColumn`）。色调 12 桶含 `multicolor` / `unclassified`，画风 14 类 + `unclassified` 严格门槛。`ShowTopicWorksInWorkView` 控制“按作品”视图是否显示 `topic-*` 夹 |
| 5 个内置离线视觉资产 | `Assets/Models/`, `Services/LocalVisionSessionPool.cs`, `Services/LocalFaceDetector.cs`, `Services/LocalVisualClassifier.cs` | 共 5 个文件：**3 个 ONNX 模型**（`anime_face_v1.4_n.onnx` 12.1 MB、`tinyclip_vit8m_uint8.onnx` 24.3 MB、`yunet_2023mar.onnx` 0.23 MB）+ **2 个 FP16 文本向量库**（`visual-scenery-bank.json` 35 KB、`visual-vibe-bank.json` 38 KB）。纯 CPU `OnnxRuntime` 1.22.0，按需加载，空闲 18 秒自动卸载 |
| 壁纸集 V2（手动 + 智能集） | `Classification/WallpaperSetStore.cs`, `Classification/SmartSetQuery.cs`, `Views/WallpaperSetsView.*.cs` | `wallpaper-sets.json`（`CurrentVersion = 2`），统一 `Manual`（可嵌套）与 `SmartFilter` 动态智能集、置顶 `Ctrl+1..9`，自动无损迁移 V1 与旧 `saved-views.json` |
| 主题预设与共享 `PresetBar` | `Services/ThemePresetStore.cs`, `Services/AppearanceSettings.cs`, `Views/MainPage.Appearance.Presets.cs`, `Views/PresetBar.cs` | `theme-presets.json`（上限 200 套，引用计数底图存于 `theme-presets/`），切换不覆盖卡片布局和系统行为。`PresetBar` 是跨窗口复用的 30 DIP 紧凑预设条（内置 `UiFlyouts` 菜单和行内编辑浮层，不嵌套 `ContentDialog`） |
| `7 + 更多` 批量栏与 6 模式阵列封面轮换 | `Services/BatchToolbarModel.cs`, `Views/MainPage.BatchToolbar.cs`, `Classification/FolderCoverRotation.cs`, `Services/CoverCrossfadeStateMachine.cs`, `Views/MainPage.Appearance.cs` | 窄窗自动溢出进“更多”，支持批量展开文件夹与按需“恢复自动封面（N 个文件夹）”。封面轮换支持 6 种模式（`Random` / `RowWave` / `ColumnWave` / `DiagonalWave` / `Sequential` / `Checkerboard`）与 5 档时长（300–1500 ms）及 4×3 点阵实时预览 |
| 层级独立多置顶与排序（`ScopedMultiPin`） | `Classification/PinnedItemsStore.cs`, `Views/MainPage.Classification.cs`, `Views/WallpaperItem.xaml`, `ViewModels/MainViewModel.Backup.cs` | 持久化于 `pinned-items.json`（`version: 1`），按 `all` / `facet:<FacetKind>` / `path:...` / `set:<SetId>` 严格隔离；卡片右上角无底胶囊微缩图钉复用 5 层字形阴影；`TagOrganizer` 激活时禁用右键置顶防冲突；备份恢复/Vault 导入后自动 `Reload()` 并参与 Vault 智能合并 |
| 4 级本地精细分级（`ArchiveRating`） | `Services/ArchiveRatingPatch.cs`, `Classification/ClassificationReviewQueue.cs`, `Views/ArchiveRatingMenus.cs`, `Views/MainPage.RatingFilters.cs` | `Safe` / `Mild` / `Nsfw` / `Adult` / `Unknown` 四档与 `Ctrl+Shift+G` 公共场合模式（全链路联动主画廊、壁纸集、Quick Look 灯箱、定时播单/轮播、上一张回退、随机抽卡盘与工坊浏览器）；`ArchiveRatingPatchPlanner` 保护 `RatingSource.Manual` 不被 AI 覆盖、拒绝仅封面降级工坊原标 `Mature`、完整画面降级走待确认队列 |
| 快速标签整理双模式（`TagOrganizer`） | `Services/TagOrganizerState.cs`, `ViewModels/MainViewModel.TagOrganizer.cs`, `Views/MainPage.TagOrganizer.cs`, `Views/MainPage.TagOrganizer.Actions.cs` | 侧栏「整理 → 标签整理」入口，与 `BatchMode` 互斥且支持携带选区进入；6 维度、Gmail 三态、多选赋标/画笔双模式（`Shift+点击` 文件夹确认）、`Mature` 降级保护、防跳动暂留集、画风自动锁定 `VisualStyleFieldLock.StyleScales`、共享 20 步 `LibraryUndoManager` |
| 20 步撤销栈 | `Classification/LibraryUndoManager.cs`, `ViewModels/MainViewModel.Classification.cs`, `Views/MainPage.Shell.cs` | `MaxEntries = 20`，`Ctrl+Z` 与分类状态条右侧“撤销”按钮共用，覆盖标签、分组、R-18、暂时隐藏、文件夹封面设置/恢复（含批量）及隐藏/恢复分类 |
| B 站工作台 V3 与封面匹配 V2（20 UI + 12 Coordinator） | `Services/BilibiliHarvestCoordinator.cs`（另拆 `Analysis` / `Batch` / `Cleanup` / `Compilation` / `Covers` / `Execution` / `Rescore` / `Restore` / `Scanning` / `Selection` / `WorkshopCache` 共 12 个 partial 文件）、`Services/BilibiliHarvestWorkbenchModels.cs`、`Services/BilibiliHarvestSpaceStats.cs`、`Services/BilibiliCompilationAlternatives.cs`、`Services/BilibiliHarvestCheckpointStore.cs`、`Services/BilibiliCoverMatcher.cs`、`Views/BilibiliHarvestWindow.xaml` 及 19 个 `.cs`（`AuthAndScan`、`CandidateCell`、`CandidateGrid`、`Commands`、`Compilation`、`DownloadTracker`、`ExecutionBar`、`FilterBar`、`ImageBinding`、`ImageCache`、`Inspector`、`Navigation`、`Presets`、`Restore`、`SpaceDrawer`、`Theme`、`Wheel`、`Workspace`、`xaml.cs`，共 20 文件，已删旧 `Cards`/`Comparison`/`Paging`） | 主从式全宽架构：左侧 8 个直白分组（`可订阅` / `已在库中` / `需要确认` / `仅网盘链接` / `壁纸合集` / `没找到壁纸` / `其他视频` / `操作记录`）+ 固定 9 槽 `RenderTransform` 轻弧滚轮与三态状态灯；右侧无翻页多行网格（`大图`/`紧凑` 切换，不以 `DisplayLimit` 截断）+ 96/24 MiB 已解码 `WriteableBitmap` LRU single-flight 缓存；`Space` 不透明放大对比层（`1×–4×` `Ctrl+滚轮`、`←`/`→`、`0`、`Enter`、`Space`/`Esc`）；合集 4×2 网格与版本切换浮层；底栏类型占比+磁盘占用明细抽屉与多来源撤回；执行后通过 `DownloadTracker` 实时追踪 Steam 下载进度与卡住重试；`CleanupIntent` 状态机（`None` / `ExplicitKeep` / `ExplicitRemoval` / `AfterSuccessfulSubscription`）。`BilibiliCoverMatcher` V2 为纯 .NET 双向局部重合算法（12×12 → 24×24 → 40×40、WIC 解码、角标掩码、Huber 水印抑制）。断点文件 `bilibili-harvest-checkpoint.json` `CurrentVersion = 3`（`CurrentDiscoveryVersion = 2`、`CurrentVisualScorerVersion = 2`） |
| 创意工坊三通道 | `Services/WorkshopSearchGateway.cs`, `Services/WorkshopNativeQueryAdapter.cs`, `Services/WorkshopSsrParser.cs`, `Services/WorkshopWebApiClient.cs`, `Views/WorkshopBrowserWindow.*.cs` | 原生 `ISteamUGC`、Web SSR 与可选 Web API Key（DPAPI `CurrentUser` 加密），统一 `WA-*` 诊断码 |
| Studio V2 与桌面 GPU 滤镜 | `Views/WallpaperConfigPanel.*.cs`, `Services/WallpaperFxProfile.cs`, `Services/DesktopWorkerWHost.cs`, `Services/DesktopFxRenderer.cs` | 4 标签工作台、36 DIP `StudioScrubberBar`、`wallpaper-fx.json` 配方，纯 C# P/Invoke 调用 `d3d11.dll` / `dcomp.dll` / `d3dcompiler_47.dll`，零外部插件，静态配置仅渲染 1 帧 |
| 高清导出与 PKG/TEX 解包 | `Services/WallpaperHdExporter.cs`, `Services/PkgTexUnpacker.cs`, `Views/WallpaperHdExportWindow.*.cs` | Image/Video/Scene/Web 四类导出，纯 C# 流式解析 `.pkg`/`.mpkg` 与 `.tex` |
| 三层数据保险箱与库体检 | `Services/PersonalDataVaultService.cs`, `Services/LibraryBackupStore.cs`, `Views/UsageStatsWindow.Health.cs` | `AutoBackup\` 滚动日快照、单文件 `.wallarchivist-backup.zip`（38 项个人文件 + 预设底图，逐文件 SHA-256，上限 80 MB，排除缓存、`bilibili-session.local.dat` 与 `custom-steam-paths.json`）、可选云盘同步镜像；播单/壁纸集/目录设置/待确认队列均支持 `.previous` 损坏自动回退；原库健康检查已并入使用统计中心“维护与体检”页签 |

## 4. 本机数据路径与安全边界

所有用户数据位置统一通过 `Services/LocalDataPaths.cs` 解析：
1. `--profile "<dir>"`
2. `WALLARCHIVIST_DATA_DIRECTORY`（兼容旧 `WALLPAPERDOCK_DATA_DIRECTORY`）
3. `WallArchivist.exe` 旁的 `WallArchivist.profile.txt`（便携版）
4. `%LOCALAPPDATA%\WallArchivist`（安装版默认）

写任何个人 JSON 都走 `ClassificationStore.WriteAtomic(path, json, keepBackup: true)`（临时文件替换 + `.previous` 快照），不要用裸 `File.WriteAllText` 覆盖正式配置。`classification.manual.json` 是用户手动编辑，任何自动扫描、视觉索引或社区更新逻辑都不得写入或覆盖它。

## 5. 常用本机配置文件 JSON 字段速查表与安全改配流程

本节字段名、默认值、取值范围和枚举序列化类型均直接核对自当前源码（除 `wallpaper-config.json` 写出为 PascalCase 外，其余 Store 默认使用 **camelCase** 键名；**特别注意每个文件究竟使用字符串枚举还是整数枚举**，写错类型会导致读取失败或回退默认值）。

### 5.1 安全改配 5 步铁律

直接修改 Profile 目录（按第 4 节解析）下的个人 JSON 配置前，必须按顺序执行：

1. **确认退出**：先确认 `WallArchivist.exe`（含系统托盘驻留进程）已完全退出，避免内存态在退出或防抖保存时回写覆盖磁盘改动。
2. **改前备份**：将目标文件原样复制一份 `<原文件名>.previous`（或带时间戳的副本），保证随时可回滚。
3. **UTF-8 无 BOM 原子写入**：先写入同目录临时文件 `<原文件名>.tmp`（UTF-8 无 BOM），确认写完且校验无误后再替换正式文件，禁止裸覆盖截断。
4. **校验语法与枚举**：用 `ConvertFrom-Json` 或 `python -m json.tool` 检查 JSON 合法，并逐项核对数值范围、必填字段以及枚举类型（字符串 vs 整数）。
5. **重启验收**：重新启动 `WallArchivist.exe` 核对效果；如软件提示文件损坏或表现异常，立即退出并还原 `.previous` 备份。

> **严禁 AI 擅自触碰的文件**：
> - `bilibili-session.local.dat`（DPAPI `CurrentUser` 加密的 B 站登录态，严禁读取、复制、外发或修改）
> - `workshop.webapi-key.dpapi`（DPAPI `CurrentUser` 加密的 Steam Web API Key）
> - 用户 `Library` 媒体目录及 Steam 工坊原文件（`<SteamLibrary>\steamapps\workshop\content\431960\...`）
> - `classification.manual.json` 与 `classification.overrides.json`（用户手动标签优先级最高；**除非用户明确点名要改某一条目**，日常补分类一律输出 `patch.json` 走软件预览合并）
> - 其余如 `AutoBackup\` 快照、`session-state.json`、`usage-stats.json`、`bilibili-harvest-checkpoint.json`（`version: 3`）仅在排障且用户确认时改动。

### 5.2 `wallpaper-sets.json`（手动集与智能集 V2）

来源：`Classification/WallpaperSetStore.cs`、`Classification/SmartSetQuery.cs`。序列化器为 `ClassificationRules.JsonOptions`（camelCase，**枚举为整数**）。

- **顶层字段**：`version`（固定写 `2`；兼容读取 `1` 并自动升版）、`folders`（`WallpaperSetFolder[]`）、`savedViewsMigrated`（`bool`，是否已完成旧 `saved-views.json` 迁移）。
- **节点字段**：
  - `id`：`Guid` 字符串（非空且唯一）
  - `parentId`：`Guid | null`（`SmartFilter` 必须为 `null`；手动子文件夹必须指向 `Manual` 父节点）
  - `name`：`string`（同层级唯一，最多 `60` 字符）
  - `wallpapers`：`{ "key": "workshop:<十进制ID>", "title": "<标题>" }[]`（`key` 大小写不敏感去重；`SmartFilter` 必须为 `[]`）
  - `kind`：`WallpaperSetKind` **整数**：`0` = `Manual`，`1` = `SmartFilter`（虽然内部统计兼容字符串，但反序列化必须写整数）
  - `pinned`：`bool`（仅顶层有效；置顶项按名称顺序映射 `Ctrl+1..9`）
  - `smartQuery`：`Manual` 写 `null`；`SmartFilter` 必填
- **`smartQuery` 核心字段**：
  - `folders`：`[{ "key": { "kind": <FacetKind整数>, "id": "<slug或空>" }, "name": "<显示名>" }]`
  - `groupings`：`{ "0": <FacetKind整数> }`（键为层级深度 `>= 0`）
  - `committedTokens`：`string[]`（已提交检索 chip，如排除词 `-xxx`、维度词等）
  - `folderSearch`：`string`
  - `classificationOpen` / `showWallpapers` / `missingCharacterOnly` / `unclassifiedOnly` / `themeCachedOnly`：`bool`
  - `ageRatings`：`WallpaperRatingFilter` **整数位掩码**（`1` = 全年龄/Safe，`2` = 轻度/Mild，`4` = R-18/Adult，`8` = 未分级/Unknown，`16` = 大尺度/Nsfw，`31` = All；配合 `ratingFilterVersion: 2`，旧存档 `< 2` 中含 `4` 会自动扩展为 `4 | 16 = 20` 偏严无损迁移）
  - `workshopFavoriteFilter`：`bool`；`workshopFavoriteIds`：`ulong[] | null`（上限 `50000`，未开启过滤写 `null`）
  - `sortRules`：`[{ "field": <GallerySortField整数>, "descending": bool }] | null`（**区分语义**：`null` 表示继承全局排序，`[]` 表示显式恢复默认顺序）
- **常用整数枚举速查**：
  - `FacetKind`：`0` Work，`1` Character，`2` Author，`3` Type，`4` Scenery，`5` WorkshopTag，`6` Preference，`7` TitleKeyword，`8` Custom，`9` ColorTone，`10` Brightness，`11` Complexity，~~`12` Mood（已弃用仅占位）~~，`13` StyleScale，`14` Rating
  - `GallerySortField`：`0` WallpaperCount，`1` Name，`2` SubscriptionTime，`3` DiskSize，`4` CreationTime，`5` UpdateTime，`6` WorkshopSubscribers，`7` WorkshopFavorites，`8` WorkshopScore，`9` ApprovedTrophy，`10` Random

最小结构示例（`CheckGuideExamples()` 仅校验 `AI-Classification.md` 与 `library-classification.md`，此处示例不会干扰单测）：

```json
{
  "version": 2,
  "savedViewsMigrated": true,
  "folders": [
    {
      "id": "11111111-1111-1111-1111-111111111111",
      "parentId": null,
      "name": "精选静态",
      "wallpapers": [{ "key": "workshop:1234567890", "title": "示例壁纸" }],
      "kind": 0,
      "pinned": true,
      "smartQuery": null
    },
    {
      "id": "22222222-2222-2222-2222-222222222222",
      "parentId": null,
      "name": "蓝调全年龄场景",
      "wallpapers": [],
      "kind": 1,
      "pinned": false,
      "smartQuery": {
        "folders": [
          { "key": { "kind": 9, "id": "blue" }, "name": "蓝调" },
          { "key": { "kind": 3, "id": "scene" }, "name": "场景" }
        ],
        "groupings": {},
        "committedTokens": [],
        "folderSearch": "",
        "classificationOpen": true,
        "showWallpapers": true,
        "ageRatings": 1,
        "missingCharacterOnly": false,
        "unclassifiedOnly": false,
        "themeCachedOnly": false,
        "workshopFavoriteFilter": false,
        "workshopFavoriteIds": null,
        "sortRules": null
      }
    }
  ]
}
```

### 5.3 外观、主界面与分类视图设置

- **`appearance.json`**（`Services/AppearanceSettings.cs`，camelCase；注意**字符串枚举与整数枚举混用**，已逐项标明）：

| 分组 | 字段名 | 类型 / 取值与枚举格式 | 默认值 / 说明 |
| --- | --- | --- | --- |
| 卡片布局 | `cardInfoLayout` | **字符串**：`Footer` / `Overlay` / `Minimal` / `CleanOverlay` | `Footer`；改此字段建议同步置 `cardLayoutUserSet: true`，避免旧迁移逻辑将未标记的 `Overlay` 改回 `Footer` |
| 卡片布局 | `cardAspectRatio` | **字符串**：`Square` / `FourThree` / `Widescreen` | `Square` |
| 卡片布局 | `cardDensity` | **字符串**：`Compact` / `Standard` / `Large` | `Standard` |
| 卡片布局 | `cardTitleLines` | `int`：`1` 或 `2` | `2` |
| 卡片布局 | `fillPreviews`, `cardShowTypeBadge`, `cardShowSizeBadge`, `cardShowRatingBadge` | `bool` | 均为 `true` |
| 封面轮换 | `rotateCovers`, `rotateMature`, `rotateUnknown` | `bool` | `true` / `false` / `false` |
| 封面轮换 | `coverRotationPattern` | **字符串**：`Random` / `RowWave` / `ColumnWave` / `DiagonalWave` / `Sequential` / `Checkerboard` | `Random` |
| 封面轮换 | `coverTransitionMs` | `int`：`200..2000`（UI 常用档：`300` / `500` / `800` / `1000` / `1500`） | `300` |
| 封面轮换 | `intervalSeconds` | `int`：`5..120` | `12` |
| 主题与材质 | `mode` | **整数** `ThemePreference`：`0` FollowSystem / `1` Light / `2` Dark | 新装默认 `2` |
| 主题与材质 | `scene` | `string`：`mono` / `city` / `camp` / `prism` / `gilt` / `custom` | `city`（`custom` 需有效 `artworkId`） |
| 主题与材质 | `finish` | **整数** `WindowFinish`：`0` Solid / `1` Acrylic / `2` Blur / `3` Glass / `4` Mica | 有 `wall_glass.dll` 且 Win11 x64 新装默认 `3`，否则 `1` |
| 主题与材质 | `realtimeGlass` | `bool` | `false`（实时桌面折射主开关，对应液态玻璃） |
| 主题与材质 | `surface`, `tint`, `frost`, `refraction`, `saturation` | `int`：`0..100` | `38` / `45` / `31` / `69` / `62` |
| 主题与材质 | `shade` / `pattern` / `texture` / `freezeBehind` | `int 0..80` / `0..3` / `0..100` / `bool` | `12` / `1` / `70` / `true` |
| 主题与材质 | `textReadability` | **整数** `TextReadabilityMode`：`0` Auto / `1` AlwaysShadow / `2` Off | `0` |
| 主题与材质 | `accent`, `background` | 6 位 hex 字符串或 `null` | `null`（自动取色） |
| 主题与材质 | `followWallpaper`, `smartFaceFraming`, `compactHeader`, `activePresetId` | `bool` / `bool` / `bool` / `Guid?` | `true` / `true` / `false` / 省略 |
| 侧栏 | `railVisible`, `railFollowWindowMaterial`, `railTranslucent`, `railSurface`, `railArtworkOpacity` | `bool` / `bool` / `bool` / `0..100` / `0..100` | `true` / `true` / `true` / `35` / `45` |
| 性能与行为 | `lowMemory` | `bool`（开启会禁用轮换和 UI 音效并降解码预算） | `false` |
| 性能与行为 | `themeCacheLimitMb` | `int`：`0`（不限）或 `50..4096` | `250` |
| 性能与行为 | `uiSoundsEnabled`, `uiSoundPack`, `uiSoundVolume`, `uiSoundCustomFolder` | `bool` / `soft_glass`\|`soft_tactile`\|`dewdrop`\|`soft_wood`\|`muted_synth`\|`custom` / `0.0..1.0` / `string` | `false` / `soft_glass` / `0.55` / `""` |
| 性能与行为 | `autoBackupEnabled`, `extraBackupFolder`, `autoCheckUpdates` | `bool` / `string` / `bool` | `true` / `""` / `true` |
| 性能与行为 | `closeBehavior` | **字符串**：`AskOnce` / `MinimizeToTray` / `Exit` | `AskOnce` |

- **`classification.directory.json`**（`ClassificationDirectorySettings`，camelCase，整数枚举）：核心开关为 `showTopicWorksInWorkView`（`bool`，默认 `true`，控制“按作品”视图是否显示 `topic-*` 泛题材夹）；其余字段含 `groupings`（深度到 `FacetKind` 整数）、`hiddenFolders`、`covers`、`sortRules`、`savedViews`（旧 V1）、`sceneryShortcut`、`displayPrefixes`。
- **`language.txt`**（`Services/UiText.cs`）：纯文本单值文件（UTF-8 无 BOM），仅接受 `zh-CN` 或 `en-US`。

### 5.4 `theme-presets.json`（主题预设与引用计数底图）

来源：`Services/ThemePresetStore.cs`（camelCase，枚举同 `appearance.json`）。

- **顶层结构**：`version`（`1`）、`presets`（`ThemePreset[]`，上限 `200` 套，名称最长 `60` 字符且不可重名）。
- **单条结构**：`id`（`Guid`）、`name`、`settings`（含 `scene`、`artworkId`、`artworkTint`、`artworkAccent`、`artworkAspect`、`focusX`/`Y`、`zoom`、`rail*`、`textReadability`、`finish`、`surface`/`tint`/`frost`/`refraction`/`realtimeGlass`/`saturation`/`freezeBehind`、`shade`/`pattern`/`texture`、`mode`、`accent`、`background`、`compactHeader`、`followWallpaper`、`smartFaceFraming`；**不含**卡片布局和系统行为字段）、`sourceWallpaperKey`（可空）、`createdUtc`、`updatedUtc`。
- **底图引用计数注意**：自定义底图存放于 `theme-presets/<artworkId>.png`（`artworkId` 为 32 位小写十六进制；旧版根目录 `theme-<artworkId>.png` 仅作回退兼容）。软件按 `theme-presets.json` 与 `appearance.json` 联合引用计数回收孤儿底图；**不要**单独删除或改名 `theme-presets/*.png`，改 `artworkId` 时必须同步核对目标 PNG 文件存在。

### 5.5 窗口预设与 `wallpaper-fx.json`

| 文件名 | 枚举格式 | 顶层 / 核心字段（除注明外为 camelCase） |
| --- | --- | --- |
| `bilibili-candidate-preferences.json` | **字符串** | `version` (`1`), `linkTabs`, 遗留兼容字段 `displayLimit` (`3`/`5`/`8`/`10`, 默认 `5`；**V3 UI 已取消分页截断**，仅作旧存档与预设兼容), `autoCleanupOnSelect`, `highConfidence` / `needsReview`（含 `sort` [`Recommended`/`Subscribers`/`WilsonRating`/`SizeAscending`/`SizeDescending`/`CoverSimilarity`]、`typePreference` [`Balanced`/`Scene`/`Video`/`Web`]、`minVisualPercent`、`minSubscribers`、`allowedTypes`、`sizeRules`、`minResolutionHeight`、`preferCraftedScenes`、`autoSelectFirst`）, `customPresets`（上限 `50`）, `activePresetId`, `lastScanOptions`（`includeWatchLater`, `favoriteFolderIds`, `maxVideosToScan`, `enableCoverOcr`） |
| `workshop-filter-presets.json` | **整数** | `schemaVersion` (`1`), `rememberQuestionable`, `activePresetId`, `lastBrowseState`（`sort`, `requiredTags`, `excludedTags`, `hideLocallyInstalled`）, `presets`（上限 `50`，每项 `id`/`name`/`query`/`updatedUtc`）, `recentSearches`（上限 `30`）。安全不变量：保存与加载均强制剥离 `Mature`(R-18) 且永不含 Steam Web API Key |
| `wallpaper-naming-presets.json` | **字符串** | `schemaVersion` (`1`), `activePresetId`, `lastRule`, `presets`（上限 `50`）。规则字段：`mode` (`Prefix`/`Replace`/`Restore`), `kinds`（`FacetKind` 名称数组，如 `["Character"]`）, `separator`（默认 `" · "`，最长 `16`）, `requireAllKinds`, `overwrite`, `skipTitleMatches`, `skipAliasMatches` |
| `pinned-items.json` | 字符串键 | `version` (`1`), `scopes`（键为严格隔离的 Scope：`all`、`facet:<FacetKind>`、`path:<FacetKind>:<Id>/...`、`set:<SetId>`；值为有序项键数组：文件夹 `folder:<FacetKind>:<Id>` / 壁纸集子夹 `folder:Set:<Guid>`、壁纸 `workshop:<id>` 或本地 `project.json` 路径；Vault 智能合并保留本地顺位并追加导入新项去重） |
| `hd-export-preferences.json` | **字符串** | `version` (`1`), `lastExportDirectory`, `lastUnpackDirectory`, `imageFormat` (`Png`/`Jpeg`/`Webp`), `resolutionPreset` (`Original`/`Fhd1080p`/`Qhd1440p`/`Uhd4k`/`Custom`), `customWidth`, `customHeight`, `convertTexToPng`, `unpackFilter` (`All`/`Visual`/`Audio`/`Video`) |
| `wallpaper-config.json` | 混合（**写出 PascalCase**，读取不区分大小写） | `Version` (`1`), `Preferences`（Studio 浮窗/侧栏位置尺寸置顶等）, `PresetsByWallpaper`, `CachedValues`, `FilterRecipes`（WE 原生属性缓存与预设，键将 `\` 规范为 `/`） |
| `wallpaper-fx.json` | **整数** | `version` (`1`), `profilesByWallpaper`（键为正斜杠路径），`customFxRecipes`（`id`, `name`, `fxProfile`, `weProperties`, `createdUtc`, `updatedUtc`）。`fxProfile` 核心字段：`enabled` (`bool`), `temperature` / `tint` (`-100..100`), `blackPoint` (`-50..100`), `nightDim` (`0..80`), `vignetteStrength` (`0..100`), `vignetteRadius` (`20..95`), `grainStrength` (`0..100`), `grainScale` (`50..250`), `grainAnimated` (`bool`), `scanlineStrength` (`0..100`), `scanlineDensity` (`1..4`), `staticFogDensity` (`0..100`), `staticFogHeight` (`15..100`), `staticFogPlacement`（`FogPlacement` **整数**：`0` Bottom / `1` Top / `2` Edges / `3` Full）, `staticFogColorHex` (`#D8E4F2`), `dynamicFogDensity` (`0..100`), `dynamicFogSpeed` (`10..200`), `dynamicFogScale` (`40..200`), `dynamicFogHeight` (`20..100`), `dynamicFogAngleDeg` (`-180..180`), `dynamicFogColorHex` (`#DCE8F8`), `dustDensity` (`0..100`), `dustSpeed` (`10..200`), `dustSize` (`50..200`), `dustColorHex` (`#FFF4DC`) |

### 5.6 `visual-style-index.json`（支持按字段锁定，建议通过 `patch.json` 更新）

来源：`Services/VisualStyleIndex.cs`、`Services/VisualStyleTaxonomy.cs`、`Classification/ClassificationRules.cs`（camelCase 紧凑 JSON）。

- **结构**：`version`（`2`），`entries` 字典键格式为 `workshop:<十进制ID>`（工坊壁纸）或本地 `project.json` 路径；每条含 `colorTones` (`string[]`)、`brightness` (`string`)、`complexity` (`string`)、`styleScales` (`string[]`)、`previewWriteTicks` (`long`)、`previewLength` (`long`)、`analyzerVersion`（当前 `2`；新建未扫条目或解锁待重算条目为 `0`）、`hasSemantic` (`bool`)，以及可选位标志 `lockedFields`（`[Flags]` 整数，值为 `0` 时省略以保持与旧版 JSON 100% 兼容）。
- **`lockedFields` 位标志**：`1` = `ColorTones`、`2` = `Brightness`、`4` = `Complexity`、`8` = `StyleScales`（`15` = 全部 4 个字段）。`VisualStyleIndex.UpsertBatch` 在合并扫描结果时会原样保留所有已锁定字段，仅刷新未锁定字段以及时间戳/版本号；因此无论是增量扫、全量重扫还是 `AnalyzerVersion` 升级重扫，都不会覆盖锁定字段。
- **4 个视觉维度 ID 枚举**：
  - `colorTones`（12 项）：`blue`、`cyan`、`red`、`pink`、`orange`、`yellow`、`green`、`purple`、`monochrome`、`ivory`、`multicolor`、`unclassified`
  - `brightness`（3 项）：`dark`、`balanced`、`bright`
  - `complexity`（3 项）：`minimal`、`moderate`、`intricate`
  - `styleScales`（14 类 + `unclassified`）：`grand-epic`、`character-closeup`、`duo-group`、`ornate-painterly`、`anime-fresh`、`scifi-mecha`、`chinese-ink`、`high-fantasy`、`photorealistic`、`minimal-abstract`、`pixel-retro`、`dark-gothic`、`urban-city`、`nature-ecology`、`unclassified`
- **推荐更新通道**：日常纠偏不要直接手改磁盘上的 `visual-style-index.json`，请在 `patch.json` 的 `items["<WorkshopId>"].visual` 中填写待纠偏字段（未写 `"lock": false` 时默认锁定对应已提供字段；`"lock": false` 可解锁对应字段或全部解锁并置 `analyzerVersion = 0` 以便下次小模型重扫重新计算）。导入合并时软件会严格校验所有视觉 ID，将纠偏原子写入 `visual-style-index.json`，并剥离 `visual` 字段后再保存 `classification.rules.json`；社区投稿清洗也会自动剥离个人 `visual` 纠偏与 `customTags`。

## 6. 硬工程红线与避坑表

下面这些约束有的是血泪闪退经验，有的已经写进 `tests/WallArchivist.ClassificationChecks` 的静态扫描守卫，破线会直接挂 CI 或引发线上崩盘：

| 红线 | 正确做法 | 原因 / 守卫 |
| --- | --- | --- |
| 零 `.AsRandomAccessStream(` | 统一走 `NativeImageStreamGuard` / 原生 WinRT 流 API | `.NET 10` 非打包 WinUI 3 下易触发早关与解码竞态；由 `NativeImageStreamGuardChecks` 全量扫描生产 `.cs` |
| 零裸 `new MenuFlyout(` | C# 里调用 `UiFlyouts.CreateMenu(...)`，XAML 里每个 `<MenuFlyout>` 必须配 `UiFlyouts.Decorate(...)` | 保证全站亚克力令牌、低占用与高对比度回退一致；由 `MenuFlyoutGuardChecks` 全量扫描 `.cs` 与 `.xaml` |
| 严禁 `Dispose()` `TextBlock.GetAlphaMask()` 返回的笔刷 | 只在卸载时把 `shadow.Mask = null` 并清空托管引用 | 该 `CompositionBrush` 归 `TextBlock` 缓存所有；释放一次后同一控件永远返回已关闭对象导致阴影消失 |
| 字形阴影尺寸必须绑定 `RenderSize` | 优先取 `_target.RenderSize`（退回 `ActualWidth`/`ActualHeight`），不要只依赖 `IsLoaded` 门控 | WinUI 3 的 `GetAlphaMask()` 铺满排版框 `RenderSize` 而非紧凑文字宽，用 `ActualWidth` 会横向压扁；布局/模式切换后 `IsLoaded` 可能滞后 |
| 独立窗口统一走 `WindowMaterialHelper` | `Sync` 会自动调 `WindowChrome.DisableBorder` 与单槽位折射让渡；在 `Closed` / `Hide` 时务必调用 `Detach`；标题栏按钮色走 `ApplyTitleBarColors` | 防止原生 `DComp` 目标与桌面捕获排除句柄泄漏，防止主子窗口双折射卡顿 |
| 零未经触发的 B 站外网请求 | 只有用户明确点击登录、扫描、补充候选等操作才请求 B 站接口；重算封面复用缓存图，不重拉 B 站列表 | 保护账号风控与隐私；测试阶段一律用离线样本或 mock |
| 严禁触碰 `Library` 原文件与创建桌面快捷方式 | 测试与开发全部使用临时目录或 `--profile "<临时目录>"`，严禁移动/修改用户工坊媒体或往桌面丢 `.lnk` | 避免破坏用户壁纸库和桌面环境 |
| 单文件 `< 1,000` 行纪律 | 新功能按职责拆到 partial 类或独立 Service（如 `BilibiliHarvestWindow.CandidateCell.cs`）；存量超千行大文件只做必要增量改动，不继续无限膨胀 | 保持 AI 与人类都易读、易审校、少合并冲突（注：现有若干历史文件超过 1,000 行，新增文件与拆模块时应守住 `< 1,000` 行上限） |
| 保持双语 `UiText.json` 成对 | 每次新增或修改 `UiText.Get("...")`、`UiText.Format($"...")` 或 `Resources` 键，同步补齐 `WallArchivist/Assets/UiText.json` 的 `English` 项 | `ClassificationChecks` 会静态扫描全部 `.cs` 与 `UiText.json`，缺一条英文翻译就会报错 |
| 文档示例 JSON 可直接导入 | `docs/AI-Classification.md` 与 `docs/library-classification.md` 中的每一个 ```` ```json ```` 代码块都会被 `Program.cs` 的 `CheckGuideExamples()` 当作补丁解析测试 | 放非补丁 JSON 示例时请改用 `text` 围栏，避免破坏单测 |
| 保持内置底包字节一致 | 更新 `community/community-classification.json` 时同步更新 `WallArchivist/Assets/ClassificationRules.json` 和 `community/manifest.json` | `CharacterGroupingChecks` 校验两者字节完全一致，`--validate-community` 校验 SHA-256 |

## 7. 标准构建、单测与校验命令

环境需要 **Windows 10/11 x64** 和 **.NET 10 SDK**（仓库 `scripts/build-installer.ps1` 也会自动探测便携 SDK 目录）。

```powershell
# 1. Release x64 零警告编译（跳过完整自包含 publish，适合日常迭代）
dotnet build WallArchivist/WallArchivist.csproj -c Release -p:Platform=x64 -p:TreatWarningsAsErrors=true

# 2. 跑核心回归测试与静态源码守卫（含 MenuFlyout、AsRandomAccessStream、UiText 双语、文档 JSON 示例）
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release

# 3. 校验社区分类库结构、工坊 ID 与 SHA-256 清单
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community

# 4. 校验 Python 发布与收稿脚本单元测试
python -m unittest discover -s tests -p "test_*.py"
```

如需构建自包含便携包或安装包：

```powershell
# 可选：先编译原生实时桌面折射模块（需要 Rust 工具链）
./native/WallGlass/Build.ps1

# 发布自包含包并编译 Inno Setup 安装器（仅发版时执行）
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -BuildPortableZip
```

用隔离资料库试运行而不影响日常配置：

```powershell
WallArchivist.exe --profile "$env:TEMP\WallArchivist-DevProfile" --windowed
```

## 8. 给想贡献 PR 的开发者

- 提 bug 修复或功能 PR 前，确认以上第 1–3 条命令全部通过。
- 只改文档时，确认相对路径无死链、UTF-8 编码干净、不破坏 `CheckGuideExamples()`，并跑一遍 `ClassificationChecks`。
- 提交社区分类标签请走“分享与贡献 → 导出社区分类贡献包…”，不要把完整个人备份、截图拼图或 `bilibili-session.local.dat` 提交到仓库。
