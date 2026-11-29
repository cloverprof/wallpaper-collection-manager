# WallArchivist

这是个用 AI 制作的 Wallpaper Engine 外置管理程序。下了 2,000 多张壁纸，不分类就找不到想看的那张，这个程序就是为了解决这件事。分类也建议让 AI 帮你，毕竟关键词不全。项目附了一份[给 AI 的 Markdown 分类规则](docs/AI-Classification.md)。

不过，真的有神人能下 2,000 张壁纸吗？咦？是我？

WallArchivist 在 Windows 上整理 Wallpaper Engine 壁纸。窗口和侧栏共用壁纸库、分类目录和本地设置。

## 安装

1. 在 Windows x64 上安装 Steam 和 Wallpaper Engine。系统兼容性参见 [.NET 10 支持列表](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)。
2. 下载 Windows x64 ZIP，将全部文件解压到同一个目录。[GitHub Releases](https://github.com/cloverprof/wallpaper-collection-manager/releases)
3. 运行 `WallArchivist.exe`。从托盘菜单可以打开窗口、切换到侧栏或退出。

发行包附带 .NET 和 Windows App SDK 运行时。全新安装的默认数据目录为 `%LOCALAPPDATA%\WallArchivist`。用 `--profile "配置目录"` 可打开指定配置。

切换侧栏和窗口时会保留搜索、分类路径、多选和滚动位置。切回窗口时恢复此前的大小、位置和最大化状态。

在齿轮菜单的「设置 → 语言」选择中文或 English。应用会重新打开并记住选择。

## 管理壁纸

- 在「分类目录」逐层选择作品、角色、工坊作者、类型、景色或其他维度。只有一张的分类直接显示壁纸。
- 右键壁纸，选「查看标签」查看来源。选「编辑标签…」可按名称或别名搜索、移除和新建标签。手动修改会在自动重新分类后保留。
- 在「批量操作」中多选壁纸，再点「取消订阅…」。确认后，Steam 会处理这些订阅和下载。
- 在「壁纸集」中用文件夹整理壁纸，也可以加入已有分类。右键分类文件夹，或多选文件夹、壁纸和壁纸集，再点「加入播放列表」。
- 在「播放列表 → Wallpaper Engine 播放列表」中读取已有列表、改名、调整顺序和移除条目。从托盘退出 Wallpaper Engine 后可保存本机列表，Steam 云列表可另存为本机副本。

可在「规则与数据」中导出元数据，使用自选 AI 或脚本分类，再导入 JSON。详见[壁纸分类](docs/library-classification.md)和 [AI 分类指南](docs/AI-Classification.md)。

## Overview

WallArchivist is a Windows companion app for Wallpaper Engine. Browse your Workshop library by work, character, creator, type, or tag. Add tags, choose folder covers, and manage subscriptions and playlists in the gallery.

Open the full window or switch to the sidebar from the tray menu. Both views share your library and settings.

Select Chinese or English under **Settings → Language**. WallArchivist reopens and saves the selection.

To classify wallpapers with an external tool, export metadata from **规则与数据** (Rules and Data). Review the updated rules before you import them. [AI classification guide](docs/AI-Classification.md)

## 从源码构建

在 Windows 上安装 .NET 10 SDK 和 Windows SDK。然后在仓库根目录运行下面的命令。

```powershell
dotnet run --project tests/WallpaperDock.ClassificationChecks -c Release
dotnet publish WallpaperDockWinUI/WallpaperDockWinUI.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishProfile= -p:WindowsAppSDKSelfContained=true -p:DebugType=none -p:DebugSymbols=false -o publish/win-x64
```

## 许可

WallArchivist 基于 SpacervalLam 的 WallpaperDock，保留原作者版权声明及 MIT 许可。Wallpaper Engine 和 Steam 是独立产品。参见 [LICENSE](LICENSE) 和 [WallpaperDock 上游仓库](https://github.com/SpacervalLam/wallpaperdock)。
