# WallArchivist 开源许可与第三方组件声明 (Licenses & Third-Party Attributions)

WallArchivist 是基于 MIT 许可发布的独立第三方开源项目，构建于 SpacervalLam 的 [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock) 之上，完整保留其原始版权声明与 [MIT License](../LICENSE)。

This document lists all open-source runtimes, bundled offline vision models, optional native rendering modules, format references, build/packaging tools, Windows platform APIs, and built-in visual assets used by WallArchivist.

## 1. 上游基础与核心运行库 (Upstream Foundation & .NET Runtime / Packages)

以下上游项目、微软运行时与 NuGet 组件随自包含发布包分发或用于构建，各自遵循其原始许可条款：

| 组件 / Component | 版本 / Version | 用途 / Role | 许可协议 / License |
| --- | --- | --- | --- |
| [SpacervalLam/wallpaperdock](https://github.com/SpacervalLam/wallpaperdock) | Upstream (Copyright © 2026 SpacervalLam) | 原始上游基础项目 / Original upstream foundation | MIT License |
| [.NET 10 Runtime](https://github.com/dotnet/runtime) | `net10.0-windows10.0.19041.0` | 应用运行时与基础类库 / Application runtime and BCL | MIT License |
| [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) | 1.8 (`Base`, `Foundation`, `InteractiveExperiences`, `WinUI`, `DWrite`, `Runtime`) | 桌面 UI 框架与系统材质（已裁剪未使用的 ML/AI/Widgets 模块）/ Desktop UI framework (unused ML/AI/Widgets trimmed) | MIT License / Microsoft Software License Terms |
| [Microsoft.Extensions.DependencyInjection](https://github.com/dotnet/runtime) | 8.0.1 | 依赖注入容器 / Dependency injection container | MIT License |
| [Microsoft.Windows.SDK.BuildTools](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools) | 10.0.28000.2957 | Windows WinRT 投影与构建工具 / WinRT projection & build tools | Microsoft Software License Terms |
| [Microsoft.Web.WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) | 1.0.4370.26 | 网页类型壁纸高清导出渲染及 WinUI 传递依赖 / Web wallpaper HD export & WinUI dependency | Microsoft WebView2 SDK License |
| [Microsoft.ML.OnnxRuntime](https://github.com/microsoft/onnxruntime) | 1.22.0 | 纯 CPU 离线 ONNX 推理运行时 / CPU-only offline ONNX inference runtime | MIT License |

## 2. 内置离线视觉模型与预计算向量库 (Bundled Offline Vision Models & Embedding Banks)

以下模型与特征库位于 `WallArchivist/Assets/Models/`，全部在本地 CPU 按需懒加载，并在空闲 18 秒后自动释放会话，静置时零常驻内存占用、零网络上传。

| 文件 / File | 大小（字节）/ Size | SHA-256 | 上游来源 / Upstream | 用途 / Role | 许可协议 / License |
| --- | ---: | --- | --- | --- | --- |
| `anime_face_v1.4_n.onnx` | 12,102,558 | `fd860b650a4377046842c3cd80d01b0b408bdfbdb4acee5759630f82c6ef04a9` | [deepghs/anime_face_detection](https://huggingface.co/deepghs/anime_face_detection) (`face_detect_v1.4_n`) | 二次元角色面部与头部取景定位 / Anime/2D face & head-safe framing | MIT License |
| `yunet_2023mar.onnx` | 232,589 | `8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4` | [OpenCV Zoo / opencv/face_detection_yunet](https://huggingface.co/opencv/face_detection_yunet) (Copyright © 2020 Shiqi Yu) | 写实人像检测与眼部关键点定位 / Human/3D face & eye-landmark framing | MIT License |
| `tinyclip_vit8m_uint8.onnx` | 24,281,512 | `10921310ddef06557ec1598d1260470a0a4db53f70ffe0deb60b946dcad6d27a` | [wkcn/TinyCLIP](https://github.com/wkcn/TinyCLIP) / [onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX](https://huggingface.co/onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX) | 离线多模态图像特征提取 / Offline image feature extraction | MIT License |
| `visual-scenery-bank.json` | 35,223 | `d040231c8387a2fab72ea0fd4c3ce7b50772d2203b9eaa57126389964fde3f7d` | 基于 TinyCLIP-ViT-8M 预计算（512 维 FP16，24 组景色向量）/ Precomputed FP16 scenery vectors | 离线本地景色初筛 / Offline local scenery pre-classification | MIT License |
| `visual-vibe-bank.json` | 38,210 | `28184467dc404b1fb7ea749dd4e76a89da6db6320228ab1243ef4b5c268280b6` | 基于 TinyCLIP-ViT-8M 预计算（512 维 FP16，12 组氛围 + 14 组场面画风向量）/ Precomputed FP16 mood & style vectors | 离线本地氛围与画风分类 / Offline mood & style classification | MIT License |
| `WorkshopAliasPack.json.gz` | 256,612 | `ba1793ede1c1537d6dff32b7914094395c8540505a11d84238389ca6789d222f` | 由 `scripts/build-alias-pack.py` 离线编译自 [DominikDoom/a1111-sd-webui-tagcomplete](https://github.com/DominikDoom/a1111-sd-webui-tagcomplete) (`tags/danbooru.csv`, MIT)、[ffdkj/ffdkj-Danbooru_Tag-Chinese-English-Translation-Table](https://github.com/ffdkj/ffdkj-Danbooru_Tag-Chinese-English-Translation-Table) (`tag.sqlite`, MIT)、[byzod/a1111-sd-webui-tagcomplete-CN](https://github.com/byzod/a1111-sd-webui-tagcomplete-CN) (`tags/Tags-zh-full-pack.csv`, MIT) 与 [bangumi-data/bangumi-data](https://github.com/bangumi-data/bangumi-data) (`dist/data.json`, CC BY 4.0) | 创意工坊离线多语言别名与作品→角色词典（首次搜索按需流式懒加载，冷启动零占用）/ Offline multilingual Workshop alias & Work→Character index (lazy-loaded on first search) | MIT License & CC BY 4.0 |

## 3. 可选原生折射模块、格式标准与构建工具 (Optional Native Module, Format Standards & Tooling)

| 项目 / Project | 来源 / Source | 用途与说明 / Role & Notes | 许可协议 / License |
| --- | --- | --- | --- |
| **RustyFiles `rf-glass`** (`wall_glass.dll`) | [gelenmedya/rustyfiles (`crates/rf-glass`, v1.2.1, pinned `b8cf0b58`)](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass) · Copyright © 2026 Özer Güzel | 可选的 Windows 实时桌面折射原生模块（默认关闭）。完整许可正文与 18 个传递 Rust crate 依赖见 [`native/WallGlass/NOTICES.txt`](../native/WallGlass/NOTICES.txt) 与随包分发的 `WallGlass-NOTICES.txt` | MIT License |
| **amazing-glass** | `tomacco/amazing-glass` (Ivan Tomac, 2026) | `rf-glass` 所致谢的上游光学折射模型与预设参考 / Upstream optical refraction model & presets acknowledged by `rf-glass` | MIT License |
| **18 个传递 Rust Crates** | `crossbeam-channel` 0.5.17, `crossbeam-utils` 0.8.23, `log` 0.4.35, `proc-macro2` 1.0.107, `quote` 1.0.47, `syn` 2.0.119, `unicode-ident` 1.0.27, 以及 11 个 Microsoft `windows-rs` crate (`windows` 0.62.2 等) | `wall_glass.dll` 编译依赖，完整声明见 [`native/WallGlass/NOTICES.txt`](../native/WallGlass/NOTICES.txt) | MIT / Apache-2.0 / BSD-3-Clause / CC-BY-3.0 / Unicode |
| **Oklab / OKLCH Color Space** | Björn Ottosson ([bottosson.github.io](https://bottosson.github.io/posts/oklab/)) | 亮壁纸柔和强调色与可读性色彩转换（`WallArchivist/Services/OklchColorMath.cs`） / Light-wallpaper accent & readability color math | Public Domain |
| **RePKG** & **RePKG.Neo** | [notscuffed/repkg](https://github.com/notscuffed/repkg) / [masterLazy/RePKG.Neo](https://github.com/masterLazy/RePKG.Neo) | 格式规范参考。`WallArchivist/Services/PkgTexUnpacker.cs` 为独立洁净室纯 C# 实现，零外部可执行文件依赖，其 `.pkg`/`.mpkg`（`PKGV0001`–`PKGV0022`）及 `.tex`（`TEXV`/`TEXI`/`TEXB` v1–v4、DXT1/3/5、RGBA8888/RG88/R8、LZ4 与内嵌容器）结构定义参考上述公开文档 | MIT License |
| **QR Code Standard (ISO/IEC 18004)** | ISO/IEC 18004 | `WallArchivist/Services/QrCodeEncoder.cs` 为零外部依赖的洁净室纯 C# 二维码编码实现 / Clean-room pure C# QR encoder with zero external QR library | Public Standard |
| **FFmpeg (`ffmpeg` / `ffprobe`)** | [ffmpeg.org](https://ffmpeg.org/) | **不随包分发**。仅在用户本机 `PATH` 中存在时由高清导出器可选调用以加速视频壁纸定位与抽帧，缺失时自动回退至 Windows 内置 `MediaComposition` / Not bundled; optionally invoked on user `PATH` for fast-seek video export with inbox `MediaComposition` fallback | LGPL / GPL |
| **Inno Setup 6** | [jrsoftware/issrc](https://github.com/jrsoftware/issrc) | Windows 标准安装程序（`WallArchivist-Setup-*-win-x64.exe`）打包编译工具（`installer/WallArchivist.iss`） | Inno Setup License |
| **Rust Toolchain** | [rust-lang/rust](https://github.com/rust-lang/rust) | 可选构建期工具链，用于编译 `native/WallGlass/Build.ps1` / Optional build-time toolchain for `wall_glass.dll` | MIT / Apache-2.0 |
| **Python 3 Standard Library** | [python.org](https://www.python.org/) | 发布同步、社区投稿与离线别名词典编译脚本（`scripts/fetch-community-mail.py`、`scripts/sync-quark-release.py`、`scripts/build-alias-pack.py`），零第三方 pip 依赖 / Release, community, and offline alias-pack compiler scripts (stdlib only) | PSF License |

## 4. Windows 内置平台 API 与生态集成 (Windows Inbox APIs & Ecosystem Integrations)

- **Windows 10/11 内置平台 API**：本项目直接通过纯 C# P/Invoke 或 WinRT 调用 Windows 系统内置组件，不附带额外重量级运行时，包括 **Direct3D 11** (`d3d11.dll`)、**DirectComposition** (`dcomp.dll`)、**HLSL 着色器编译器** (`d3dcompiler_47.dll`)、**Windows Imaging Component (WIC)**、**Windows.Media.Ocr**、**Windows.Media.Editing.MediaComposition**、**Windows DPAPI** (`crypt32.dll`)、**Win32 `waveOut`** (`winmm.dll`) 及 **Desktop Window Manager** (`dwmapi.dll`)。
- **第三方生态集成（无官方隶属关系 / Independent Third-Party Tool）**：
  - **Wallpaper Engine** (Kristjan Skutta)：CLI 控制、`config.json` / `project.json` 结构、内置 LUT 目录、`WallpaperEngineOverride.jpg` 静态图同步及独立场景窗口渲染捕获。侧栏快捷按钮图标为运行时优先通过 `PrivateExtractIconsW`、回退 `SHGetFileInfoW` 从用户本机已安装的 `wallpaper64.exe` / `wallpaper32.exe` / `launcher.exe` 动态提取（`WallArchivist/Services/ExecutableIconExtractor.cs`），仓库与安装包均不附带第三方图标素材。
  - **Steam & Steam Workshop** (Valve Corporation)：本地创意工坊目录扫描、在线检索、合集与收藏解析及订阅管理。`ISteamUGC` 接口仅在运行时动态加载用户本机已安装的 Wallpaper Engine 目录下的 `bin\steam_api64.dll`（不随包分发 Steamworks SDK 二进制）与本地 Steam 客户端通信；可选的 Steam Web API（`api.steampowered.com`）密钥由用户自行提供，仅通过 Windows DPAPI `CurrentUser` 作用域加密保存于本地（`workshop.webapi-key.dpapi`）。
  - **Steamcommunity 302**（羽翼城 / Dogfight360）：仅在创意工坊网络或图片 CDN 异常诊断提示中提供官方博客参考外链 [`https://www.dogfight360.com/blog/18682/`](https://www.dogfight360.com/blog/18682/)，不内嵌、不随包分发任何第三方二进制。
  - **Bilibili**：经用户主动授权的扫码登录、稍后再看与公开收藏夹 API 调用，用于壁纸条目检索与核对。
  - **Bangumi 番组计划 (`api.bgm.tv`)** 与 **AniList (`graphql.anilist.co`)**：仅在用户启用创意工坊在线别名与角色联想且离线词典未精确命中时按需发起的无密钥公开只读查询（受本地有界 LRU 内存缓存、3.5 秒超时与 429 熔断保护，不附带、不重新分发原始数据库转储）。
  - Steam、Steam Workshop、Wallpaper Engine、Windows、Bilibili 以及各动漫/游戏作品名称与商标均归各自权利人所有。WallArchivist 为独立的第三方社区工具，与上述平台或厂商无官方隶属关系。

## 5. 内置视觉素材、主题资源与社区贡献 (Bundled Visual Assets & Community Credits)

- **主题图集**（`WallArchivist/Assets/Themes/`，共 16 张 PNG）：
  - **东京晨雾**（`Tokyo.png`）、**荒原湖畔**（`Moor.png`）、**蓝晶光轨**（`Prism.png`）、**鎏金画廊**（`Orbit.png`）及 12 张配套肌理纹理（`Beacon.png`、`Dust.png`、`Fabric.png`、`Facet.png`、`Flare.png`、`Gold.png`、`Grate.png`、`Horizon.png`、`Lamp.png`、`Lights.png`、`Rail.png`、`Towers.png`）：使用项目提供方提供的壁纸画面局部与纹理。
  - **黑白留白**：使用纯色主题，不含背景图像。
- **内置应用图标与导览角色头像**（`WallArchivist/Assets/Icons/`）：
  - 内置头像与聚光灯导览探头形象参考《摇曳露营△》（*Laid-Back Camp*, Afro）中**志摩凛（Shima Rin）**的简笔图制作；主窗口与小尺寸图标使用各自优化的矢量轮廓（`WallArchivist.svg` / `WallArchivistCompact.svg`）。
  - 本项目的代码开源许可不改变任何原作、角色、图像或商标的原有权利归属。
- **维护者、社区分类贡献者与创意工坊作者**：
  - 感谢项目维护者与初始社区分类库种子整理者（`cloverprof`）、为 [社区分类库](../community/manifest.json) 贡献标签的全体社区成员，以及每一位创作优秀壁纸的 Steam 创意工坊作者。社区分类库仅包含结构化标签词典与工坊 ID 映射，不包含任何用户的壁纸媒体文件。
  - 本项目在开发、测试与文档整理过程中采用了 AI 辅助工程协作。
