# WallArchivist 开源许可与第三方组件声明

WallArchivist 是基于 MIT 许可发布的独立第三方开源项目，构建于 SpacervalLam 的 [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock) 之上，保留其原始版权声明与 [MIT License](../LICENSE)。

本文档记录项目所使用的开源基础库、离线视觉模型、可选原生渲染模块、文件格式规范参考、打包工具及内置图形资源的来源与许可信息。

---

## 1. 核心框架与运行库

以下微软与开源组件随自包含发布包分发，各自遵循其原始许可条款：

| 组件 | 版本 | 用途 | 许可协议 |
| --- | --- | --- | --- |
| [.NET 10 Runtime](https://github.com/dotnet/runtime) | 10.0 (`net10.0-windows10.0.19041.0`) | 应用运行时与基础类库 | MIT License |
| [Microsoft.Extensions.DependencyInjection](https://github.com/dotnet/runtime) | 8.0.1 | 依赖注入容器 | MIT License |
| [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) | 1.8（模块化引入 `Base`、`Foundation`、`InteractiveExperiences`、`WinUI`、`DWrite`、`Runtime`） | 桌面 UI 框架与系统材质，已裁剪未使用的 ML/AI/Widgets 模块 | MIT License / Microsoft Software License Terms |
| [Microsoft.Windows.SDK.BuildTools](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools) | 10.0.28000.2957 | Windows WinRT 投影与构建工具 | Microsoft Software License Terms |
| [Microsoft.Web.WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) | 1.0.4370.26 | 网页类型壁纸高清导出渲染及 WinUI 传递依赖 | Microsoft WebView2 SDK License |
| [Microsoft.ML.OnnxRuntime](https://github.com/microsoft/onnxruntime) | 1.22.0 | 纯 CPU 离线 ONNX 推理运行时 | MIT License |

---

## 2. 内置离线视觉模型与预计算向量库

以下模型与特征库位于 `WallArchivist/Assets/Models/`，全部在本地 CPU 按需懒加载，并在空闲 18 秒后自动释放会话，静置时零常驻内存占用、零网络上传。

| 文件 | 大小（字节） | SHA-256 | 上游来源 | 用途 | 许可协议 |
| --- | ---: | --- | --- | --- | --- |
| `anime_face_v1.4_n.onnx` | 12,102,558 | `fd860b650a4377046842c3cd80d01b0b408bdfbdb4acee5759630f82c6ef04a9` | [deepghs/anime_face_detection](https://huggingface.co/deepghs/anime_face_detection) (`face_detect_v1.4_n`) | 二次元角色面部与头部取景定位 | MIT License |
| `yunet_2023mar.onnx` | 232,589 | `8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4` | [opencv/face_detection_yunet](https://huggingface.co/opencv/face_detection_yunet) (Copyright © 2020 Shiqi Yu) | 写实人像检测与眼部关键点定位 | MIT License |
| `tinyclip_vit8m_uint8.onnx` | 24,281,512 | `10921310ddef06557ec1598d1260470a0a4db53f70ffe0deb60b946dcad6d27a` | [wkcn/TinyCLIP](https://github.com/wkcn/TinyCLIP) / [onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX](https://huggingface.co/onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX) | 离线多模态图像特征提取 | MIT License |
| `visual-scenery-bank.json` | 35,223 | `d040231c8387a2fab72ea0fd4c3ce7b50772d2203b9eaa57126389964fde3f7d` | 基于上述 TinyCLIP-ViT-8M 预计算生成（512 维 FP16，24 组景色向量） | 离线本地景色初筛 | MIT License |
| `visual-vibe-bank.json` | 38,210 | `28184467dc404b1fb7ea749dd4e76a89da6db6320228ab1243ef4b5c268280b6` | 基于上述 TinyCLIP-ViT-8M 预计算生成（512 维 FP16，12 组氛围 + 14 组场面画风向量） | 离线本地氛围与画风分类 | MIT License |

---

## 3. 可选原生渲染模块、格式参考与打包工具

| 项目 / 参考 | 来源 | 用途与说明 | 许可协议 |
| --- | --- | --- | --- |
| **WallpaperDock** | [SpacervalLam/wallpaperdock](https://github.com/SpacervalLam/wallpaperdock) | 原始上游基础项目 | MIT License |
| **rf-glass** (`wall_glass.dll`) | [gelenmedya/rustyfiles (`crates/rf-glass`, v1.2.1)](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass)（光学模型与预设上游致谢 `tomacco/amazing-glass`） | 可选的 Windows 实时桌面折射原生模块（默认关闭）。完整源码来源、固定提交及 19 个 Rust 依赖 crate（含 `crossbeam-channel`、`crossbeam-utils`、`log`、`windows` 系列等）的许可正文见 [`native/WallGlass/NOTICES.txt`](../native/WallGlass/NOTICES.txt) 与随包分发的 `WallGlass-NOTICES.txt` | MIT License（依赖含 MIT / Apache-2.0 / BSD-3-Clause / CC-BY-3.0） |
| **RePKG** & **RePKG.Neo** | [notscuffed/repkg](https://github.com/notscuffed/repkg) / [masterLazy/RePKG.Neo](https://github.com/masterLazy/RePKG.Neo) | 格式规范参考。`WallArchivist/Services/PkgTexUnpacker.cs` 为独立洁净室纯 C# 实现，零外部可执行文件依赖，其 `.pkg`/`.mpkg`（`PKGV0001`–`PKGV0022`）及 `.tex`（`TEXV`/`TEXI`/`TEXB` v1–v4、DXT1/3/5、RGBA8888、RG88、R8、LZ4 块与内嵌容器）二进制结构定义参考了上述项目的公开文档 | MIT License |
| **Inno Setup 6** | [jrsoftware/issrc](https://github.com/jrsoftware/issrc) | Windows 标准安装程序（`WallArchivist-Setup-*-win-x64.exe`）打包编译工具（`installer/WallArchivist.iss`） | Inno Setup License |

---

## 4. 内置视觉素材与主题资源

- **主题图集**（`WallArchivist/Assets/Themes/`）：
  - **冬日雪岭、圣诞灯火、樱色暮春、哥特蔷薇**（`Seasons.png`）：由 AI 辅助生成。
  - **东京晨雾**（`Tokyo.png`）、**荒原湖畔**（`Moor.png`）、**蓝晶光轨**（`Prism.png`）、**鎏金画廊**（`Orbit.png`）及配套肌理纹理（`Beacon.png`、`Dust.png`、`Fabric.png`、`Facet.png`、`Flare.png`、`Gold.png`、`Grate.png`、`Horizon.png`、`Lamp.png`、`Lights.png`、`Rail.png`、`Towers.png`）：使用项目提供方提供的壁纸画面局部与纹理。
  - **黑白留白**：使用纯色主题，不含背景图像。
- **内置应用图标与头像**（`WallArchivist/Assets/Icons/`）：
  - 内置头像参考《摇曳露营△》志摩凛的简笔图制作；主窗口与小尺寸图标使用各自优化的矢量轮廓（`WallArchivist.svg` / `WallArchivistCompact.svg`）。
  - 内置图形资源按项目提供方确认的分发范围随本项目提供。本项目的代码开源许可不改变任何原作、角色、图像或商标的原有权利归属。

---

## 5. 社区贡献与商标声明

- 感谢为 [社区分类库](../community/manifest.json) 贡献作品、角色与景色标签的全体社区成员，以及每一位创作优秀壁纸的 Steam 创意工坊作者。社区分类库仅包含结构化标签词典与工坊 ID 映射，不包含任何用户的壁纸媒体文件。
- Steam、Steam Workshop、Wallpaper Engine、Windows、Bilibili 以及各动漫/游戏作品名称与商标均归各自权利人所有。WallArchivist 为独立的第三方社区工具，与上述平台或厂商无官方隶属关系。
