# WallArchivist 素材与第三方声明

- 应用基于 SpacervalLam 的 [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock)。保留原 [MIT 许可和版权声明](https://github.com/cloverprof/wallpaper-collection-manager/blob/main/LICENSE)。
- 运行时与 UI 依赖以下微软及开源组件，随自包含包分发并遵循各自许可条款：
  - **.NET 10 Runtime** 与 **Microsoft.Extensions.DependencyInjection**（MIT License）
  - **Windows App SDK 1.8**（模块化组件 `Base`、`Foundation`、`InteractiveExperiences`、`WinUI`、`DWrite`、`Runtime`，不含 ML/AI/Widgets）与 **Microsoft.Windows.SDK.NET**（Microsoft Software License Terms / MIT）
  - **Microsoft.Web.WebView2**（由 `Microsoft.WindowsAppSDK.WinUI` 传递依赖，遵循 Microsoft WebView2 SDK License）
  - **Microsoft.ML.OnnxRuntime**（CPU 推理运行时，MIT License）
- 内置离线本地视觉模型位于 `Assets/Models/`（均为 MIT 许可，按需懒加载并在空闲 18 秒后自动释放，零常驻内存占用）：
  - **Anime Face Detection (`face_detect_v1.4_n`)**：来自 [deepghs/anime_face_detection](https://huggingface.co/deepghs/anime_face_detection)（MIT License），文件 `anime_face_v1.4_n.onnx`（12,102,558 bytes，SHA-256 `fd860b650a4377046842c3cd80d01b0b408bdfbdb4acee5759630f82c6ef04a9`），用于二次元角色人脸/头部取景定位。
  - **YuNet Face Detection (`face_detection_yunet_2023mar`)**：来自 [OpenCV Zoo / opencv/face_detection_yunet](https://huggingface.co/opencv/face_detection_yunet)（Copyright (c) 2020 Shiqi Yu，MIT License），文件 `yunet_2023mar.onnx`（232,589 bytes，SHA-256 `8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4`），用于写实人像检测与眼部关键点定位。
  - **TinyCLIP (`TinyCLIP-ViT-8M-16-Text-3M-YFCC15M`)**：上游来自 [wkcn/TinyCLIP](https://github.com/wkcn/TinyCLIP)（MIT License），ONNX 量化版本来自 [onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX](https://huggingface.co/onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX)（MIT License），文件 `tinyclip_vit8m_uint8.onnx`（24,281,512 bytes，SHA-256 `10921310ddef06557ec1598d1260470a0a4db53f70ffe0deb60b946dcad6d27a`）及预计算文本向量库 `visual-scenery-bank.json`（35,223 bytes，FP16 量化），用于纯离线本地视觉景色初筛。
- 可选桌面折射模块由 [RustyFiles 的 rf-glass](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass)（v1.2.1，MIT）和本项目的 Windows 接口编译。来源、固定版本与全部 19 个 Rust 依赖（含 `crossbeam-channel`、`windows` 系列 crate 等）声明见 [WallGlass](https://github.com/cloverprof/wallpaper-collection-manager/tree/main/native/WallGlass) 及随包分发的 `WallGlass-NOTICES.txt`、`LICENSE`、`Attribution.md`。
- 内置纯 C# 离线 PKG/MPKG 与 TEX 资源解包器（`WallArchivist/Services/PkgTexUnpacker.cs`）为独立洁净室实现，零外部 EXE 依赖；其 Wallpaper Engine `.pkg`/`.mpkg`（`PKGV0001`–`PKGV0022`）及 `.tex`（`TEXV`/`TEXI`/`TEXB` v1–v4、DXT1/3/5、LZ4 块与内嵌容器）二进制格式规范参考了 [notscuffed/repkg](https://github.com/notscuffed/repkg) 与 **RePKG.Neo**（MIT License）的公开文档说明。
- 主题中的冬日、圣诞、樱色及哥特景观由 AI 辅助生成。东京晨雾、荒原湖畔、蓝晶光轨及鎏金画廊使用项目提供的壁纸画面局部和纹理。黑白主题使用纯色。
- 内置头像参考《摇曳露营△》志摩凛的简笔图制作。窗口与小尺寸图标具有不同的矢量轮廓。内置图形按项目提供方确认的分发范围随本项目提供。代码许可不改变原作、角色、图像或商标的权利归属。
- 工坊内容、Steam、Wallpaper Engine 及其他品牌属于相应权利人。WallArchivist 为独立第三方工具。社区包提供分类词典和工坊 ID 数据，不含用户的壁纸文件。
