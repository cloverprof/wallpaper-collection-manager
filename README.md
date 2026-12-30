<div align="center">

<img src="WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />

# WallArchivist

**面向 Windows 的开源 Wallpaper Engine 壁纸库管理、跨语种检索、桌面滤镜与高清导出工具**

[![Latest Release](https://img.shields.io/github/v/release/cloverprof/wallpaper-collection-manager?display_name=tag&label=Release&color=2563eb)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-16a34a.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0284c7.svg)](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
[![Stack](https://img.shields.io/badge/.NET%2010%20%7C%20WinUI%203-512bd4.svg)](WallArchivist/WallArchivist.csproj)
[![Offline & Local](https://img.shields.io/badge/Privacy-Local%20%26%20Offline-475569.svg)](docs/Attribution.md)

[下载最新版本 (GitHub)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [夸克网盘镜像](https://pan.quark.cn/s/12e0425b6c56) · [使用指南](docs/User-Guide.md) · [更新日志](CHANGELOG.md) · [English](docs/README.en.md) · [功能演示视频 (Bilibili)](https://www.bilibili.com/video/BV1K8C1zaEb5/)

<br />

![WallArchivist v1.4.0：面向 Windows 的 Wallpaper Engine 壁纸库管理、内置创意工坊浏览、1:1 液态玻璃画廊、B 站导入与桌面 GPU 氛围滤镜工作台](docs/media/v10-hero-concept.png)

</div>

## 简介

Wallpaper Engine 订阅到几百上千张以后，靠工坊标题和文件夹找图会越来越费劲。**WallArchivist** 是基于 `.NET 10` 与 `WinUI 3` 编写的开源 Windows 桌面工具，默认本地离线运行，不移动也不修改任何原始工坊文件。

它把日常壁纸整理收拢到一套轻量的桌面工作台里：

- **分类与跨语种检索**：14 维自由组合目录（含 14 类离线物体元素识别）、2,199 条开箱社区规则 + 1,720 条物体精选包、本地 ONNX 视觉筛选，以及支持中/英/日/罗马音自动展开的 Search v2 多词检索。
- **发现与批量导入**：内置三通道 Steam 创意工坊浏览器、B 站收藏与稍后再看并发导入工作台，以及 `Ctrl+V` 截图离线 OCR 批量找图。
- **构图调校与桌面滤镜**：4 标签液态玻璃调校面板与原生 D3D11 桌面 GPU 氛围滤镜，静态滤镜零常驻显卡占用。
- **导出、统计与备份**：四类型最高 4K 高清合成导出、内置纯 C# PKG/TEX 解包器、双时钟使用统计、体检维护与三层个人数据备份。

## 快速下载与安装

> **运行前提**：Windows 10 (1809+) 或 Windows 11 x64，并已通过 Steam 安装 Wallpaper Engine。发布包已自包含 `.NET 10` 与精简版 `Windows App SDK 1.8` 运行时（裁剪约 46 MB 未使用模块，不含 `DirectML.dll`），无需额外安装运行环境。

| 分发形式 | 文件名 | 特点与适用场景 |
| --- | --- | --- |
| **标准安装版（推荐）** | `WallArchivist-Setup-1.4.0-win-x64.exe` | 基于 Inno Setup 6 构建，默认安装至当前用户目录，**无需 UAC 权限**；升级或卸载不触碰个人资料与自动备份。 |
| **便携免安装版** | `WallArchivist-1.4.0-win-x64.zip` | 解压至任意可写目录运行 `WallArchivist.exe`；支持 `--windowed`、`--fullscreen`、`--tray-start` 与 `--profile "<目录>"`。 |

- **GitHub Releases（官方主站）**：[Latest Release](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
- **夸克网盘（国内镜像，无需提取码）**：[https://pan.quark.cn/s/12e0425b6c56](https://pan.quark.cn/s/12e0425b6c56)
- **应用内无损更新**：自动区分安装版与便携版，更新前校验 `.sha256` 摘要并保留回滚保护，完整保留 `%LOCALAPPDATA%\WallArchivist` 内的个人配置。

首次启动提供默认调校的玻璃观感与桌面壁纸跟随（不覆盖已有配置），支持边缘侧栏与标准窗口一键切换。全部 9 个核心窗口均内置聚光灯导览，首次点关闭时询问最小化到托盘或直接退出，在 **设置 → 语言** 中可切换简体中文与 English。

## 配套能力对比

| 能力维度 | 原生 Wallpaper Engine | WallArchivist v1.4.0 |
| --- | --- | --- |
| **组织与跨语种检索** | 按工坊标题与手动文件夹组织 | **14 维组合下钻** + Search v2 多词与中/英/日/罗马音联想，内置 2,199 条社区规则 + 1,720 条物体包、分层置顶与 4 档本地分级 |
| **创意工坊浏览** | Steam 客户端内分页浏览 | **内置三通道工坊浏览器**，支持跨语种搜图、三态标签排除、悬停一键订阅、页内隐藏统计与紧凑下载队列气泡 |
| **构图与桌面滤镜** | 单壁纸原生属性与位置调整 | **4 标签玻璃工作台**，配 3.5px 精密滑块、25 款注释 LUT 与零依赖桌面 GPU 氛围滤镜（静态 0% GPU） |
| **外部发现与导入** | 靠链接逐条手动订阅 | **B 站 V3 并发导入工作台**（自动续传、封面比对、合集拆解）+ `Ctrl+V` 截图离线 OCR 批量找图 |
| **离线视觉筛选** | 以元数据与人工标签为主 | **6 个内置本地视觉资产**（约 35.0 MB，含 `TinyCLIP-ViT-8M`），按需筛选色调、明暗、繁简、画风与 14 类物体元素，空闲 18 秒自动卸载 |
| **高清导出与解包** | 聚焦桌面渲染，解包常配 RePKG | **Image / Video / Scene / Web 四类 4K 导出**，内置零外部依赖的纯 C# PKG/TEX 解包器 |
| **统计、体检与备份** | 基础列表与播放列表 | **双时钟统计 + 秒级体检**、相似壁纸查重、合并双页签播单与 39 项三层校验备份 |
| **隐私与内存占用** | 常规桌面渲染 | **默认 100% 本地离线**，凭据 DPAPI 加密，6 扇副窗非破坏性复用，W9 压测 **7/7 全绿**（冷启 `16.65 MB`、`-5.5` 句柄/轮、`0` 崩溃） |

## 核心功能

### 1. 14 维分类、Search v2 跨语种检索与标签整理

- **14 维自由组合目录**：双栏分类菜单涵盖 **9 项语义维度**（作品、角色、作者、类型、景色、工坊原标签、原有喜好、标题关键词、自定义标签）与 **5 项离线视觉维度**（色调、明暗、繁简、画风、物体元素）。任意维度可逐层下钻，单子节点自动展平，不复制原始文件。
- **Search v2 多词与跨语种联想**：同时覆盖**内置创意工坊浏览器**与**本地壁纸库**。支持多关键词空格 `AND`、`OR`（`|`）、`"精确短语"`与 `-排除` 组合查询；内置 `258 KB` 压缩离线别名包（覆盖 `1,800` 作品 / `6,500` 角色，本地热路径 `0 B` 分配），自动将中文、英文、日文假名与罗马音展开为跨语种变体，工坊支持持久化「自动并搜别名」开关与一键联想条。
- **开箱社区分类库（`v2026.12.30.9`）**：随包内置经 SHA-256 校验的 [社区分类库](community/manifest.json) 与配套 `CommunityObjectPack.json`（1,720 条 14 类物体精选），遵循 **手动编辑 > 本地识别 > 社区包 > 离线 ONNX** 优先级，支持只升不降在线更新与脱敏贡献导出；「按作品」视图可按需隐藏或显示 7 个 `topic-*` 泛题材夹：

  | 作品 | 角色 | 景色主题 | 已归类工坊 ID | 物体元素精选 |
  | :---: | :---: | :---: | :---: | :---: |
  | **182**（含 7 个泛题材） | **996** | **31** | **2,199** | **1,720**（14 类） |

- **1:1 完整封面与 4 种无黑底卡片**：默认 `1:1` 完整封面，支持切换比例（`1:1` / `4:3` / `16:9`）、密度（紧凑 / 标准 / 大图）与 4 种无黑底排布（**题注**、**磨砂叠加**、**极净叠加**、**纯图**）。「极净叠加」用纯白字配硬件字形阴影去遮罩；封面轮换提供 6 种阵列动效与 5 档时长预设，低占用模式自动暂停。
- **本地 ONNX 视觉分类、14 类物体识别与人脸取景**：随包内置 3 个 CPU ONNX 模型（含 `TinyCLIP-ViT-8M`）与 3 组预计算向量库（总计约 35.0 MB，无 `DirectML.dll`），零 Python 依赖，空闲 **18 秒**后自动卸载释放内存：
  - **视觉色调（12）**：蓝调、青蓝、红调、粉调、暖橙、金黄、绿调、紫调、黑白、素白、多彩、未分类
  - **明暗度（3）**：暗色、中性、明亮
  - **画面繁简（3）**：简洁、适中、丰富
  - **场面与画风（14 + 未分类）**：大场面、人物特写、双人与群像、厚涂插画、二次元插画、科幻机甲、古风、奇幻、写实摄影、极简、像素风、暗黑、城市街景、自然风景、未分类
  - **物体元素（14 类）**：建筑、天空、植物、雨伞、载具、动物等 14 类常见视觉元素，支持多标签检索与标签整理直扫
- **统一壁纸集与层级独立多置顶**：侧栏按 **置顶（`Ctrl+1..9`）→ 多级手动集 → 动态智能集** 三段排布，筛选条件可一键「保存为智能集」或「复制为手动集」。每个视图与子目录支持独立多置顶与调序，卡片右上角仅留无底微缩图钉图标。
- **4 档本地精细分级与公共场合模式**：本地分级统一为 **全年龄 / 轻度 / 大尺度 / R-18**（另含未分级）。按 `Ctrl+Shift+G` 或从托盘右键可一键开启「公共场合模式」，同步过滤主画廊、播单、工坊浏览器与随机抽卡盘；手动分级始终优先，绝不凭封面自动降级工坊原标内容。
- **快速标签整理双模式**：侧栏「标签整理」覆盖分级、画风、作品角色、景色、物体元素、自定义标签与壁纸集 7 个维度，支持 **多选赋标** 与 **画笔点刷**（`1–9` 快捷键）。修改后不再匹配当前筛选的卡片先半透明暂留原位防列表跳动，全程接入 20 步 `Ctrl+Z` 撤销栈。
- **日常浏览与快览体验**：主画廊悬停卡片按 `Space` 展开全比例液态玻璃快览，按 `Ctrl+Shift+B` 回到上一张壁纸；支持吸顶折叠顶栏、三级组合排序、单行自适应批量栏与本地 AI 原图分类导入（见 [AI 分类上手教程](docs/AI-Classification-Tutorial.md)）。

![WallArchivist v1.4.0 主画廊：深色实时液态玻璃、1:1 完整封面、整数排版与左侧栏 Wallpaper Engine 快捷入口](docs/media/v10-main-gallery.png)

<details>
<summary>展开查看常用结构化检索语法与快捷键</summary>

| 检索示例 / 快捷键 | 说明 |
| --- | --- |
| `Ctrl+F` / `Ctrl+K` | 聚焦搜索框，回车提交为独立筛选标签并清空草稿（词前加 `-` 如 `-横屏` 排除，`|` 表示或）；支持中/英/日/罗马音联想、直贴工坊 URL/ID、语音检索与 `?` 语法助手 |
| `作品:战双帕弥什 角色:丽芙 类型:视频 大小:<16m` | 组合作品、角色、类型与体积筛选（同样支持英文前缀 `work:` / `char:` / `type:` / `size:`） |
| `色调:蓝调 明暗:暗色 画风:二次元插画 -r18` | 组合视觉 V2 筛选与排除条件（英文前缀 `tone:` / `brightness:` / `complexity:` / `style:`） |
| `is:unclassified` / `is:fav` | 筛选未归类作品或已在 Wallpaper Engine 中收藏的壁纸 |
| `Space` / `Ctrl+Shift+B` | 主画廊按 `Space` 展开全比例快览（`←`/`→`/滚轮切换、`Enter` 应用）；按 `Ctrl+Shift+B` 回到上一张壁纸 |
| `Ctrl+Shift+R` / `Ctrl+Shift+G` | 当前筛选内无重复随机换图；`Ctrl+Shift+G`（或托盘菜单）一键开关公共场合模式 |
| `Alt+↑` / `Backspace` / `Alt+←` `Alt+→` | 返回上级目录与浏览历史前进/后退 |
| `Ctrl+Z` / `F1` (`Ctrl+/`) / `Esc` | 撤销最近整理操作（20 步栈）；在主窗与全部 7 个副窗按 `F1` 打开本窗快捷键速查；逐层关闭浮层 |

完整规则见 [分类与进阶检索语法](docs/library-classification.md#3-进阶检索语法)。

</details>

### 2. 壁纸配置工作台 V2 与桌面 GPU 氛围滤镜

- **4 标签通透工作台与草稿保护**：将调校项分为 **构图 / 调色 / 氛围 / 属性** 四区，浮窗支持 **55%–100%** 透明度调节，并可在悬浮窗与右侧停靠间切换。编辑非当前桌面壁纸时自动存为草稿，点「应用到桌面」才切换。
- **3.5px 精密滑块与拖拽窥视桌面**：全工作台滑块采用 3.5px 低眩光色域轨与等宽对齐数字，支持单击数值直接输入、`Shift` 精细微调与双击复位；悬浮拖动任意推子时自动隐去遮挡面板，方便直接看桌面效果。
- **多比例显示器取景画布**：准确映射 16:10、16:9、带鱼屏与任务栏区域，支持磁吸参考线、`0.5%` 微调、水平翻转及 **5 项智能适配**（居中填满、贴顶、贴底、避任务栏、ONNX 人脸居中）。
- **25 款注释 LUT 与原生调色**：收录 Wallpaper Engine 全部 25 款内置 LUT 的中英说明与 8 大色系分组，配合亮度、对比度、饱和度、色相、暗部影调曲线与 LUT 混合强度调节。
- **原生 D3D11 / DirectComposition 桌面 GPU 氛围滤镜**：
  - **零外部依赖与安全桌面层**：纯系统 Direct3D 11 / DirectComposition 渲染，置于 Wallpaper Engine 之上、桌面图标之下，兼容传统 Win10/11 与 Windows 11 24H2 桌面层级。
  - **7 套预设与 10 项主推子**：内置 `35mm 胶片`、`清晨薄雾`、`冷调雨夜`、`深夜护眼`、`复古显像管`、`Amadeus 终端`（动态闪烁扫描线）与 `日系空气感`，支持色温、色调、暗角、胶片颗粒、扫描线、飘雾与微尘调节。
  - **功耗保护与配方复用**：静态配置仅渲染 1 帧，**稳态 GPU 占用 0.0%**；锁屏、息屏、全屏游戏或前景窗口遮挡时自动暂停。支持保存命名配方、JSON/Base64 分享以及按范围批量应用。

![Wallpaper Engine 配置工作台 V2：4 标签通透工作区、已启用原生桌面 GPU 氛围滤镜与 3.5px 精密滑块](docs/media/v10-studio-gpu-fx.png)

### 3. 内置创意工坊浏览器、B 站导入与截图批量找图

- **独立液态玻璃创意工坊浏览器**：
  - **三通道查询与 Search v2 跨语种检索**：整合 Steam 原生接口、Web 解析与可选 Steam Web API Key（DPAPI 加密保存），输入中文作品或角色名即可自动展开多语种关键词并发召回。
  - **三态标签筛选与预设记忆**：支持题材/特性标签 **包含 / 排除**、分辨率、Steam 官方 3 档年龄分级、体积上限与 10 种排序，支持自定义预设条与筛选记忆（永不保存搜索词、R-18 勾选或 API Key）。
  - **1:1 封面与 380 DIP 下载队列气泡**：默认 1:1 铺满封面、悬停一键订阅/应用与舒适/紧凑密度切换；下载进度收拢至顶栏 380 DIP 气泡不挤占视口，支持动图悬停播放与合集批量补订。
  - **统一 `WA-*` 诊断码**：对 Steam 客户端、WE、工坊网络与 CDN 异常提供可读报错卡片与脱敏诊断复制，并附带网络排障提示。

![内置创意工坊浏览器：独立液态玻璃窗口、Search v2 跨语种自动并搜别名条、三态标签筛选与 1:1 封面网格](docs/media/v10-workshop-browser.png)

- **B 站收藏与稍后再看导入工作台 V3**：
  - **扫码登录与离线桥接双模式**：纯 C# 二维码扫码读取「稍后再看」与所选「收藏夹」（Cookie 由 DPAPI 加密，不进备份与日志）；不登录也可导出待识别 JSON 交给外部 AI 补全再导入。
  - **并发检索与双向局部封面比对**：8–10 路并发拉取工坊候选与完整视频简介/置顶评论，自动落盘断点并支持重开续传，结合多尺度双向封面比对过滤低相关噪音。
  - **8 个直白分组与轻弧滚轮**：左侧按 **可订阅 / 已在库中 / 需要确认 / 仅网盘链接 / 壁纸合集 / 没找到壁纸 / 其他视频 / 操作记录** 清晰分流，配 9 槽轻弧滚轮与零闪白缩略图缓存。
  - **无翻页网格、`Space` 放大对比与占用抽屉**：右侧直接平铺所有候选，按 `Space` 展开 `1×–4×` 高清放大对比；壁纸合集按 `4×2` 网格排布并支持切换其他版本；底栏汇总类型占比与预估占用，点击抽屉可按条定位、移除与完整撤回，扫描全程严格只读。
- **截图批量找图与批量链接订阅**：在主窗口空白处或工坊「从截图找壁纸」按 `Ctrl+V` 粘贴截图（或拖入图片），本地离线拆卡并用 Windows OCR 识别标题与 ID，核对后再联网匹配工坊封面（原始截图不上传）。

![B 站 V3 导入工作台：9 槽轻弧滚轮、8 个直白分组、无翻页候选网格与底部占用明细抽屉](docs/media/v10-bilibili-import.png)

### 4. 高清合成导出与纯 C# PKG/TEX 解包器

- **四类型高清壁纸导出**：支持 **Image**、**Video**、**Scene** 与 **Web** 壁纸按 `原始分辨率`、`1080p`、`1440p`、`4K` 或最高 `16384 px` 导出为 PNG / JPEG / WebP，并自动记忆目录与导出偏好：
  - **视频**：检测本机 `ffmpeg` / `ffprobe` 快速抽帧，缺失时自动回退 Windows `MediaComposition`，附带胶片时间轴帧条选帧。
  - **场景**：启动独立隔离的 Wallpaper Engine 渲染窗捕获完整着色器画面，不改当前桌面与 WE 配置。
  - **网页**：解析本地入口并通过 WebView2 直接渲染静态帧。
- **内置纯 C# PKG/TEX 解包器**：零 `RePKG.exe` 依赖，流式解析 `.pkg`/`.mpkg` 并解码 `.tex`（覆盖 `DXT1/3/5`、`RGBA8888/RG88/R8`、LZ4 块及内嵌常见图片/视频容器），支持按类别筛选、4K 贴图预览与一键导出 PNG。

![高清壁纸导出与纯 C# PKG/TEX 解包器：实时高清预览画面、视频帧条与整数等宽参数面板](docs/media/v10-hd-export.png)

### 5. 自适应液态玻璃、主题预设与 OKLCH 可读性

- **5 种窗口材质与全副窗真液态玻璃**：支持纯色、云母、亚克力、柔焦模糊与液态玻璃，x64 包附带可选本机 GPU 实时折射模块（`wall_glass.dll`，默认关闭）。全部独立副窗已接入统一玻璃材质与单槽位平滑让渡，严格遵循深色 `surface = 0` 全透明与浅色雾化可读性。
- **5 套内置主题与自定义主题预设**：提供 5 套内置主题（`黑白留白`、`东京晨雾`、`荒原湖畔`、`蓝晶光轨`、`鎏金画廊`）与最多 200 套命名自定义预设；开启「跟随桌面壁纸」可同步 WE 桌面背景，并通过冷启动锚点消除旧配图闪屏。
- **三区自适应文字可读性与整数排版**：独立采样顶部横幅、左侧栏与主内容区亮度，亮壁纸自动启用 OKLCH 柔和强调色与硬件字形阴影；全站采用整数阶梯字号、CJK 安全行高与等宽对齐计数器。
- **大画布人脸裁剪与可选合成音效**：支持横幅与侧栏分别框选缩放及一键双 ONNX 人脸取景；内置 5 套基于 Win32 `waveOut` 的可选合成 UI 音效（空闲 12 秒自动释放句柄）。

![浅色通透模式主界面：亮色自适应文字可读性、主题配色与清爽卡片浏览](docs/media/v10-light-mode.png)

### 6. 随机选图卡组、使用统计与三层数据保险箱

- **随机选图卡组**：支持当前筛选、全库或自定义多维抽选池，按 3 / 6 / 9 / 12 或 1–48 张固定 16:9 比例发牌，支持图钉锁定重摇（`Space` / `R`）、未用优先加权与 **1v1 快速 PK**。
- **双时钟使用统计**：以工坊 ID 为持久主键，同时记录**亮屏有效时长**（息屏/锁屏自动暂停）与**跨重启挂图跨度**，支持热度、时长、跨度与切换次数多维排行。
- **三层个人数据防丢保险箱**：
  - **本地自动备份**：在 `%LOCALAPPDATA%\WallArchivist\AutoBackup\` 保留最新快照与近 7 天每日快照。
  - **单文件校验归档**：打包 39 项个人配置、规则、物体识别索引、壁纸集、置顶、滤镜配方与主题预设底图（排除缓存与凭据），支持 SHA-256 校验、导入前自动回滚快照与智能合并/覆盖双模式。
  - **云盘目录镜像**：可自动镜像到本机 OneDrive / 夸克 / 坚果云 / iCloud Drive 同步目录。
- **壁纸库维护套件**：包含独立**相似壁纸对比窗**（WIC/SIMD 秒级查重、分辨率/体积优势高亮与退订其余）、使用统计内置**维护与体检**页签（秒级并行扫描与孤立配置安全清理）、合并双页签播放列表以及壁纸分享包。

![随机选图卡组：固定 16:9 比例卡片、多维自定义抽选池、锁定重摇与 1v1 PK](docs/media/v10-random-deck.png)

![双时钟使用统计总览与排行仪表盘：等宽 KPI 指标卡、实时挂图记录与三层个人数据防丢保险箱](docs/media/v10-usage-stats.png)

### 7. 全 9 窗口聚光灯导览与桌面常驻体验

- **探头角色聚光灯导览**：镂空遮罩高亮控件并保持可交互，覆盖全部 9 个核心窗口（共 38 步），未启动时零视觉驻留；主窗可从设置菜单重启，8 个子窗口右上角均带 `?` 入口。
- **跨重启完整会话恢复**：自动防抖保存窗口/侧栏/全屏形态、尺寸位置、当前分区、目录路径、筛选排序、选中壁纸集与滚动位置，重启后无缝衔接。
- **免 UAC 开机自启与增强托盘**：开启「随 Windows 启动」仅写入当前用户注册表并附加 `--tray-start`；右键托盘可直达随机换图、公共场合模式、暂停/恢复桌面滤镜与边缘停靠切换，全部 7 个独立副窗均支持按 **`F1`** 查看快捷键。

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

- **默认完全离线**：浏览、14 维分类、Search v2 本地别名展开、视觉离线分析、人脸取景、桌面 GPU 滤镜、截图 OCR 与 PKG/TEX 解包全部在本机完成，仅在用户主动操作时才联网。
- **凭据隔离与脱敏诊断**：B 站会话 Cookie 与 Steam Web API Key 均经 Windows DPAPI 加密保存，永不进入备份、贡献包或日志；导出的诊断报告自动脱敏用户名与本机路径。
- **零破坏与原子写入**：个人 JSON 配置与 Wallpaper Engine 配置差异写入均走原子替换并保留 `.previous` 备份，异常退出可自动自愈，常规整理不改动任何原始壁纸文件。
- **低内存与 7/7 长稳验证**：采用并行冷启动、流式 JSON 解析与主动工作集回收；ONNX 模型空闲 18 秒卸载，音效句柄空闲 12 秒释放，6 扇重型副窗统一采用非破坏性 DComp/LiveGlass 休眠复用。在 3 轮全副窗复开压测（W9）中实现 **7/7 门禁全绿**：冷启工作集 `16.65 MB`、复用静置 `60.63 MB`、每轮私有内存 `-2.68 MB/轮`、内核句柄 **`-5.5/轮`**（`Composition 63→63` 零增长）、`0.55 s` 干净退出、`0` 崩溃。
- **工程验证与原生崩溃加固**：Release x64 零警告编译，配套 C# 回归检查、社区规则校验工具与 Python 单元测试；修复 Windows 11 WinRT WIC 异步取消路径原生访问冲突与工坊快速重开 `RO_E_CLOSED` 竞态，并在非打包 WinUI 3 关闭路径落实重入与图像流保护。

## 从源码构建与验证

构建环境需要 **Windows 10/11 x64**、**.NET 10 SDK**、**Windows SDK** 与 **Python 3**（可选：打包安装程序需 **Inno Setup 6**；编译原生桌面折射模块需 **Rust 工具链**）。

### 1. 运行自动化测试与校验

```powershell
# 运行 C# 核心分类、Search v2、视觉检索、Studio V2 / 桌面滤镜、导出解包与双语完整性回归测试
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release

# 校验社区分类库结构、工坊 ID 与 SHA-256 清单摘要
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community

# 运行发布、别名包与社区收稿 Python 单元测试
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

如果你平时在用 Claude Code、Codex、Antigravity、Cursor 或 DeepSeek 等本地 AI Harness，可以直接把仓库里的两类专用文档（发布包中也随 `WallArchivist.exe` 同级附带）交给它：

- **看图分类与补全 2025–2026 新角色/新作品**：直接把 [docs/AI-Classification.md](docs/AI-Classification.md) 与 [docs/AI-Classification-Tutorial.md](docs/AI-Classification-Tutorial.md) 交给本地多模态 AI，按工坊 ID 只读本机规则与封面并输出补丁 JSON 回软件预览合并；无本地权限的网页聊天可导出 20 格拼图兜底。
- **读懂架构、修 bug 或加自定义功能**：直接把 [docs/AI-Developer-Guide.md](docs/AI-Developer-Guide.md) 交给本地 AI Harness，内含模块地图、本机数据目录规范、静态守卫红线与验证命令。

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
