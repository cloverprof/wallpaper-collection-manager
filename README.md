<div align="center">

<img src="WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />

# WallArchivist

**面向 Windows 的开源 Wallpaper Engine 壁纸库管理、视觉检索、参数配置与高清导出工作台**

[![Latest Release](https://img.shields.io/github/v/release/cloverprof/wallpaper-collection-manager?display_name=tag&label=Release&color=2563eb)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-16a34a.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0284c7.svg)](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
[![Stack](https://img.shields.io/badge/.NET%2010%20%7C%20WinUI%203-512bd4.svg)](WallArchivist/WallArchivist.csproj)
[![Offline & Local](https://img.shields.io/badge/Privacy-Offline%20%26%20Open%20Source-475569.svg)](docs/Attribution.md)

[下载最新版本 (GitHub)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [夸克网盘镜像](https://pan.quark.cn/s/12e0425b6c56) · [使用指南](docs/User-Guide.md) · [更新日志](CHANGELOG.md) · [English](docs/README.en.md) · [功能演示视频 (Bilibili)](https://www.bilibili.com/video/BV1K8C1zaEb5/)

<br />

![WallArchivist v1.0.0 主界面：全高侧栏背景、静谧尾标导航、液态玻璃质感与分类目录](docs/media/v08-main-gallery.png)

</div>

---

## 简介

当 Steam 创意工坊里的 Wallpaper Engine 订阅增长到数百乃至数千张时，仅靠标题搜索和平铺列表很难再高效管理。**WallArchivist** 是一款完全本地运行、免费开源的 Windows 桌面管理工具，在不移动或改动任何原始工坊文件的前提下，为大型壁纸库提供结构化分类、42 维离线视觉检索、B 站与截图找图、原生 WE 参数工作台、全类型高清合成导出及三层个人数据备份。

---

## 快速下载与安装

> **运行前提**：Windows 10 (1809+) 或 Windows 11 x64，并已通过 Steam 安装 Wallpaper Engine。发布包已自包含 `.NET 10` 与 `Windows App SDK 1.8` 运行时，无需额外配置环境。

| 分发形式 | 文件名 | 适用场景与特点 |
| --- | --- | --- |
| **标准安装版（推荐）** | `WallArchivist-Setup-<版本>-win-x64.exe` | 基于 Inno Setup 6 构建，默认安装至当前用户目录（`%LOCALAPPDATA%\Programs\WallArchivist`），**无需 UAC 管理员权限**；自动创建快捷方式，覆盖升级或卸载均不删除个人资料库。 |
| **便携免安装版** | `WallArchivist-<版本>-win-x64.zip` | 完整解压至任意可写目录后运行 `WallArchivist.exe` 即可使用；支持 `--windowed` 直接以主窗口启动，以及 `--profile "目录"` 指定独立资料库位置。 |

- **GitHub Releases（官方主站）**：[下载最新版本](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
- **夸克网盘（国内高速镜像，无需提取码）**：[https://pan.quark.cn/s/12e0425b6c56](https://pan.quark.cn/s/12e0425b6c56)
- **应用内无损在线更新**：应用内置版本检测器，自动识别安装版与便携版，下载前校验 `.sha256` 摘要并保留 `%LOCALAPPDATA%\WallArchivist` 中的全部个人标签、统计与主题设置。

首次启动默认以屏幕侧栏运行（鼠标移至屏幕右缘可随时唤回，点击右上角按钮可展开为标准窗口）。在 **设置 → 语言** 中可随时切换简体中文与 English。

---

## 为什么选择 WallArchivist

| 能力维度 | 原生 Wallpaper Engine | WallArchivist |
| --- | --- | --- |
| **壁纸库组织与检索** | 依赖原始工坊标题与手动文件夹，同名壁纸难以区分 | 9 种动态分组维度逐层叠加、内置社区分类库（1,638 条已归类 ID）、智能层级前缀与结构化查询语法 |
| **视觉色调与氛围筛选** | 无离线视觉特征维度 | 内置轻量 TinyCLIP 离线分析，支持 `色调:` / `明暗:` / `繁简:` / `氛围:` / `场面:` 共 42 个视觉维度与视图保存 |
| **屏幕构图与滤镜调校** | 逐张手动拖动数字滑块，缺乏比例预览与批量复用 | 交互式 16:10 / 多比例显示器取景画布（磁吸对齐、避让任务栏、人脸居中）、25 款中英注释 LUT 与按比例/筛选范围的模块化批量预设 |
| **外部发现与批量订阅** | 需手工复制链接逐条打开 Steam 订阅 | 支持 B 站稍后再看 / 收藏夹扫码或 JSON 导入（4 级匹配 + 非工坊链接识别），以及 `Ctrl+V` 截图离线 OCR 与封面比对批量订阅 |
| **高清静态导出与解包** | 无内置高清合成导出，解包场景资源需第三方 RePKG CLI | 支持 Image / Video / Scene / Web 四类壁纸最高 4K/自定义分辨率导出，内置零外部依赖的纯 C# PKG/TEX 解包器 |
| **使用统计与跨机迁移** | 缺乏精细时长统计与个人数据增量同步方案 | 双时钟统计（屏幕亮屏有效时长 + 日历跨度，按工坊 ID 持久化）与三层防丢备份（本地滚动快照 + 校验归档 + 云盘镜像） |
| **内存占用与隐私** | — | 常驻内存约 190–220 MB（低占用模式进一步压缩缓存）；ONNX 模型空闲 18 秒后自动释放（静置 0 MB）；全部数据 100% 留存本机 |

---

## 核心功能详解

### 1. 智能分类、社区分类库与 42 维离线视觉检索

- **分层分类体系与社区分类库**：支持按**作品、角色、工坊作者、壁纸类型、景色主题、工坊原标签、原有喜好、标题关键词、自定义标签** 9 种维度任意组合逐层下钻，同一张壁纸可同时出现在多个逻辑目录而不占用额外磁盘空间。随包内置 [社区分类库](community/manifest.json)，无需配置任何 AI 即可开箱使用：

  | 作品 | 角色 | 景色主题 | 已归类工坊 ID |
  | :---: | :---: | :---: | :---: |
  | **178** | **980** | **21** | **1,638** |

  标签遵循严格的优先级覆盖：**手动编辑 > 个人规则 > 社区分类库**，在线更新社区库不会覆盖个人修改。针对未归类壁纸，支持导出编号拼图交由自有视觉模型识别，并在差异预览后增量合入（详见 [AI 分类上手教程](docs/AI-Classification-Tutorial.md)）。
- **42 维离线视觉氛围分类**：借助随包提供的量化版 TinyCLIP-ViT-8M 模型与像素统计引擎，在本地完成 5 大视觉维度的自动标注与检索：
  - **色调（10 类）**：`色调:蓝调`、青蓝、红调、粉调、暖橙、金黄、绿调、紫调、黑白、素白
  - **明暗（3 类）**：`明暗:深色`、均衡、明亮
  - **繁简（3 类）**：`繁简:极简`、适中、华丽
  - **氛围（12 类）**：`氛围:忧郁静谧`、治愈温暖、暗黑压抑、梦幻唯美、热血张力、赛博迷幻、清爽通透、神秘奇幻、浪漫温柔、孤独空灵、复古怀旧、元气俏皮
  - **场面与画风（14 类）**：`场面:宏大史诗`、人物特写、双人群像、厚涂华丽、日系清新、科幻机甲、古风水墨、奇幻异界、写实摄影、极简抽象、像素复古、暗黑哥特、都市街景、自然生态
- **结构化检索、保存的视图与层级前缀**：支持 11 种条件最多三级组合排序、可置顶侧栏的**保存的视图**（`Ctrl+1..9` 一键切换）、**智能按层级显示名前缀**（全库自动补全角色名，进入角色目录后自动隐藏重复前缀，不改动原始工坊标题与文件），以及 20 步 `Ctrl+Z` 撤销栈。

![滚动自动折叠 48px 吸顶顶栏与活跃筛选胶囊，释放完整浏览视口](docs/media/v08-header-collapsed.png)

<details>
<summary>展开查看常用检索语法与快捷键一览</summary>

| 检索示例 / 快捷键 | 说明 |
| --- | --- |
| `Ctrl+F` / `Ctrl+K` | 聚焦搜索框，支持直贴工坊 URL/ID、点击 `?` 插入语法条件 |
| `作品:战双帕弥什 角色:丽芙 类型:视频 大小:<16m` | 组合作品、角色、类型与体积上限（亦支持英文字段 `work:` / `char:` / `type:` / `size:`） |
| `色调:蓝调 明暗:深色 氛围:忧郁静谧 -r18` | 组合 42 维视觉特征与 `-` 排除条件（英文前缀 `tone:` / `brightness:` / `complexity:` / `mood:` / `style:`） |
| `is:unclassified` / `is:fav` | 快速筛出未归类作品或已收藏壁纸 |
| `Ctrl+Shift+R` | 从当前筛选结果中无重复随机切换壁纸；右键随机按钮可启动纯内存临时轮播 |
| `Alt+↑` / `Backspace` / `Alt+←` `Alt+→` | 返回上级目录与目录历史前进/后退 |
| `Ctrl+Z` / `F1` (`Ctrl+/`) / `Esc` | 撤销最近标签/分组/R-18/隐藏编辑；查看快捷键一览；逐层退出当前浮层或模式 |

更多规则见 [分类与进阶检索语法](docs/library-classification.md#进阶检索语法)。

</details>

---

### 2. B 站稍后再看 / 收藏夹导入与截图批量找壁纸

- **B 站壁纸推荐批量导入（双模式）**：
  - **官方扫码登录**：使用纯 C# 生成登录二维码，直接读取个人「稍后再看」与指定「收藏夹」；登录凭据通过 Windows DPAPI（`CurrentUser` 作用域）加密保存于本机，不留存明文 Cookie。
  - **外部 JSON / AI 桥接导入**：不登录账号亦可导入结构化视频清单或借助外部 AI 补全候选线索。
  - **四级精准匹配引擎**：依次执行 `Tier 1 工坊 ID 直提` → `Tier 2 清洗标题检索` → `Tier 3 作品/角色别名召回` → `Tier 4 封面视觉与 OCR 复核`，并在匹配阶段自动识别仅留网盘链接（夸克/百度/123/阿里/蓝奏等）而非真实创意工坊的假分享视频。
  - **可控清理与历史留痕**：支持多选壁纸类型与体积上限（50–500 MB、自定义或无限制），仅在用户确认订阅后才按勾选移除已处理的稍后再看或收藏夹条目，并持久化记录清理历史。
- **从截图批量找壁纸与链接订阅**：
  - 在 **创意工坊 → 搜索与订阅 → 从截图找壁纸** 中按 `Ctrl+V` 粘贴单张或多图壁纸推荐截图。应用在本地离线拆分卡片并调用 Windows OCR 读取标题与工坊 ID，核对后再联网查询 Steam 进行封面视觉打分，原始截图不离开本机。
  - 全程支持 GIF 动态封面预播、已入库/已订阅自动去重标记、超限体积标红排除，以及将未匹配卡片一键导出为带编号的高清拼图与搜词清单。亦提供**批量链接 / 合集订阅**模式，直接粘贴工坊链接、合集或整段聊天记录批量解析。

![从截图找壁纸：完整窗口与筛选、封面比对界面](docs/screenshots/v07-screenshot-search.jpg)

![同题不同版本封面比对与体积上限、已入库检测](docs/screenshots/v07-cover-match.jpg)

---

### 3. 原生 Wallpaper Engine 参数配置工作台

- **双形态工作区**：支持**悬浮自动折叠浮窗**（贴近桌面实时微调）与**侧栏停靠模式**，无需离开 WallArchivist 即可调整壁纸播放、音量、位置、缩放与色彩属性。
- **交互式多比例显示器取景画布**：准确映射 16:10、16:9、带鱼屏及多显示器工作区几何尺寸，提供**磁吸参考线**、**任务栏自动避让**及基于本地 ONNX 人脸检测的**一键人脸居中对齐**。
- **25 款完整注释 LUT 与自定义滤镜配方**：内置 Wallpaper Engine 全部 25 款 LUT 滤镜的中英双语名称、色系分类与效果说明；提供自定义滤镜工作室（亮度、对比度、饱和度、色相偏移、直觉化暗部影调 `ShadowMood` 曲线、基底 LUT 与混合强度），配方支持持久化保存及 JSON/Base64 分享。
- **按范围隔离的模块化批量预设**：可将构图、色彩或音频参数组合成模块化预设，按**当前筛选结果**或**壁纸宽高比分类**批量应用，仅向 Wallpaper Engine `config.json` 安全写入差异覆盖项。

![Wallpaper Engine 参数配置工作台 V2：真实比例显示器取景画布、五项智能适配与滤镜调校](docs/media/v08-config-studio.png)

---

### 4. 全类型高清合成导出与内置纯 C# PKG/TEX 解包器

- **全类型高清壁纸导出**：支持 **Image（图片）**、**Video（视频）**、**Scene（场景）**、**Web（网页）** 四种 Wallpaper Engine 壁纸，输出原始分辨率、`1080p`、`1440p`、`4K` 或最高 `16384 px` 自定义尺寸（PNG / JPEG / WebP）：
  - **视频壁纸**：结合 `ffmpeg` 快速定位与 Windows `MediaComposition` 备用通道，提供胶片帧条预览选帧。
  - **场景壁纸**：拉起独立隔离的 Wallpaper Engine 渲染窗口并通过 `PrintWindow` 捕获完整特效合成画面，绝不改动当前桌面壁纸或 WE `config.json`。
  - **网页壁纸**：本地入口解析并通过 WebView2 直接渲染最高 4K 静态帧。
- **内置纯 C# 离线 PKG/TEX 资源解包器**：零外部 `RePKG.exe` 依赖，支持流式解析与按类筛选提取 Wallpaper Engine `.pkg`/`.mpkg`（`PKGV0001`–`PKGV0022`）与 `.tex`（`TEXV`/`TEXI`/`TEXB` v1–v4，涵盖 `DXT1`/`DXT3`/`DXT5`、`RGBA8888`/`RG88`/`R8`、LZ4 压缩块及内嵌 BMP/JPEG/PNG/GIF/WebP/MP4 容器），具备严格边界检查与路径穿越防护，不在内存中加载整包副本。

![高清合成导出与内置纯 C# PKG/TEX 素材解包器：按类筛选、4K 贴图实时预览与一键转 PNG](docs/media/v08-tools-export-or-stats.png)

---

### 5. 视觉定制、智能取景与交互打磨

- **九套内置主题与跟随桌面即时同步**：支持九套内置主题及任意壁纸右键「用作应用主题」；开启**跟随桌面壁纸**（配合 WE「覆盖壁纸图像」）后，横幅、全高侧栏背景与配色自动随当前壁纸同步更新，并支持**单壁纸持久化主题覆盖**与可管理上限的 LRU 主题缓存（默认 250 MB）。
- **大尺寸交互式框选裁剪与全高侧栏**：顶部横幅与全高左侧栏（带自适应可读性遮罩）支持大画布自由框选拖拽、滚轮缩放与独立取景；同时支持自定义导入与裁切应用图标。
- **内置离线 ONNX 智能人脸取景**：集成轻量二次元人脸模型（`anime_face_v1.4_n.onnx`）与写实人脸关键点模型（`yunet_2023mar.onnx`），自动避免横幅与侧栏裁切人物头部，模型按需加载并于空闲 18 秒后自动释放。
- **窗口材质、流畅动效与可选程序化音效**：
  - 提供纯色、云母、亚克力、柔焦模糊与液态玻璃 5 种窗口材质；x64 包附带可选原生实时桌面折射模块（`wall_glass.dll`，默认关闭，开启后仅在本地 GPU 采样渲染，不保存或上传画面）。
  - 配备带防抖滞回的**滚动自动折叠吸顶顶栏**与**双缓冲零闪烁文件夹封面淡入淡出**。
  - 可选**程序化 UI 交互音效**（内置 5 套合成音效包：柔光玻璃、轻触按键、水滴、柔木、低音合成器，及自定义 WAV 目录），基于共享模式 Win32 `waveOut` 引擎，空闲 12 秒或关闭时自动释放全部音频句柄。

![大画布交互式主题裁剪窗口：原图框选与侧栏/顶栏真实比例实时预览](docs/media/v08-visual-cropper.png)

---

### 6. 随机选图卡组、双时钟使用统计与三层数据保险箱

- **随机选图卡组（Random Pick Deck）**：支持多维度自定义抽选池（按作品、角色、标签、42 维视觉色调与氛围组合）、3 / 6 / 9 / 12 张发牌数量、**锁定（Pin）与重摇**、**未播优先加权**以及**两两 1v1 快速 PK**，配合顶栏 `Ctrl+Shift+R` 与纯内存临时轮播。
- **双时钟使用统计仪表盘**：独立记录每张壁纸的**屏幕亮屏有效时长**（感知显示器息屏/变暗状态）与**日历停留跨度**，按 Steam 工坊 ID 持久化键名（迁移或重装 Steam 库不丢失统计），支持按综合热度、有效时长、停留跨度与切换次数多维排行。
- **三层个人数据防丢保险箱与跨机迁移**：
  - **第一层（本地滚动自动备份）**：在 `%LOCALAPPDATA%\WallArchivist\AutoBackup\` 自动维护最新备份与近 7 天每日快照。
  - **第二层（单文件校验归档）**：一键导出 `.wallarchivist-backup.zip`（含清单与逐文件 SHA-256 校验，排除大体积缓存），跨机导入时具备 ZipSlip 防护、导入前自动生成回滚快照，并支持语义级**合并**或**覆盖**两种模式。
  - **第三层（外部云盘镜像）**：可指定任意本机同步目录（OneDrive / 夸克 / 坚果云 / iCloud Drive）自动镜像备份。
- **日常库维护套件**：包含高召回率**相似壁纸并排对比**（亮度 Z-NCC + 空间色度 + 多尺度裁切检测、集合/播放列表引用提醒与持久化忽略）、**壁纸库健康巡检器**（只读定位损坏目录、缺失预览、孤立配置与大体积 Top 20）、**壁纸集与多屏播放列表**，以及面向好友的**壁纸分享包**与面向社区的**分类贡献包**。

![随机选图卡组：多维自定义抽选池、卡片锁定重摇与未用优先加权](docs/media/v08-random-deck.png)

---

## 工程与隐私保障

- **默认完全离线**：浏览、分类、42 维视觉分析、人脸取景、截图拆卡/OCR 与 PKG/TEX 解包全部在本机完成；仅在用户主动触发检查更新、查询 Steam 创意工坊或扫码登录 B 站时发起对应网络请求。
- **凭据安全存储**：B 站会话凭据通过 Windows DPAPI（`CurrentUser` 作用域）加密落盘，绝不以明文形式存储或写入任何备份包与诊断日志。
- **安全写入与零破坏保证**：修改个人规则、标签与 WE `config.json` 均采用原子写入并保留 `.previous` 变更前快照；常规浏览与整理绝不移动或删除原始工坊媒体文件。
- **轻量内存与按需回收**：日常运行内存约 190–220 MB；ONNX 推理会话空闲 18 秒后自动卸载，音效句柄空闲 12 秒后自动释放；最小化或隐藏至托盘时自动回收原生位图与压缩大对象堆，低占用模式将缩略图缓存上限由 128 降至 36。
- **脱敏诊断导出**：内置诊断报告导出工具自动脱敏本机用户名与用户目录路径，便于安全提交 Issue 排查问题。
- **严格构建质量**：Release 配置零警告编译，配套完整的 C# 核心回归测试、社区包校验与 Python 单元测试。

---

## 从源码构建与验证

构建环境需要 **Windows 10/11 x64**、**.NET 10 SDK**、**Windows SDK** 与 **Python 3**（可选：构建标准安装程序需 **Inno Setup 6**；构建实时桌面折射需 **Rust 工具链**）。

### 1. 运行自动化测试与社区包校验

```powershell
# 运行 C# 核心分类、视觉检索、导出解包与文档示例回归测试
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release

# 校验社区分类库结构、工坊 ID 与清单摘要
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community

# 运行 Python 脚本单元测试
python -m unittest discover -s tests -p "test_*.py"
```

### 2. （可选）编译原生桌面折射模块 `wall_glass.dll`

跳过此步骤不影响主程序构建，仍可正常使用云母、亚克力、柔焦模糊与横幅液态玻璃：

```powershell
# 详见 native/WallGlass/README.md
./native/WallGlass/Build.ps1
```

### 3. 构建发布包与标准安装程序

```powershell
# 一键编译自包含 Release x64、生成标准安装程序 WallArchivist-Setup-*-win-x64.exe 及便携 ZIP
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -BuildPortableZip

# 或仅手动发布便携目录
dotnet publish WallArchivist/WallArchivist.csproj -c Release -r win-x64 --self-contained true `
  -p:Platform=x64 -p:PublishProfile= -p:WindowsAppSDKSelfContained=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish/win-x64
```

---

## 文档与参与贡献

- **文档导航**：[使用指南](docs/User-Guide.md) · [分类与检索语法](docs/library-classification.md) · [AI 辅助补标签教程](docs/AI-Classification-Tutorial.md) · [AI 执行协议](docs/AI-Classification.md) · [社区分类共建指南](docs/Community-Classification.md) · [更新日志](CHANGELOG.md)
- **反馈与代码贡献**：欢迎提交 [GitHub Issue](https://github.com/cloverprof/wallpaper-collection-manager/issues) 反馈缺陷或功能建议，或直接发起 [Pull Request](https://github.com/cloverprof/wallpaper-collection-manager/pulls)。
- **贡献社区分类标签**：在应用内通过 **规则与数据 → 分享与贡献 → 导出社区分类贡献包** 生成仅含工坊 ID 与标签的精简包，经由 [分类投稿 Issue](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml)、邮件 [wallarchivist@163.com](mailto:wallarchivist@163.com) 或 PR 提交（请勿上传整个个人资料库）。

---

## 致谢与第三方开源许可

WallArchivist 以 [MIT 协议](LICENSE)开源，基于 SpacervalLam 的 [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock) 持续演进。衷心感谢以下开源项目、模型作者与社区贡献者（完整版本号、SHA-256 校验值、19 个 Rust 依赖及内置视觉素材归属详见 **[docs/Attribution.md](docs/Attribution.md)**）：

| 项目 / 组件 | 作用说明 | 许可协议 |
| --- | --- | --- |
| [SpacervalLam/wallpaperdock](https://github.com/SpacervalLam/wallpaperdock) | 原始上游基础项目 | MIT |
| [gelenmedya/rustyfiles (`rf-glass`)](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass) | 可选原生实时桌面折射模块 `wall_glass.dll`（详见 [WallGlass 声明](native/WallGlass/NOTICES.txt)） | MIT |
| [deepghs/anime_face_detection](https://huggingface.co/deepghs/anime_face_detection) | 内置离线二次元人脸取景模型（`anime_face_v1.4_n.onnx`） | MIT |
| [opencv/face_detection_yunet](https://huggingface.co/opencv/face_detection_yunet) | 内置离线写实人像与眼部关键点模型（`yunet_2023mar.onnx`） | MIT |
| [wkcn/TinyCLIP](https://github.com/wkcn/TinyCLIP) / [onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX](https://huggingface.co/onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX) | 内置离线视觉特征提取模型（`tinyclip_vit8m_uint8.onnx`）及景色/氛围预计算文本向量库 | MIT |
| [notscuffed/repkg](https://github.com/notscuffed/repkg) & [masterLazy/RePKG.Neo](https://github.com/masterLazy/RePKG.Neo) | Wallpaper Engine `.pkg`/`.mpkg` 与 `.tex` 二进制格式规范参考（本项目采用独立纯 C# 实现） | MIT |
| [Microsoft.ML.OnnxRuntime](https://github.com/microsoft/onnxruntime) | CPU 离线推理运行时 | MIT |
| [.NET 10](https://github.com/dotnet/runtime) & [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) | 应用运行时与原生 Windows 桌面 UI 框架 | MIT / Microsoft License |
| [Microsoft.Web.WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) | 网页壁纸高清渲染导出与 WinUI 传递依赖 | Microsoft WebView2 SDK License |
| [Inno Setup 6](https://github.com/jrsoftware/issrc) | Windows 标准安装程序打包工具 | Inno Setup License |

感谢为社区分类库添砖加瓦的每一位贡献者，以及所有创作精彩作品的 Wallpaper Engine 创意工坊作者。内置主题画面与头像的版权归属说明请参阅 [docs/Attribution.md](docs/Attribution.md)。Steam、Wallpaper Engine 及创意工坊内容的所有权利均归各自权利人所有。
