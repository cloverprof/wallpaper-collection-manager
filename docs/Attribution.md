# WallArchivist 素材与第三方声明

- 应用基于 SpacervalLam 的 [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock)。保留原 [MIT 许可和版权声明](https://github.com/cloverprof/wallpaper-collection-manager/blob/main/LICENSE)。
- 运行时与 UI 依赖以下微软及开源组件，随自包含包分发并遵循各自许可条款：
  - **.NET 10 Runtime** 与 **Microsoft.Extensions.DependencyInjection**（MIT License）
  - **Windows App SDK 1.8**（模块化组件 `Base`、`Foundation`、`InteractiveExperiences`、`WinUI`、`DWrite`、`Runtime`，不含 ML/AI/Widgets）与 **Microsoft.Windows.SDK.NET**（Microsoft Software License Terms / MIT）
  - **Microsoft.Web.WebView2**（由 `Microsoft.WindowsAppSDK.WinUI` 传递依赖，遵循 Microsoft WebView2 SDK License）
- 可选桌面折射模块由 [RustyFiles 的 rf-glass](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass)（v1.2.1，MIT）和本项目的 Windows 接口编译。来源、固定版本与全部 19 个 Rust 依赖（含 `crossbeam-channel`、`windows` 系列 crate 等）声明见 [WallGlass](https://github.com/cloverprof/wallpaper-collection-manager/tree/main/native/WallGlass) 及随包分发的 `WallGlass-NOTICES.txt`、`LICENSE`、`Attribution.md`。
- 主题中的冬日、圣诞、樱色及哥特景观由 AI 辅助生成。东京晨雾、荒原湖畔、蓝晶光轨及鎏金画廊使用项目提供的壁纸画面局部和纹理。黑白主题使用纯色。
- 内置头像参考《摇曳露营△》志摩凛的简笔图制作。窗口与小尺寸图标具有不同的矢量轮廓。内置图形按项目提供方确认的分发范围随本项目提供。代码许可不改变原作、角色、图像或商标的权利归属。
- 工坊内容、Steam、Wallpaper Engine 及其他品牌属于相应权利人。WallArchivist 为独立第三方工具。社区包提供分类词典和工坊 ID 数据，不含用户的壁纸文件。
