<div align="center">

<img src="WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />

# WallArchivist

**面向 Windows 的开源 Wallpaper Engine 壁纸库管理、离线视觉检索、桌面滤镜工作台与高清导出工具**

[![Latest Release](https://img.shields.io/github/v/release/cloverprof/wallpaper-collection-manager?display_name=tag&label=Release&color=2563eb)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-16a34a.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0284c7.svg)](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
[![Stack](https://img.shields.io/badge/.NET%2010%20%7C%20WinUI%203-512bd4.svg)](WallArchivist/WallArchivist.csproj)
[![Offline & Local](https://img.shields.io/badge/Privacy-Local%20%26%20Offline-475569.svg)](docs/Attribution.md)

[下载最新版本 (GitHub)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [夸克网盘镜像](https://pan.quark.cn/s/12e0425b6c56) · [使用指南](docs/User-Guide.md) · [更新日志](CHANGELOG.md) · [English](docs/README.en.md) · [功能演示视频 (Bilibili)](https://www.bilibili.com/video/BV1K8C1zaEb5/)

<br />

![WallArchivist v1.2.0：面向 Windows 的 Wallpaper Engine 壁纸库管理、内置创意工坊浏览、1:1 液态玻璃画廊、B 站导入与桌面 GPU 氛围滤镜工作台](docs/media/v10-hero-concept.png)

</div>

## 简介

当 Steam 创意工坊里的 Wallpaper Engine 订阅增长到数百乃至数千张时，靠记忆查找标题和目录会越来越费力。**WallArchivist** 是一款基于 `.NET 10` 与 `WinUI 3` 开发的免费开源 Windows 桌面工具。它在不移动或改动任何原始工坊文件的前提下，将本地壁纸库组织为可任意组合的 13 维分类视图，提供默认 `1:1` 完整封面与 4 种无黑底卡片排布、层级独立多置顶与排序、4 级本地精细分级及双模式标签整理的主画廊，统一的手动/智能壁纸集，可命名保存的全量自定义主题预设，内置三通道 Steam 创意工坊浏览器，B 站工作台 V3 主从式导入（左侧 9 槽轻弧滚轮、8 个直白分组、右侧无翻页多行网格、`Space` 放大对比、合集 4×2 网格与版本切换浮层、底部磁盘占用明细抽屉、`CleanupIntent` 意图状态机及 V2 双向局部重合封面算法），4 标签 Studio V2 与原生 D3D11/DirectComposition `WorkerW` 桌面氛围滤镜，独立液态玻璃相似壁纸对比窗，四类型高清合成导出，纯 C# PKG/TEX 解包器以及三层个人数据备份。

## 快速下载与安装

> **运行前提**：Windows 10 (1809+) 或 Windows 11 x64，并已通过 Steam 安装 Wallpaper Engine。发布包已自包含 `.NET 10` 与模块化 `Windows App SDK 1.8` 运行时（裁剪约 46 MB 未使用模块，不含 `DirectML.dll`），无需额外配置运行环境。

| 分发形式 | 文件名 | 适用场景与特点 |
| --- | --- | --- |
| **标准安装版（推荐）** | `WallArchivist-Setup-1.2.0-win-x64.exe` | 基于 Inno Setup 6 构建，默认安装至当前用户目录（`%LOCALAPPDATA%\Programs\WallArchivist`），**无需 UAC 管理员权限**（可选所有用户或自定义路径）；自动创建开始菜单与可选桌面快捷方式，覆盖升级或卸载均不触碰个人资料库与自动备份。 |
| **便携免安装版** | `WallArchivist-1.2.0-win-x64.zip` | 完整解压至任意可写目录后运行 `WallArchivist.exe`；支持 `--windowed`、`--fullscreen`、`--tray-start` 以及 `--profile "<目录>"` 独立资料库参数。 |

- **GitHub Releases（官方主站）**：[v1.2.0 发布页](https://github.com/cloverprof/wallpaper-collection-manager/releases/tag/v1.2.0)（或始终指向最新的 [Latest Release](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)）
- **夸克网盘（国内高速镜像，无需提取码）**：[https://pan.quark.cn/s/12e0425b6c56](https://pan.quark.cn/s/12e0425b6c56)
- **应用内无损在线更新**：自动识别安装版与便携版，应用前强制校验 `.sha256` 摘要并执行文件锁等待与回滚保护，完整保留 `%LOCALAPPDATA%\WallArchivist` 中的全部标签、统计、桌面滤镜配方与外观配置。

首次启动提供默认调校好的玻璃/亚克力观感与桌面壁纸跟随（仅在首次无配置时生效，不覆盖既有用户设置），支持屏幕边缘侧栏与标准窗口一键切换；全 9 个核心窗口均内置探头聚光灯导览（主窗口可在 **设置 → 帮助与指南** 随时重启，8 个子窗口均设右上角 `?` 入口）；首次点击关闭按钮时一次性询问最小化至托盘或直接退出；在 **设置 → 语言** 中可随时切换简体中文与 English。

## 配套能力：原生 Wallpaper Engine 与 WallArchivist

| 能力维度 | 原生 Wallpaper Engine | WallArchivist v1.2.0（配套管理） |
| --- | --- | --- |
| **壁纸库组织与检索** | 按工坊标题与手动文件夹组织 | **13 种可组合分类维度**任意逐层下钻（双栏无滚动条选单）、**层级独立多置顶与排序**（`pinned-items.json` / `ScopedMultiPin`）、**4 级本地精细分级**（`ArchiveRating`：全年龄 / 轻度 / 大尺度 / R-18 + `Ctrl+Shift+G` 与托盘一键公共场合模式）、**主画廊 `Space` 液态玻璃快览**与 **`Ctrl+Shift+B` 回到上一张壁纸**、**标签整理双模式**（`TagOrganizer`）、内置社区分类库（1,827 条已归类 ID / 179 作品 / 988 角色）、`1:1` 完整封面、透明无框玻璃顶栏与统一壁纸集 |
| **创意工坊浏览与订阅** | 在 Steam / 客户端内分页浏览与按标签筛选 | **内置独立创意工坊浏览器**（Steam 原生 / Web SSR / 可选 Web API Key 三通道）、三态标签包含与排除、顶栏 **380 DIP 紧凑下载队列气泡**、卡片悬停一键订阅/应用、舒适/紧凑密度切换、合集展开批量补订、预设保存、悬停播动图与 `WA-*` 诊断码 |
| **构图调校与桌面滤镜** | 支持单壁纸原生属性与位置调整 | **Studio V2**：4 标签通透液态玻璃工作台（`构图 / 调色 / 氛围 / 属性`，55%–100% 透明度可调）、**3.5px 精密色域轨推子**（内嵌重置、单击数值精确键入）、**拖拽实时窥视桌面**、25 款注释 LUT，以及零依赖 **原生 D3D11/DirectComposition `WorkerW` 桌面 GPU 氛围滤镜**（7 套预设 / 含 Amadeus 动态闪烁扫描线，静态滤镜 0% 常驻 GPU） |
| **外部发现与批量订阅** | 通过 Steam 链接或客户端单条订阅 | **B 站工作台 V3 主从式并发导入**（8–10 路并发 HTTP 工坊检索 + 75 ID 批量元数据 + 断点自动恢复 + 9 槽轻弧滚轮与 8 个直白分组 + 无翻页多行网格 + `Space` 放大对比 + 合集 4×2 网格与版本切换浮层 + 跨视频去重与双标签确认面板 + `CleanupIntent` 状态机）与 `Ctrl+V` 离线 OCR 截图批量找图 |
| **离线视觉特征检索** | 以工坊元数据与人工标签为主 | 内置 5 个本地视觉资产：3 个 ONNX 模型（约 36.6 MB）+ 2 组 FP16 向量库（总计约 36.7 MB），按需辅助筛选色调（含多彩/未分类）、明暗、繁简与场面画风（含未分类，空闲 18 秒自动卸载） |
| **高清导出与素材解包** | 聚焦实时桌面渲染；素材解包通常配合 RePKG 等 CLI 工具 | Image / Video / Scene / Web 四类最高 4K / 16384px 高清导出（标题栏双标签切换、自动记忆路径与参数），内置零外部依赖的**纯 C# 流式 PKG/TEX 解包器** |
| **统计、体检与备份** | 提供基础订阅列表与播放列表 | 双时钟使用统计 + 内置**维护与体检**页签（4 张 KPI 指标卡、多线程秒级扫描与孤立配置安全清理）+ 原生 WIC/SIMD 相似壁纸秒级查重 + 合并双页签播放列表 + **三层个人数据备份**（38 项个人数据 SHA-256 校验与智能合并）+ **9 窗口 38 步探头聚光灯导览** + 全 7 副窗统一 `F1` 快捷键速查 |
| **隐私与内存控制** | 常规桌面渲染 | 默认 100% 本地离线，凭据采用 Windows DPAPI 加密，原子写入保留 `.previous` 备份，7 路并行冷启动、流式 UTF-8 JSON、`MemoryTrimHelper` 主动内存瘦身与低占用模式 |

## 核心功能详解

### 1. 13 维动态分类、社区分类库与视觉分类 V2

- **13 种可组合分类维度（双栏无滚动条选单）**：分类栏下拉菜单采用左“常规维度”右“视觉维度”的双栏无滚动条排布，包含 **9 项语义/元数据维度**（作品、角色、工坊作者、壁纸类型、景色主题、工坊原标签、原有喜好、标题关键词、自定义标签）与 **4 项离线视觉维度**（色调、明暗、繁简、场面画风）。任意维度可按自定义顺序逐层下钻，单子节点目录自动展平，同一壁纸可出现在多个逻辑分组中而不复制原始文件。
- **开箱即用的社区分类库（`v2026.12.25.2`）**：随包内置经 SHA-256 校验的 [社区分类库](community/manifest.json)（支持在线更新、离线导入、停用恢复与脱敏贡献包导出，采用按点分数字严格**只升不降**的版本检测，并已完成中英角色归一与官方中文命名），标签严格遵循 **手动编辑 > 个人规则 > 社区分类库** 优先级；“按作品”视图默认把 7 个 `topic-*` 泛题材夹排在真实作品 IP 之后，可在分类栏随时切换 **在「按作品」中显示泛题材文件夹**（关闭不影响搜索与标签）：

  | 作品 | 角色 | 景色主题 | 已归类工坊 ID |
  | :---: | :---: | :---: | :---: |
  | **179**（含 7 个 `topic-*`） | **988** | **21** | **1,827** |

- **分类净化与匹配修正**：自动折叠 CJK 角色名尾部噪声后缀（如 `DE`、`4K`、`HDR`、`Live2D` 等，仅在唯一命中现有主名时生效，不污染别名，也不影响 `约克城II` 等合法原名）；作品与同作品角色匹配采用最长匹配区间抑制（防止 `明日方舟` 误吞 `明日方舟：终末地` 或 `约克` 误吞 `约克城II`/`约克公爵`）；显示前缀同时识别并折叠纯多语作品名冗余尾巴（如 `约克公爵 · 碧蓝航线Azur Lane…` 简化为 `约克公爵`）。
- **1:1 完整封面与 4 种无黑底卡片布局**：主画廊默认采用 `1:1` 正方形完整封面，支持按需切换比例（`1:1` / `4:3` / `16:9`）、卡片密度（紧凑 / 标准 / 大图）、4 种无黑底信息排布（默认 **题注**，以及 **磨砂叠加**、**极净叠加**、**纯图**）、标题行数（1–2 行）以及类型 / 体积 / 分级角标开关。**极净叠加**统一采用纯白文字配 5 层 GPU 字形轮廓阴影（4 向 1px 膨胀近似加 1 层软阴影，低占用模式退化 2 层，零遮罩底框、不切换黑字）；**磨砂叠加**与**纯图**悬停栏遵循浅色/深色主题极性锁，使用 48px 缩略图裁剪出的轻薄磨砂底条配单层字形阴影。分类文件夹卡片独立放大粗体标题并配合柔和底衬，在大量壁纸中更容易扫读层级。封面轮换支持 **6 种阵列方式**（随机 / 按行波浪 / 按列波浪 / 对角线波浪 / 逐个依次 / 棋盘交错）与 **5 档过渡时长预设**（`0.3s`–`1.5s`，含利落至舒缓共五档），外观设置内附 **4×3 点阵实时预览**，并在低占用模式或关闭动画时自动暂停。

- **本地 ONNX 视觉分类与人脸取景**：内置 5 个本地视觉资产，即 3 个 ONNX 模型（合计约 36.6 MB：`tinyclip_vit8m_uint8.onnx` 24.3 MB、`anime_face_v1.4_n.onnx` 12.1 MB 二次元、`yunet_2023mar.onnx` 0.23 MB 写实人像关键点）与 2 组预计算 FP16 向量库（24 组景色与 14 组场面画风，模型与向量库总计约 36.7 MB）。全部运行在纯 CPU 的 `Microsoft.ML.OnnxRuntime` 1.22.0 上，零 Python 依赖，按需懒加载并在空闲 **18 秒**后自动卸载释放会话。
- **视觉分类 V2（已移除“按情绪氛围”）**：共 4 维 33 项（含多彩与两处未分类兜底），结果写入独立 `visual-style-index.json`（`version: 2`，`analyzerVersion: 2`）：
  - **视觉色调（12）**：蓝调、青蓝、红调、粉调、暖橙、金黄、绿调、紫调、黑白、素白、**多彩**、**未分类**
  - **明暗度（3）**：暗色、中性、明亮
  - **画面繁简（3）**：简洁、适中、丰富
  - **场面与画风（14 + 未分类）**：大场面、人物特写、双人与群像、厚涂插画、二次元插画、科幻机甲、古风、奇幻、写实摄影、极简、像素风、暗黑、城市街景、自然风景、**未分类**（启用严格余弦、修正分、差值与概率门槛）
- **统一壁纸集（静态手动集 + 动态智能集）、精细分级与高效维护**：原「保存的视图」已并入「壁纸集」，侧栏按 **置顶（`Ctrl+1..9`）→ 多级手动集 → 智能筛选排序集** 三段排布，置顶条采用清爽下划线样式。筛选/排序条末尾在有生效条件时自动出现 **保存为智能集**（修改当前智能集后可原位更新或另存），智能集右键支持 **复制为手动集** 冻结当前结果；壁纸集多选栏支持 **移到…**、**移出此集** 及批量 **复制为手动集**（选中智能集时显示）；旧版 `wallpaper-sets.json` 与 `saved-views.json` 在首次加载时自动无损迁移。
- **层级独立多置顶与排序（`ScopedMultiPin` / `pinned-items.json`）**：在全部壁纸、任意分类维度根目录、子目录及手动/智能壁纸集中，右键单个文件夹或壁纸选 **在此层置顶**（多选模式下可在「更多」菜单批量置顶或取消置顶）；置顶顺序按视图/层级严格隔离保存至 `pinned-items.json`，不受普通排序影响，清空搜索后自动回到原位，卡片右上角仅显示无底胶囊微缩图钉图标。同类置顶项满 2 个时可经 **置顶顺序** 子菜单执行 **移到最前 / 上移一位 / 下移一位 / 取消此层置顶**，全部操作共用 `Ctrl+Z` 撤销栈、Toast 内联撤销，并纳入数据保险箱智能合并。
- **全站 4 级本地精细分级（`ArchiveRating`）与公共场合模式**：主库与筛选统一为 **全年龄 / 轻度 / 大尺度 / R-18** 四档（`Safe` / `Mild` / `Nsfw` / `Adult`，保留「未分级」筛选），筛选面板与**系统托盘右键菜单**均提供一键 **公共场合模式**（`Ctrl+Shift+G`）同步锁定主画廊、定时播单、已打开的工坊浏览器与随机抽卡盘并记住原勾选状态，再次点击即可恢复；旧版分级筛选存档首次读取自动按偏严策略无损迁移。`ArchiveRatingPatch` 执行**降级护栏**：严禁仅凭封面将工坊原标 `Mature` 降级，基于完整画面的降级建议进入待确认队列由人工复核，手动分级（`RatingSource.Manual`）始终优先且不被 AI 静默覆盖。
- **侧栏「整理 → 标签整理」双模式（`TagOrganizer`）**：在侧栏点击「标签整理」（或从常规多选「批量标签… → 进入标签整理」携带当前选区切换），与普通多选互斥并保留浏览位置。顶部两行整理条覆盖 **分级 / 画风 / 作品与角色 / 景色 / 自定义标签 / 壁纸集** 6 个维度（`[`/`]` 切换，窄窗 `<720` 自动折叠为下拉），支持 **多选赋标 | 画笔** 双模式与 `1–9` 快捷键（多选直接赋值或按 Gmail 三态增删，画笔点选即刷且 `Shift+点击` 文件夹需二次确认）；修改画风自动锁定 `VisualStyleIndex` 防止小模型重扫覆盖。改完不再匹配当前筛选的卡片暂留原位不跳动（封面透明度 `0.55`、`已改为 … · 稍后移出` 或 `已移除 … · 稍后移出`），直到点击 `刷新列表（N）`、切换文件夹或点 `完成` 才统一移出，并共用 20 步 `Ctrl+Z` 撤销栈（撤销回到当前筛选范围时自动解除暂留态）与工坊 `Mature` 降级确认。
- **日常浏览与批处理工具**：同时支持滚动自动折叠吸顶顶栏（保持通透无厚重暗块，仅保留清晰字形阴影）、11 项指标最多三级组合排序、**智能层级显示前缀**（3 种模式、5 层防重复）、批量改名规则模板预设与记忆、**`7 + 更多` 单行自适应批量栏**（窗口变窄自动溢出收进「更多」；菜单内收口展开选中文件夹后的 **批量改名… / 壁纸配置… / 导出分享包…** 与唯一的 **清理主题缓存…** 入口，仅在选中自定义封面文件夹时按需显示 **恢复自动封面（N 个文件夹）**，并带 Toast 内联撤销）、**状态提示条右侧按需显示的轻量「撤销」按钮**（与 `Ctrl+Z` 共用 20 步栈，覆盖标签、分组、分级、暂时隐藏、文件夹封面设置/恢复及隐藏/恢复分类文件夹），以及本地 AI 直读原图分类（兼备网页聊天拼图导出兜底）与差异预览合并（详见 [AI 分类上手教程](docs/AI-Classification-Tutorial.md)）。

![WallArchivist v1.2.0 主画廊：深色实时液态玻璃、1:1 完整封面与大号粗体文件夹标题、左侧栏 Wallpaper Engine 快捷入口](docs/media/v10-main-gallery.png)

<details>
<summary>展开查看常用结构化检索语法与快捷键</summary>

| 检索示例 / 快捷键 | 说明 |
| --- | --- |
| `Ctrl+F` / `Ctrl+K` | 聚焦搜索框，回车将当前输入提交为独立筛选标签并清空输入框，删改草稿不影响已选标签（词前加 `-` 如 `-横屏` 可排除）；支持直贴工坊 URL/ID、语音检索与 `?` 语法助手 |
| `作品:战双帕弥什 角色:丽芙 类型:视频 大小:<16m` | 组合作品、角色、类型与体积筛选（同时支持英文前缀 `work:` / `char:` / `type:` / `size:`） |
| `色调:蓝调 明暗:暗色 画风:二次元插画 -r18` | 组合视觉 V2 筛选与 `-` 排除条件（英文前缀 `tone:` / `brightness:` / `complexity:` / `style:`，支持 `multicolor` 与 `unclassified`） |
| `is:unclassified` / `is:fav` | 筛选未归类作品或已在 Wallpaper Engine 中收藏的壁纸 |
| `Space` / `Ctrl+Shift+B` | 在主画廊悬停或聚焦壁纸卡片按 `Space` 展开全比例液态玻璃快速预览（`←`/`→`/滚轮切换、`Enter` 应用、`C`/`E`/`T`/`F` 快捷操作）；按 `Ctrl+Shift+B`（或点 Toast / 随机下拉 / 托盘菜单）回到上一张壁纸（20 步切换历史） |
| `Ctrl+Shift+R` / `Ctrl+Shift+G` | 在当前筛选结果中无重复随机切换壁纸（顶栏随机拆分按钮下拉可进随机抽卡 / 1v1 PK 盘或临时轮播）；`Ctrl+Shift+G`（或托盘右键菜单）一键开关公共场合模式（仅全年龄） |
| `Alt+↑` / `Backspace` / `Alt+←` `Alt+→` | 返回上级目录与目录历史前进/后退 |
| `Ctrl+Z` / `F1` (`Ctrl+/`) / `Esc` | 撤销最近标签、分组、R-18、暂时隐藏、文件夹封面设置/恢复（含批量）或隐藏/恢复分类操作（与状态提示条右侧“撤销”按钮共用 20 步栈）；在主窗及全部 7 个独立副窗按 `F1` 打开本窗快捷键速查；逐层退出当前抽屉或模式 |

完整规则见 [分类与进阶检索语法](docs/library-classification.md#3-进阶检索语法)。

</details>

### 2. Wallpaper Engine 配置工作台 V2 与原生桌面 GPU 氛围滤镜引擎

- **4 标签通透液态玻璃工作台与非当前壁纸草稿保护**：将全部调校控件组织为 **构图 / 调色 / 氛围 / 属性** 四个专属工作区，浮窗支持 **55%–100%** 底板不透明度调节并与暗色实时液态玻璃协调；支持悬浮窗与主界面右侧停靠双形态，编辑非当前桌面壁纸时自动以草稿形式保存参数，不打断正在显示的桌面壁纸，点击“应用到桌面”后才切换生效。
- **3.5px 精密色域轨推子与拖拽实时窥视桌面**：全工作台滑块采用 Lightroom 风格 `StudioScrubberBar`（总高 36 DIP、透明融入玻璃），以 3.5px 低眩光色域渐变轨、1.5×7px 零点刻度与 11×11 悬停微放大圆形游标清晰呈现色温、色调、色相、饱和度、明暗与对比度变化；非默认时数值左侧自动浮现内嵌微缩重置按钮，支持 **单击数值原地直接键入精确值**（Enter 确认 / Esc 取消）、**按住 `Shift` 0.1× 精细微调**、**双击（或 `Delete`）恢复默认值** 与 **`F2` 输入**。悬浮模式下拖动任意实时推子即自动隐藏其余面板并临时隐去主窗口（**Drag-to-Peek**），让桌面壁纸与滤镜变化无遮挡呈现；顶栏同时提供独立的“预览桌面”眼睛切换按钮（再点一次或按 `Esc` 恢复）。
- **交互式多比例显示器取景画布**：准确映射 16:10、16:9、带鱼屏及多显示器工作区与任务栏条带，支持磁吸参考线、`0.5%` 微调、水平翻转与 **5 项智能适配**（居中填满、顶部优先、底部优先、避让任务栏、基于 ONNX 的人脸居中）；采用 `Ctrl + 滚轮` 缩放画布，普通滚轮流畅滚动面板。
- **25 款注释 LUT 与原生 WE 调色**：完整收录 Wallpaper Engine 全部 25 款内置 LUT 的中英双语说明与 8 大色系分组，配合亮度、对比度、饱和度、色相偏移、`ShadowMood` 暗部影调曲线及基底 LUT 混合强度调节。
- **原生 D3D11 / DirectComposition `WorkerW` 桌面 GPU 氛围与光学滤镜引擎**：
  - **零外部依赖纯 C# P/Invoke**：仅调用 Windows 10/11 系统自带的 `d3d11.dll`、`dcomp.dll` 与 `d3dcompiler_47.dll`，单遍预乘 Alpha HLSL 着色器（`vs_4_0` / `ps_4_0`）渲染。
  - **安全桌面层级**：按显示器创建穿透点击的 DirectComposition 叠加层，严格置于 Wallpaper Engine 之上、`SHELLDLL_DefView`（桌面图标）之下，兼容传统 Win10/11 `WorkerW` 与 **Windows 11 24H2 新版 `Progman` 桌面层级**。
  - **7 套内置滤镜预设**（支持一键同步应用建议的 WE 原生调色/LUT）：`35mm 胶片`、`清晨薄雾`、`冷调雨夜`、`深夜护眼`（零动画静态护眼）、`复古显像管`、`Amadeus 终端`（动态竖向/横向闪烁扫描线）、`日系空气感`。
  - **10 项主推子与 Amadeus 动态闪烁扫描线**：分为*色彩与影调*（色温、色调、黑点、夜间降亮、暗角强度与半径）、*胶片与质感*（35mm 颗粒强度/尺度/24fps 动效、Amadeus 风格横向/竖向/双向网格 CRT 扫描线、间距、自定义终端发光色与动态闪烁速度）、*氛围与粒子*（静态薄雾、4 阶 FBM 动态飘雾、双层视差微尘光斑）。
  - **功耗与游戏自动保护**：纯静态配置仅渲染 1 帧，**稳态 GPU 占用 0.0%**；动态滤镜以约 30fps 运行并采用 0.5× 柔化缩放，当处于低占用模式、锁屏、息屏、全屏 D3D 游戏/演示模式或前景窗口遮挡 ≥98% 时自动暂停并释放空闲 GPU 资源。
  - **统一滤镜配方、单壁纸预设与按范围批量应用**：将 GPU 滤镜与 WE 原生参数打包为命名配方（原子写入 `wallpaper-fx.json` 并纳入数据保险箱智能合并），支持 JSON/Base64 分享及按当前筛选或宽高比分组的差异化批量应用；Studio 内保存的本地单壁纸预设支持重命名、覆盖与删除（`[WE]` 引擎预设保持只读）。

![Wallpaper Engine 配置工作台 V2：4 标签通透工作区、3.5px 精密滑块、桌面预览按钮与原生 GPU 氛围滤镜](docs/media/v10-studio-gpu-fx.png)

### 3. 内置创意工坊浏览器、B 站导入与截图批量找图

- **独立液态玻璃创意工坊浏览器（`WorkshopBrowserWindow`）**：
  - **三通道查询**：结合 Steam 原生 `ISteamUGC`、Web SSR 解析与可选用户自备 Steam Web API Key（本地 **Windows DPAPI `CurrentUser`** 加密存储，不写入明文 JSON）。
  - **三态标签、共享 `PresetBar` 与状态记忆**：支持题材与特性标签**包含 / 排除**三态切换，分辨率/多屏比例、年龄分级（G 默认隐藏角标，非 G 中性显示）、体积上限（预设与自定义 MB）、10 种排序（关键词相关、今日/本周/本月/年度热门、最多订阅、最多收藏、最高评分、最新发布、最近更新）。窗口内集成跨窗共享的 `PresetBar` 预设条（支持新建、重命名、覆盖与删除），并自动记忆上次的排序、三态标签与「隐藏已入库」状态（**永不保存**搜索关键词、R-18 分级或 Steam Web API Key）。
  - **1:1 无灰边卡片、悬停一键订阅与 380 DIP 队列气泡**：主浏览区采用响应式 `1:1` 方形铺满封面卡片（标题区带暗透托底，详情页保留完整原比例）、舒适 / 紧凑密度切换与悬停一键“+ 订阅 / 应用”快捷按钮；下载进度收拢至顶栏带计数角标的队列按钮与 **380 DIP 紧凑下载队列气泡**（含缩略图、3px 进度条与完成一键应用），触发订阅不弹全宽抽屉、不挤占画廊视口；支持悬停播动图 / 全部动图 / 关闭三种动图模式（受控 LRU 缓存与低占用模式自动降级静态）以及合集展开批量补订。
  - **全链路 `WA-*` 报错码与防死转圈超时**：对 Steam 客户端（`WA-STM-001`–`004`）、Wallpaper Engine（`WA-WE-001`–`003`）、工坊请求（`WA-WS-TIMEOUT`/`DNS`/`TLS`/`NET`/`429`/`403`/`401`/`404`/`5XX`/`PARSE`/`ERR`）、图片 CDN（`WA-CDN-001`）以及磁盘/IO（`WA-DISK-001`/`WA-IO-001`）提供统一诊断卡片、一键复制脱敏诊断文本与防死转圈超时；遇到网络/CDN 失败时内置 **Steamcommunity 302** 参考直链（并提醒代理同开时的 hosts 冲突）。

![内置创意工坊浏览器：独立液态玻璃窗口、左侧三态标签筛选栏、1:1 封面网格与紧凑下载队列](docs/media/v10-workshop-browser.png)

- **B 站双模式导入与安全凭据**：
  - **官方扫码登录**：使用纯 C# 洁净室实现的 ISO/IEC 18004 二维码编码器，读取个人「稍后再看」及勾选的「收藏夹」；会话 Cookie 使用 **Windows DPAPI（`CurrentUser` 作用域）** 加密落盘，绝不以明文保存或进入备份与日志。
  - **外部 JSON / AI 桥接**：不登录账号亦可导出待识别清单（`wallarchivist-bilibili-pending-v1`）交由外部 AI 补全，再导入结果（`wallarchivist-bilibili-harvest-v1`，含 8 MB 安全上限）。
- **B 站工作台 V3 主从式架构（左侧 9 槽轻弧滚轮、8 个直白分组与右侧无翻页网格）**：
  - **并发检索与文本召回**：延续 8–10 路并发 HTTP Steam 工坊检索与 75 ID 批量元数据拉取（零原生 SteamAPI 反复启停），自动补全「稍后再看」被截断的 **255 字符完整简介**、解析 UP 主置顶与非置顶自评回复，并识别隐藏壁纸合集与仅留网盘链接的假分享视频。进度实时落盘至 `bilibili-harvest-checkpoint.json`（V3 格式，`CurrentDiscoveryVersion = 2`、`CurrentVisualScorerVersion = 2`，不含 Cookie），重开即自动恢复；支持 **补充候选（3→10）** 与基于纯 .NET **BilibiliCoverMatcher V2** 双向局部重合算法（12×12 → 24×24 → 40×40、WIC 解码、角标掩码、Huber 水印抑制）的 **重新计算封面**。
  - **8 个直白分组与 9 槽轻弧滚轮**：左侧分组栏按用户视角重命名为 **可订阅 / 已在库中 / 需要确认 / 仅网盘链接 / 壁纸合集 / 没找到壁纸 / 其他视频 / 操作记录**（英文：`Ready to subscribe` / `In library` / `Review` / `Cloud link only` / `Collections` / `No match` / `Other videos` / `History`）；下方采用固定 **9 槽位轻弧滚轮**（`RenderTransform` 复用零重建），配中央选框与三态状态灯，支持鼠标滚轮与键盘丝滑切条，并由 **96 / 24 MiB**（常规 / 低占用）已解码 `WriteableBitmap` LRU 缓存与 single-flight 解码保证零闪白。
  - **无翻页多行网格、合集 4×2 网格与 `Space` 放大对比**：右侧取消旧版 `3/5/8/10` 分页截断，直接呈现无翻页自适应多行候选网格，顶部支持 **大图 / 紧凑** 视图切换与预设筛选（内置 4 套锁定预设：`均衡默认` / `优先高质量场景` / `高画质 4K 视频` / `轻量省盘` 及自定义预设，记忆来源/扫描上限/OCR 开关）。按 **`Space`** 打开不透明高清放大对比层（`1×–4×` `Ctrl+滚轮` 缩放、`←`/`→` 切换候选、`0` 复位、`Enter` 选择并关闭、`Space`/`Esc` 返回）。**壁纸合集**条目以 **4×2 网格**（超 8 项且宽屏可扩至 5 列）排布，单条目支持点击「找其他版本 / 其他版本 N ▾」弹出版本切换浮层实时对比。
  - **底部类型 + 磁盘占用明细抽屉与 `CleanupIntent` 状态机**：底栏实时汇总待订阅项数、场景/视频/网页/其他占比条与预估磁盘占用；点击展开明细抽屉，支持按条一键 **定位**、**移除** 与 **撤回**（含多来源关联完整恢复）。清理逻辑由 **`CleanupIntent` 意图状态机**（`None` / `ExplicitKeep` / `ExplicitRemoval` / `AfterSuccessfulSubscription`）驱动，显式保留项与 `其他视频` 绝不误删，筛选条件隐藏已手选项时保留原意图而不会转为直接移出，扫描全程严格只读并留存操作记录。
- **截图批量找图与批量链接订阅**：在 **创意工坊 → 搜索与订阅 → 从截图找壁纸** 中按 `Ctrl+V` 粘贴单张或多图推荐截图，本地离线拆卡并调用 Windows OCR 识别标题与 ID，核对后再联网比对 Steam 封面（原始截图不上传）；支持类型多选、体积上限、GIF 预览、已入库去重、未匹配编号拼图导出以及整段聊天记录/合集链接解析。

![B 站 V3 导入工作台：9 槽轻弧滚轮、8 个直白分组、无翻页候选网格与底部占用明细抽屉](docs/media/v10-bilibili-import.png)

### 4. 全类型高清合成导出与内置纯 C# PKG/TEX 解包器

- **四类型高清壁纸导出与偏好记忆**：支持 **Image（图片）**、**Video（视频）**、**Scene（场景）** 与 **Web（网页）** 壁纸，支持 `原始分辨率`、`1080p`、`1440p`、`4K` 或最高 `16384 px` 自定义尺寸输出为 PNG / JPEG / WebP，并自动记忆上次导出/解包目录、格式、分辨率、TEX 转 PNG 开关与资源筛选分类（`hd-export-preferences.json`）：
  - **视频壁纸**：若系统 `PATH` 存在 `ffmpeg` / `ffprobe` 则优先快速定位抽帧，否则自动回退至 Windows 内置 `MediaComposition`，配套胶片时间轴帧条选帧。
  - **场景壁纸**：启动独立隔离的 Wallpaper Engine 渲染窗口（`WPEOverlappedWallpaper`），待片头过渡完成后通过 `PrintWindow` 捕获完整着色器合成画面，绝不修改当前桌面或 WE `config.json`。
  - **网页壁纸**：解析本地入口并通过 WebView2 直接渲染静态帧。
- **内置纯 C# 离线 PKG/TEX 解包器**：零 `RePKG.exe` 外部依赖，采用流式 I/O 解析 `.pkg`/`.mpkg`（`PKGV0001`–`PKGV0022`）并解码 `.tex`（`TEXV`/`TEXI`/`TEXB` v1–v4，涵盖 `DXT1`/`DXT3`/`DXT5`、`RGBA8888`/`RG88`/`R8`、LZ4 块与内嵌 BMP/JPEG/PNG/GIF/WebP/MP4 容器），具备路径穿越与 Windows 保留设备名防护，支持按类别筛选、4K 贴图实时预览、勾选高分辨率资源与一键导出 PNG。

![高清壁纸导出与内置纯 C# PKG/TEX 资源解包器](docs/media/v10-hd-export.png)

### 5. 自适应玻璃材质、自定义主题预设、人脸裁剪与 OKLCH 可读性

- **5 种窗口材质与全 8 个独立子窗口真液态玻璃**：提供纯色、云母、亚克力、柔焦模糊与液态玻璃材质，x64 包附带可选原生实时桌面折射模块（`wall_glass.dll`，默认关闭，开启后仅本机 GPU 采样，不保存或上传画面）。全部 8 个独立子窗口（壁纸配置工作台、B 站导入、随机选图卡组、使用统计与保险箱、高清导出解包、主题裁剪器、创意工坊浏览器、相似壁纸对比窗）均已接入 `wall_glass.dll` DComp 实时折射，并配备共享的液态玻璃不透明度保底、完整原比例预览展示（不裁边）与**单槽位零卡顿让渡**机制（子窗口持槽时主窗口自动让渡，避免双重折射抢占）。全站弹出菜单与对话框统一采用原生亚克力令牌（低占用/高对比度下自动回退实底）。左侧栏支持独立配置材质跟随、表面不透明度（0–100）与背景图不透明度（0–100），左侧「打开 WE」按钮运行时动态提取本机 Wallpaper Engine（`wallpaper64.exe` / `wallpaper32.exe` / `launcher.exe`）真实 48px 图标。
- **5 套内置主题、全量自定义主题预设与冷启动零闪屏跟随桌面**：内置 5 套主题（`黑白留白`、`东京晨雾`、`荒原湖畔`、`蓝晶光轨`、`鎏金画廊`），以及任意壁纸右键「用作应用主题」。新增**全量自定义主题预设**（`theme-presets.json`，上限 200 套），支持在同一张壁纸上保存多套不同命名配置，底图保存在 `theme-presets/` 下并按引用计数防误删；提供横向 `16:9` 预设卡片带与右上角调色板快捷切换浮层，切换预设时不会覆盖卡片布局与系统行为设置。开启**跟随桌面壁纸**后自动同步 WE 导出的 `WallpaperEngineOverride.jpg`（缺失设置时支持一键备份配置并安全重启 WE），并通过 `desktop-theme.anchor` 启动状态记录消除冷启动时的旧主题/旧配图闪屏；支持单壁纸持久化主题覆盖与可配置上限的 LRU 主题缓存（默认 250 MB）。
- **三区自适应文字可读性与亮壁纸 OKLCH 配色**：独立采样**顶部横幅、左侧栏、主内容区**三个区域的感知亮度均值与纹理复杂度，在深浅色模式、亮色壁纸与半透明玻璃下自动切换高对比度前景色（含浅色模式吸顶折叠顶栏与原生标题栏按钮适配）。针对亮壁纸引入基于公有领域 Oklab/OKLCH 变换的柔和强调色与去胶囊次要数字可读性调整，并仅在灰阶或复杂纹理区域按需附加硬件加速的 WinUI Composition `DropShadow`（支持 `自动` / `始终开启` / `关闭`）。
- **大画布人脸取景裁剪器与可选程序化音效**：支持顶部横幅与全高左侧栏分别拖拽框选与滚轮缩放（100%–250%），一键启用双 ONNX 模型防裁头取景，并支持自定义应用图标裁切（PNG/JPG/WebP/ICO）；内置 5 套基于 Win32 `waveOut` 的可选合成 UI 音效包及自定义 WAV 目录（空闲 12 秒自动释放音频句柄，低占用模式自动关闭）。

![浅色通透模式主界面：亮色自适应文字可读性、主题配色与清爽卡片浏览](docs/media/v10-light-mode.png)

### 6. 随机选图卡组、双时钟使用统计与三层数据保险箱

- **随机选图卡组（Random Pick Deck）**：支持当前筛选、全库或自定义多维抽选池（组合作品、角色、壁纸集/分组与视觉 V2 色调/明暗/繁简/画风），支持 3 / 6 / 9 / 12 或自定义 1–48 张固定 16:9 比例发牌、图钉锁定与重摇（`Space` / `R`）、**未用优先**加权与 **1v1 快速 PK**。
- **双时钟使用统计仪表盘**：同时记录每张壁纸的**亮屏有效时长**（自动感知息屏、变暗与锁屏暂停计时）与**跨重启日历跨度**，以 Steam 工坊 ID 作为持久主键（移动或重装 Steam 库不丢失数据），支持综合热度、有效时长、停留跨度与切换次数多维排行；初期数据较少时展示平滑的记录中引导卡片。
- **三层个人数据防丢保险箱**：
  - **第一层（本地滚动自动备份）**：在 `%LOCALAPPDATA%\WallArchivist\AutoBackup\` 维护 `latest.wallarchivist-backup.zip` 与近 7 天每日快照。
  - **第二层（单文件校验归档）**：打包 **38 项精选个人数据文件**（含标签、规则、覆盖、历史、外观、会话状态、统一壁纸集与智能集、**分层多重置顶顺序**、**自定义主题预设及其引用底图**、WE 配置、**GPU 滤镜配置与配方**、B 站/工坊/批量改名/高清导出等全部窗口预设与记忆、使用统计、视觉索引、导览状态、相似忽略、播放列表与收藏，排除缓存与 DPAPI 凭据），具备逐文件 SHA-256 校验、ZipSlip 防护、80 MB 限额、导入前回滚快照及**语义智能合并 / 覆盖**双模式。
  - **第三层（云盘同步目录镜像）**：自动将备份镜像到任意本机同步目录（OneDrive / 夸克 / 坚果云 / iCloud Drive）。
- **壁纸库维护套件**：包含独立液态玻璃**相似壁纸对比窗**（32×32 亮度 Z-NCC + 空间色度 + 多尺度裁切，支持 `← / →` 翻组与 `Esc` 关闭、紧凑连体导航条、分辨率/体积优势高亮、引用提示、保留此张并退订其余及持久化忽略）、并入使用统计中心的**维护与体检**页签（4 张 KPI 指标卡、体积 Top 排行、残缺目录/缺失预览定位与孤立配置安全清理）、**合并双页签播放列表**（WallArchivist 定时播单与 WE 原生播单合一）以及**壁纸分享包**（支持“仅全年龄”一键筛选）。

![随机选图卡组：固定 16:9 比例卡片、多维自定义抽选池、锁定重摇与 1v1 PK](docs/media/v10-random-deck.png)

![双时钟使用统计仪表盘与三层个人数据防丢保险箱](docs/media/v10-usage-stats.png)

### 7. 全 9 窗口探头聚光灯导览与桌面常驻体验

- **探头角色聚光灯导览引擎**：采用连续 `PathGeometry` 气泡与 EvenOdd 镂空遮罩（高亮目标控件保持可交互），配以切换步骤时轻度歪头的探头小人形象与四向自适应定位（窄至 310 DIP 侧栏同样贴合），未启动时 **0 视觉元素、0 字节驻留**。覆盖全部 9 个核心窗口（共 **38 步**交互指引），主窗口可由设置菜单随时启动，8 个子窗口均配有右上角 `?` 触发按钮。
- **跨重启完整会话恢复**：以 400ms 防抖原子写入 `session-state.json`，重启后还原窗口/侧栏/全屏形态、尺寸位置、最大化状态、左侧栏展开状态、当前分区、目录面包屑、逐层分组维度、搜索筛选与年龄分级、排序规则、选中壁纸集及滚动位置。
- **首次关闭提示与免 UAC 开机自启**：首次点击 `×` 时提供「最小化到托盘 / 直接退出」一次性选择（随时可在设置中更改）；开启「随 Windows 启动」仅写入当前用户注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 并附加 `--tray-start`（零 UAC 弹窗、延迟最大化防止托盘启动闪屏）。
- **增强型系统托盘、快速设置面板与统一“关于与更新”弹窗**：右键托盘支持*打开主窗口、切换边缘停靠、随机换一张壁纸、暂停/恢复桌面滤镜（GPU FX）、随 Windows 启动与退出*，并在 Explorer 任务栏重启后自动恢复图标；左下角设置按钮弹出轻量亚克力**快速设置面板**（上方 3 组开关收纳于紧凑分段槽内，下方直达外观、备份、帮助与合并后的双标签“关于与更新”弹窗，内含安装版/便携版标识、在线更新与脱敏诊断导出）。全部 7 个独立副窗均支持按 **`F1`** 打开本窗快捷键速查表。

![交互式探头聚光灯导览：实时可交互镂空高亮、步骤指示与全 9 窗口覆盖](docs/media/v10-spotlight-tour.png)

<details>
<summary>展开查看全部 9 个支持聚光灯导览的窗口（共 38 步）</summary>

| 窗口 | 导览 ID | 步骤数 | 触发入口 |
| --- | --- | :---: | --- |
| 主画廊与导航 | `main-window` | 5 | 设置 → 帮助与指南 → 新手引导与功能指南 |
| 壁纸配置工作台 V2 与桌面 GPU 滤镜 | `wallpaper-config-studio` | 3 | 工作台顶栏 `?` |
| B 站稍后再看 / 收藏夹导入 | `bilibili-import` | 6 | 窗口右上角 `?` |
| 随机选图卡组 | `random-pick-deck` | 4 | 窗口右上角 `?` |
| 使用统计与数据保险箱 | `usage-stats` | 4 | 窗口右上角 `?` |
| 高清导出与 PKG/TEX 解包器 | `hd-export` | 6 | 窗口右上角 `?` |
| 视觉主题裁剪器 | `theme-cropper` | 4 | 对话框右上角 `?` |
| 壁纸集管理 | `wallpaper-sets` | 3 | 视图右上角 `?` |
| 创意工坊搜索、链接与截图导入 | `workshop-subscribe` | 3 | 窗口右上角 `?` |

</details>

## 架构与隐私保障

- **默认完全离线**：浏览、13 维分类、视觉 V2 离线分析、人脸取景、桌面 GPU 氛围滤镜、截图拆卡/OCR 与 PKG/TEX 解包全部在本机完成；仅在用户主动触发检查更新、社区库更新、Steam 工坊查询或 B 站扫码登录时发起对应网络请求。
- **凭据隔离与脱敏诊断**：B 站会话 Cookie 由 Windows DPAPI（`CurrentUser`）加密保存，永不进入备份包、贡献包或诊断日志；内置诊断报告导出自动脱敏本机用户名与用户路径。
- **零破坏与原子落盘**：所有个人 JSON 配置与 Wallpaper Engine `config.json` 差异写入均采用原子替换并保留 `.previous` 快照；常规整理与滤镜操作绝不移动或改动原始工坊媒体文件。
- **并行冷启动与主动内存回收**：采用 7 路并行冷启动、流式 UTF-8 JSON 解析与 24 处 `[GeneratedRegex]` 降低冷启动开销；ONNX 模型空闲 18 秒卸载、UI 音效句柄空闲 12 秒释放，关闭独立副窗或最小化至托盘时通过 `MemoryTrimHelper` 清理已实现图像并主动回收工作集与大对象堆；低占用模式将缩略图缓存上限由 80 降至 36（128px 解码）并自动暂停动态桌面滤镜。
- **严格工程验证与早关稳定性加固**：Release x64 零警告编译，配套 C# 核心回归测试集、社区分类库校验工具与 Python 单元测试；针对 `.NET 10` 非打包 WinUI 3 关闭阶段 `ComWrappers` 锁竞争与 GIF 解码取消竞态启用 `System.Diagnostics.Debugger.IsSupported=false`、原生 WinRT 图像流与退出重入保护，消除早关 `0xc000027b` 闪退。

## 从源码构建与验证

构建环境需要 **Windows 10/11 x64**、**.NET 10 SDK**、**Windows SDK** 与 **Python 3**（可选：打包标准安装程序需 **Inno Setup 6**；编译原生实时折射模块需 **Rust 工具链**）。

### 1. 运行自动化测试与校验

```powershell
# 运行 C# 核心分类、视觉检索、Studio V2 / 桌面滤镜、导出解包与双语完整性回归测试
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release

# 校验社区分类库结构、工坊 ID 与 SHA-256 清单摘要
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community

# 运行发布与社区收稿 Python 单元测试
python -m unittest discover -s tests -p "test_*.py"
```

### 2. （可选）编译原生桌面折射模块 `wall_glass.dll`

跳过此步骤不影响主程序编译与运行，云母、亚克力、柔焦模糊与内置液态玻璃仍可正常使用：

```powershell
# 详见 native/WallGlass/README.md
./native/WallGlass/Build.ps1
```

### 3. 构建标准安装程序与便携包

```powershell
# 一键发布自包含 Release x64、生成 Inno Setup 标准安装程序 WallArchivist-Setup-*-win-x64.exe 及便携 ZIP
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -BuildPortableZip

# 或仅手动发布自包含便携目录
dotnet publish WallArchivist/WallArchivist.csproj -c Release -r win-x64 --self-contained true `
  -p:Platform=x64 -p:PublishProfile= -p:WindowsAppSDKSelfContained=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish/win-x64
```

## AI Harness 协作与自助魔改

如果你平时在用 Claude Code、Codex、Antigravity、Cursor 或 DeepSeek 等本地 AI Harness，可以直接把仓库里的两类专用文档（安装包/便携包中也已随 `WallArchivist.exe` 同级附带同名 `.md`）交给它：

- **看图分类与补全 2025–2026 新角色/新作品**：默认直接把 [docs/AI-Classification.md](docs/AI-Classification.md) 和 [docs/AI-Classification-Tutorial.md](docs/AI-Classification-Tutorial.md) 交给本地多模态 AI，按 `WorkshopId` 只读本机规则与 Steam 原封面 `preview.*`（无需手动导出）并输出 `version: 1` 的 `patch.json` 回软件预览合并；仅在无本地文件权限的网页聊天中才需导出批次或 20 格预览拼图（若接入 DeepSeek API，请选用支持原生识图的 `deepseek-flash` / DeepSeek-V4.1-Flash，不要用纯文本 `deepseek-chat` 或 `deepseek-reasoner`）。
- **读懂架构、自己修 bug、加自定义功能**：直接把 [docs/AI-Developer-Guide.md](docs/AI-Developer-Guide.md) 交给本地 AI Harness，内含核心模块地图、本机数据目录安全规范、静态守卫红线与验证命令。

## 文档与参与贡献

- **文档导航**：[使用指南](docs/User-Guide.md) · [English User Guide](docs/User-Guide.en.md) · [分类与检索语法](docs/library-classification.md) · [AI 辅助补标签教程](docs/AI-Classification-Tutorial.md) · [AI 执行协议](docs/AI-Classification.md) · [AI 开发者指引](docs/AI-Developer-Guide.md) · [社区分类共建指南](docs/Community-Classification.md) · [更新日志](CHANGELOG.md)
- **问题反馈与代码提交**：欢迎通过 [GitHub Issues](https://github.com/cloverprof/wallpaper-collection-manager/issues) 反馈缺陷或建议，或提交 [Pull Request](https://github.com/cloverprof/wallpaper-collection-manager/pulls)。
- **贡献社区分类标签**：在应用内进入 **规则与数据 → 分享与贡献 → 导出社区分类贡献包** 生成仅含工坊 ID 与标签的精简包，经由 [分类投稿 Issue](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml)、邮件 [wallarchivist@163.com](mailto:wallarchivist@163.com) 或 PR 提交（请勿上传完整个人资料库）。

## 致谢与第三方开源许可

WallArchivist 以 [MIT 协议](LICENSE)开源，基于 SpacervalLam 的 [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock) 持续演进。衷心感谢以下开源项目、模型作者、标准与工具维护者（完整版本、模型 SHA-256 校验值与细节详见 **[docs/Attribution.md](docs/Attribution.md)**）：

| 项目 / 组件 | 作者 / 来源 | 作用说明 | 许可协议 |
| --- | --- | --- | --- |
| [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock) | SpacervalLam | 原始上游基础项目（完整保留原始版权与 MIT 声明） | MIT |
| [.NET 10 Runtime](https://github.com/dotnet/runtime) & `Microsoft.Extensions.DependencyInjection` (8.0.1) | .NET Foundation / Microsoft | 应用运行时、基础类库与依赖注入容器 | MIT |
| [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) (v1.8) & [Microsoft.Windows.SDK.BuildTools](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools) | Microsoft | 模块化原生桌面 UI 框架与 WinRT 构建投影工具 | MIT / Microsoft License |
| [Microsoft.Web.WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) (1.0.4370.26) | Microsoft | 网页壁纸高清渲染导出与 WinUI 传递依赖 | Microsoft WebView2 SDK License |
| [Microsoft.ML.OnnxRuntime](https://github.com/microsoft/onnxruntime) (1.22.0) | Microsoft | 纯 CPU 离线 ONNX 推理运行时 | MIT |
| [deepghs/anime_face_detection](https://huggingface.co/deepghs/anime_face_detection) (`face_detect_v1.4_n`) | DeepGHS | 内置离线二次元人脸与头部取景模型（`anime_face_v1.4_n.onnx`） | MIT |
| [OpenCV Zoo / face_detection_yunet](https://huggingface.co/opencv/face_detection_yunet) (`yunet_2023mar`) | Shiqi Yu / OpenCV | 内置离线写实人像与眼部关键点模型（`yunet_2023mar.onnx`） | MIT |
| [wkcn/TinyCLIP](https://github.com/wkcn/TinyCLIP) & [TinyCLIP-ViT-8M-ONNX](https://huggingface.co/onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX) | Microsoft / wkcn / onnx-community | 内置离线多模态视觉特征模型（`tinyclip_vit8m_uint8.onnx`）及预计算景色/画风向量库 | MIT |
| [RustyFiles `rf-glass`](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass) (v1.2.1) & `tomacco/amazing-glass` | Özer Güzel (`gelenmedya`) & Ivan Tomac | 可选原生实时桌面折射模块 `wall_glass.dll` 及其上游光学折射模型与预设 | MIT |
| 18 个传递 Rust Crates | Crossbeam / dtolnay / Microsoft `windows-rs` 等 | `wall_glass.dll` 编译依赖（`crossbeam-channel`、`crossbeam-utils`、`log`、`proc-macro2`、`quote`、`syn`、`unicode-ident` 与 11 个 `windows-*` crate，正文见 [`native/WallGlass/NOTICES.txt`](native/WallGlass/NOTICES.txt)） | MIT / Apache-2.0 / BSD-3-Clause / CC-BY-3.0 / Unicode |
| Oklab / OKLCH 色彩空间 | Björn Ottosson | 亮壁纸强调色与可读性数学转换（`OklchColorMath.cs`） | 公有领域（Public Domain） |
| [RePKG](https://github.com/notscuffed/repkg) & [RePKG.Neo](https://github.com/masterLazy/RePKG.Neo) | notscuffed / masterLazy | `.pkg`/`.mpkg` 与 `.tex` 二进制格式规范参考（本项目为洁净室纯 C# 独立实现） | MIT |
| QR Code Standard (ISO/IEC 18004) | ISO/IEC | 纯 C# 洁净室二维码编码器（`QrCodeEncoder.cs`，零外部二维码库） | 公开标准 |
| [FFmpeg (`ffmpeg` / `ffprobe`)](https://ffmpeg.org/) | FFmpeg Project | 不随包分发；用户本机 `PATH` 可选调用以加速视频导出抽帧（缺失时自动回退 Windows `MediaComposition`） | LGPL / GPL |
| [Inno Setup 6](https://github.com/jrsoftware/issrc) | Jordan Russell / Martijn Laan | Windows 标准安装程序（`WallArchivist-Setup-*-win-x64.exe`）构建工具 | Inno Setup License |
| [Rust Toolchain](https://github.com/rust-lang/rust) & [Python 3](https://www.python.org/) | Rust / PSF | 可选原生模块编译工具链与发布/社区自动化脚本（仅使用 Python 标准库） | MIT / Apache-2.0 / PSF |
| Windows 10/11 内置平台 API | Microsoft | Direct3D 11 (`d3d11.dll`)、DirectComposition (`dcomp.dll`)、HLSL (`d3dcompiler_47.dll`)、WIC、Windows OCR、`MediaComposition`、DPAPI (`crypt32.dll`)、Win32 `waveOut` (`winmm.dll`)、DWM | Windows 系统组件 |

- **内置视觉素材与图标归属**：内置应用图标与聚光灯导览探头形象参考《摇曳露营△》（*Laid-Back Camp*, Afro）中**志摩凛（Shima Rin）**的简笔图绘制；5 套内置主题中 4 张主题主图与 12 张肌理纹理（共 16 张 PNG）来源于项目提供方素材，`黑白留白`为纯色无图主题（详见 [docs/Attribution.md](docs/Attribution.md)）。
- **社区与创作者致谢**：感谢项目维护者与初始分类种子整理者（`cloverprof`）、所有为社区分类库添砖加瓦的贡献者，以及每一位创作优秀壁纸的 Steam 创意工坊作者。本项目在开发与工程验证过程中使用了 AI 辅助协作。
- **商标与非隶属声明**：Wallpaper Engine（Kristjan Skutta）、Steam 与 Steam Workshop（Valve Corporation）、Windows（Microsoft）及 Bilibili 均为各自权利人的商标或服务。WallArchivist 是独立的第三方开源工具，与上述平台或厂商无官方隶属关系。
