# WallArchivist

**为解决 Wallpaper Engine 壁纸无法分类，难以寻找而生的 Windows 管理工具。** 用AI协助给壁纸打标签分类，按作品IP，角色，作者等、浏览对比工坊订阅，批量操作，一键切换壁纸、开启配置界面。用自定义壁纸集收纳喜欢的图，再一键送进播放列表。

下了 2,000 多张壁纸，根本找不到想看的那张，这个程序就是为了解决这件事。因为**Wallpaper Engine作者的标题和标签极其混乱，信息残缺，关键词识别脚本恐怕无法达到理想效果。因此**分类也建议让 AI 帮你，项目中附了一份[给 AI 的 Markdown 分类规则](https://github.com/cloverprof/wallpaper-collection-manager/blob/main/docs/AI-Classification.md)。让你的harness读取然后识别你的壁纸吧！

不过，真的有神人能下 2,231张壁纸吗？咦？是我？

分类系统的逻辑是让每个壁纸都有自己的标签，而你可以通过选择按照哪种类型的标签分类，在分类一级后可以选择下一步的标签类型

例：选择作品|进入碧蓝航线文件夹→选择角色|进入新泽西文件夹→找到全部新泽西壁纸

人的贪欲永无止境，所以，下个痛快

[下载 Windows x64 便携版](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [English](docs/README.en.md) · [AI 分类指南](docs/AI-Classification.md)

![WallArchivist 的窗口模式，使用演示壁纸展示搜索、筛选和预览网格](docs/screenshots/library.jpg)

## 快速开始

1. 确认 Steam 和 Wallpaper Engine 已安装，已订阅的壁纸下载完成。
2. 从 [Releases](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) 下载 `WallArchivist-…-win-x64.zip`，把整个 ZIP 解压到同一个目录。
3. 运行 `WallArchivist.exe`。应用会查找 Steam 库中已下载的 Wallpaper Engine 工坊壁纸。默认打开侧栏，可在托盘菜单切换到窗口模式。

便携版包含 .NET 和 Windows App SDK 运行时。[Windows 版本兼容性](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)

## 功能

| 想做什么 | 从哪里开始 |
| --- | --- |
| 找到某个作品、角色或类型的壁纸 | **分类目录**、顶部搜索框 |
| 快速回到常用筛选和排序 | **保存的视图** |
| 给新订阅补标签 | **检查新订阅 → 待确认分类** |
| 多选、整理或一次加入播放列表 | **批量操作**、**壁纸集** |
| 打开 Wallpaper Engine 里的现有列表 | **播放列表 → Wallpaper Engine 播放列表** |
| 导入 AI 规则或备份配置 | **规则与数据**、齿轮菜单 |

### 分类、搜索和筛选

- **分层浏览。** 每层可按作品、角色、工坊作者、壁纸类型、景色等分组。比如先选作品，再按角色找图。点路径返回上级，点「全部壁纸」查看当前目录及子目录里的壁纸。
- **搜索。** 顶部搜索匹配标题、显示名或分类词，目录内还可单独搜索本层文件夹。麦克风按钮可调用 Windows 语音识别。
- **排序和视图。** 可组合壁纸数量、名称和 Steam 订阅时间排序。把当前目录、搜索、筛选和排序存成命名视图，之后一点就能恢复。
- **封面。** 文件夹会从其中的壁纸选取预览。也可右键壁纸，手动设为所在文件夹的封面。

![分类目录按作品分组，显示文件夹封面、壁纸数量和本层搜索](docs/screenshots/classification.jpg)

### 标签、命名和新订阅

- **核对标签来源。** 右键壁纸点「查看标签」可看分组依据。「编辑标签…」可搜索、新建、加入或移除作品、角色、景色和自定义标签。手动修正会保存在本机，导入新版规则后仍然生效。
- **检查新订阅。** 在 Steam 下载完成后点「检查新订阅」。新下载的壁纸会进入「待确认分类」，可逐张核对分类建议。也可用「待补角色标签」找漏标项。
- **批量整理。** 「批量操作」能给所选壁纸补同一组标签、管理收藏或取消 Steam 工坊订阅。也能对比筛选结果中的相似预览。
- **批量改显示名。** 可根据作品、角色等标签生成显示名，先预览再应用。显示名保存在 WallArchivist 配置中。

### 壁纸集和播放列表

「壁纸集」适合建自己的目录，例如「办公 → 低亮度」。可挑选单张壁纸、把现有分类导入壁纸集，或在集合里新建子文件夹。一个集合保存的是壁纸引用。

1. **加入播放列表。** 右键一个分类文件夹，或用「批量操作」多选文件夹和壁纸。也可从「壁纸集」选择一个或多个文件夹、壁纸或整个集合。
2. 点「加入播放列表」，选择 WallArchivist 或 Wallpaper Engine 的新建或已有列表。程序会展开所选文件夹，并跳过重复壁纸。
3. **编辑已有列表。** 打开「播放列表 → Wallpaper Engine 播放列表」读取现有列表。可编辑本机列表的名字和顺序，移除条目，或把 Steam 云列表另存为本机副本。
4. **保存。** 按提示从系统托盘退出 Wallpaper Engine，再保存对本机列表的改动。WallArchivist 自己的列表可设时间间隔和播放顺序。

![在 WallArchivist 中读取和编辑 Wallpaper Engine 播放列表](docs/screenshots/playlists.jpg)

### 侧栏、年龄分级和显示器

- 窗口和侧栏共用搜索、分类路径、多选和滚动位置。从托盘或窗口切换按钮进入侧栏，侧栏收起后可从屏幕右边缘唤回。
- 在「年龄分级」可组合勾选多个等级。「只看大众级风景」筛出带景色标签的大众级壁纸，可为它设置快捷键。
- 通过 Wallpaper Engine 切换壁纸。多屏时可指定显示器。
- 在 **设置 → 语言** 选择中文或 English。应用会重新打开并记住选择。

![英语模式下的侧栏，显示浏览、筛选和播放入口](docs/screenshots/sidebar.jpg)

### 自定义规则和备份

- **接入你选的 AI 或脚本。** 打开「规则与数据」，导出全库或当前筛选范围的标题、工坊标签、关键词和规则。导出文件在本机生成。外部工具可增补作品、角色、景色或单张壁纸的分类，再把规则 JSON 导入应用。[AI 分类指南](docs/AI-Classification.md)
- **检查分类依据。** 想用图片辅助分类时，可以自行提供预览图或视频帧。规格、导入示例和手动修正步骤见[分类使用说明](docs/library-classification.md)。
- **迁移配置。** 齿轮菜单支持导出和还原配置备份。默认数据目录为 `%LOCALAPPDATA%\WallArchivist`，也可用 `--profile "配置目录"` 启动独立配置。

## 从源码构建

使用 Windows、.NET 10 SDK 和 Windows SDK。在仓库根目录运行以下命令。

```powershell
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release
dotnet publish WallArchivist/WallArchivist.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishProfile= -p:WindowsAppSDKSelfContained=true -p:DebugType=none -p:DebugSymbols=false -o publish/win-x64
```

## 关于和许可

这是个用 AI 制作的 Wallpaper Engine 外置管理程序。

WallArchivist 基于 SpacervalLam 的 [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock)。原作者的版权声明和 MIT 许可全文保存在 [LICENSE](LICENSE)，也随便携包分发。便携包的 `licenses/` 目录收录随包运行时及第三方库的许可和声明。

WallArchivist 是独立的第三方工具。Steam、Wallpaper Engine 和工坊内容的权利归各自权利人。截图中的壁纸来自演示库。
