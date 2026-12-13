<div align="center">

[![WallArchivist · Wallpaper Engine 壁纸管理器，点击封面在 B 站观看演示](docs/screenshots/bilibili-BV1K8C1zaEb5.jpg)](https://www.bilibili.com/video/BV1K8C1zaEb5/)

**[下载 Windows x64 便携版](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)　·　[夸克镜像](https://pan.quark.cn/s/12e0425b6c56)**<br>[▶ B 站演示](https://www.bilibili.com/video/BV1K8C1zaEb5/)　·　[使用指南](docs/User-Guide.md)　·　[English](docs/README.en.md)

</div>

# WallArchivist

有的壁纸，想换的时候死活记不起名字。有的倒是记得，一搜，**26 张都叫这个名字。**

不过，真的有神人能在 Wallpaper Engine 里下 **2,267 张壁纸**吗？咦？是我？

于是我做了 **WallArchivist**，一个免费开源的 Wallpaper Engine 壁纸管理器。记得角色名，就按角色找。手里只有推荐视频的截图，也能拿去搜创意工坊。

**第一次用**　在 Steam 装好 Wallpaper Engine，下载文件名以 `-win-x64.zip` 结尾的便携包。完整解压后运行 `WallArchivist.exe`，点侧栏右上角的窗口按钮就能展开。[升级与迁移](docs/User-Guide.md#安装或升级) · [更新记录](CHANGELOG.md)

## [▶ 00:12](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=12)　我只记得她叫佩丽卡

下图第二个文件夹的封面在工坊里叫 [《终末地（冬至）》](https://steamcommunity.com/sharedfiles/filedetails/?id=3388636604)。打开 **分类目录 → 明日方舟：终末地 → 佩丽卡**，就能从这部作品的 28 张壁纸里挑出她的 7 张。

![v0.7.0 实机，明日方舟：终末地按角色分组，佩丽卡文件夹里有 7 张壁纸](docs/screenshots/v07-folders.jpg)

这些目录按标签生成。换个分法也行，比如先选“夜景”，再按作品找《鸣潮》。一张壁纸能出现在好几个目录里，不用在硬盘上多存几份。

## [▶ 00:20](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=20)　今晚就让这 5 张轮播

在我这儿，勾选大众级后，《战双帕弥什》有 123 张，其中 10 张是丽芙。只看视频，再把体积限制在 16 MB 以下，就剩 5 张。

按 `Ctrl+F`，把这行粘进搜索框就能试。结果取决于你自己的订阅和标签。

```text
作品:战双帕弥什 角色:丽芙 类型:视频 大小:<16m
```

![v0.7.0 实录，依次筛出 123 张战双壁纸、10 张丽芙、5 张小体积视频，右键打开临时轮播](docs/screenshots/v07-filter.webp)

右键顶栏的 **随机按钮**，选 **将当前筛选播成临时轮播**，原来的播放列表不动。想留到明天，用 **保存的视图** 记住搜索词、目录、分级和排序。

## [▶ 00:34](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=34)　那 26 张，真的叫同一个名字

打开 **批量改名与前缀 → 智能按层级**，把角色名放在标题前面。现在一眼就能分出丽芙、比安卡和露西亚。进了角色文件夹，重复的前缀又会自动收起来。

![v0.7.0 实机，同名搜索返回 26 张壁纸，每张卡片的标题前都有对应的角色名](docs/screenshots/v07-prefixes.jpg)

只改本地显示名，工坊原标题和文件名都保留。

## [▶ 01:04](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=64)　收藏了推荐视频，没存链接

打开 **创意工坊 → 搜索与订阅 → 从截图找壁纸**，按 `Ctrl+V` 粘贴带封面和标题的截图。一张图里有好几张壁纸也行。

WallArchivist 在本机拆分卡片，用 Windows OCR 读标题和工坊 ID。核对搜词后点 **批量搜索**，它才会联网查 Steam，逐张比对封面。原截图留在本机。

![v0.7.0 实机，左边是截图里的莫宁，右边的 91 MB 版本显示已入库，115 MB 版本超过上限](docs/screenshots/v07-cover-match.jpg)

同一张[拉小提琴的莫宁](https://steamcommunity.com/sharedfiles/filedetails/?id=3782183942)，搜到了两个版本。上限设为 100 MB，115 MB 的标红了。再一看，**91 MB 的那张我早就下过了。**

<details>
<summary>展开看完整的工坊搜索窗口、批量订阅和未匹配结果</summary>

![v0.7.0 从截图找壁纸，完整窗口显示类型、体积上限、分级、封面比对和待核对提示](docs/screenshots/v07-screenshot-search.jpg)

- 能放大对照，也能按壁纸类型、分级和体积筛选。勾选后点**订阅并下载所选**，同一工坊 ID 会合并，已经订阅或入库的会跳过。
- 没找到的卡片可以导出带编号的拼图和搜词清单，再自己改词或交给看图 AI。
- 手头有链接时，切到**批量链接 / 合集订阅**，直接粘贴工坊链接、合集、ID 或整段聊天记录。只有名字也能逐行搜索。

</details>

## [▶ 01:20](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=80)　两千多张，要自己一张张分吗？

《冬至》能搜到佩丽卡，是因为已经有人替它标好了角色。**不用接 AI 也能直接用社区分类库。** [v0.7.0 随包版本](community/manifest.json) 收录了这些分类。

| 作品 | 角色 | 景色主题 | 已归类的工坊 ID |
| :--: | :--: | :--: | :--: |
| **178** | **980** | **21** | **1,638** |

在 **规则与数据 → 检查更新社区分类库** 获取新分类。手动标签优先，其次是个人规则，最后才是社区库。别人更新了，你改过的标签还在。

- **补自己的库**　少量漏标，右键壁纸编辑标签。想批量整理，可以[导出拼图交给自己的 AI](docs/AI-Classification-Tutorial.md)，预览差异后增量导入。[AI 执行说明](docs/AI-Classification.md)
- **把分类分享给大家**　在 **规则与数据 → 分享与贡献** 导出社区分类贡献包，检查工坊 ID、分级、昵称和备注。可以[提交分类 Issue](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml)、发到 [wallarchivist@163.com](mailto:wallarchivist@163.com)，或按[共建指南](docs/Community-Classification.md) 提交 PR。请别上传整个个人资料库。

## 外观、分类与资料库

<details>
<summary><strong>外观与性能</strong>　跟随桌面、液态玻璃、单独取景和低占用模式</summary>

[▶ 00:44 看外观演示](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=44) · [外观设置指南](docs/User-Guide.md#换应用外观)

便携包自带 .NET 10 和 Windows App SDK 运行时。[Windows 版本兼容性](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)

默认以侧栏启动，收起后把鼠标移到屏幕右侧就能唤回。想直接打开大窗口，可以用 `WallArchivist.exe --windowed`。在 **设置 → 语言** 切换简体中文和 English。

点右上角调色板，可以选九种内置主题，也可以在图库里右键**用作应用主题**。视频能选帧，横幅和左栏可以各取一块画面。点左上角头像能换应用图标。

- **跟随桌面**默认开启，需要 Wallpaper Engine 的**覆盖壁纸图像**提供静态图。切换壁纸后，横幅、左栏和颜色会一起更新。
- **液态玻璃**默认只折射应用横幅。实时折射默认关闭，打开后会在本机采集屏幕，不保存或上传画面。录屏时看不到窗口，可以关掉实时折射。
- **低占用模式**保留配色，停用背景图、材质、实时采集和封面轮播。

</details>

<details>
<summary><strong>分类与搜索</strong>　九种分组方式、组合排序和快捷键</summary>

同一路径里，每种分组方式可以用一次。点上方路径返回任意一层，点**全部壁纸**平铺当前目录和子目录。右键作品、角色或景色文件夹可以改名或合并。

| 分组 | 标签从哪来 |
| --- | --- |
| 作品 | 游戏、动画或系列名，支持多语言别名和工坊 ID 指定 |
| 角色 | 所属作品中的人物，重名时可要求先匹配作品 |
| 工坊作者 | Steam 上传者，可从**规则与数据**补全 |
| 壁纸类型 | 项目文件标注的场景、视频、网页、应用、预设或图片 |
| 景色主题 | 夜景、雪景、海岸等画面标签 |
| 工坊原标签 | 工坊和本机项目记录的原始标签 |
| 原有喜好 | 本地收藏、手动分组和 Wallpaper Engine 的收藏、喜欢与不喜欢 |
| 标题关键词 | 标题或显示名的高频词，也能在本层输入低频词 |
| 自定义标签 | 自己加的标签，例如“双屏”或“低亮度” |

**排序**支持 11 种条件，最多叠加三级。按体积、日期或工坊热度排时，卡片右上角会显示对应的值。

| 操作 | 快捷键或搜词 |
| --- | --- |
| 聚焦搜索框，支持工坊链接和 ID | `Ctrl+F` 或 `Ctrl+K` |
| 只看大众级夜景视频 | `分级:G 景色:夜景 类型:视频` |
| 查缺少作品标签的壁纸 | `is:unclassified` |
| 从当前结果里随机换一张 | `Ctrl+Shift+R` |
| 返回上级 | `Alt+↑` 或 `Backspace` |
| 撤销标签、分组、分级标记或隐藏操作 | `Ctrl+Z`，不包括 Steam 退订 |

[进阶检索语法](docs/library-classification.md#进阶检索语法) · [分类与标签说明](docs/library-classification.md)

</details>

<details>
<summary><strong>整理与分享</strong>　相似壁纸、健康巡检、播放列表、分享包和备份</summary>

- **相似壁纸对比**会把疑似重复的预览图并排显示，可以比较体积、裁切和收藏状态，再决定是否退订。**壁纸库健康巡检**能找出损坏的目录、缺失的预览图、孤立配置和占空间最多的壁纸。
- **壁纸集**只保存引用。多选壁纸或整个文件夹，可以加入 WallArchivist 或 Wallpaper Engine 的本机播放列表。写入后者前按提示从托盘退出 Wallpaper Engine，云同步列表可以另存本机副本。
- **壁纸分享包**适合发给朋友，带上工坊 ID、分类和可选的目录结构。对方选好分级和作品后，由 Steam 下载缺少的壁纸。给社区投稿请用另一项**社区分类贡献包**。
- **检查新订阅 → 待确认标签**可以核对新壁纸。已经导入的 AI 分类按工坊 ID 留存，重新订阅时能补回缺失标签。
- **规则与数据 → 备份与还原**可以导出配置或回滚历史快照。迁移主题图片和自定义图标时，请备份整个资料库。默认目录在 `%LOCALAPPDATA%\WallArchivist`，可用 `--profile "目录"` 指定。

</details>

**人的贪欲永无止境，所以，下个痛快。**

想加什么功能，来[提个 Issue](https://github.com/cloverprof/wallpaper-collection-manager/issues) 吧。如果你自己搓好了新功能，或者修了个 Bug，务必[发个 PR](https://github.com/cloverprof/wallpaper-collection-manager/pulls)，让我也能耍上。

## 从源码构建

<details>
<summary>Windows 构建、分类回归和社区包校验</summary>

安装 .NET 10 SDK、Windows SDK 和 Python。需要实时桌面折射时，先按 [WallGlass 构建说明](native/WallGlass/README.md) 运行 `./native/WallGlass/Build.ps1`。跳过可选模块也可以使用系统材质和横幅折射。

```powershell
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community
python -m unittest discover -s tests -p "test_*.py"
dotnet publish WallArchivist/WallArchivist.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishProfile= -p:WindowsAppSDKSelfContained=true -p:DebugType=none -p:DebugSymbols=false -o publish/win-x64
```

</details>

## 关于和许可

WallArchivist 是用 AI 辅助开发的独立第三方项目，基于 SpacervalLam 的 [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock)，保留原版权声明和 [MIT 许可](LICENSE)。实时折射使用 RustyFiles 的 [rf-glass](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass)，详见 [WallGlass 声明](native/WallGlass/NOTICES.txt) 和[素材与第三方声明](docs/Attribution.md)。

封面来自[项目宣传片](https://www.bilibili.com/video/BV1K8C1zaEb5/)，正文为 v0.7.0 实机画面。视频部分操作用了动画演示。感谢各位壁纸作者！Steam、Wallpaper Engine 和工坊作品的权利归各自权利人。
