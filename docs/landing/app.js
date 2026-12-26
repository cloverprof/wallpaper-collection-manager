(() => {
  "use strict";

  const I18N = {
    zh: {
      metaTitle: "WallArchivist v1.2.0 — 开源 Wallpaper Engine 壁纸库管理与桌面滤镜工作台",
      metaDesc:
        "WallArchivist v1.2.0：面向 Windows 的免费开源 Wallpaper Engine 配套工作台。13 维分类、内置三通道创意工坊浏览器、B 站 V3 导入、Studio V2 与原生 D3D11 桌面 GPU 氛围滤镜、高清导出与三层数据保险箱。",
      "nav.metrics": "实测指标",
      "nav.showcase": "界面预览",
      "nav.architecture": "架构与隐私",
      "nav.download": "获取下载",
      "nav.getApp": "下载 v1.2.0",
      "hero.eyebrow": "Windows 10/11 x64 · .NET 10 & WinUI 3 · MIT 开源",
      "hero.title": "把庞大的 Wallpaper Engine 壁纸库，整理成顺手的本地工作台。",
      "hero.lead":
        "不移动、不改动任何原始创意工坊文件。以 13 维动态分类、内置三通道工坊浏览器、B 站 V3 并发导入、原生 D3D11 桌面氛围滤镜与四类型高清导出，从容驾驭数百至数千张动态壁纸。",
      "hero.ctaSetup": "下载安装版 Setup (80.94 MB)",
      "hero.ctaRelease": "GitHub Release v1.2.0",
      "hero.ctaQuark": "夸克网盘直链（无提取码）",
      "hero.fact1": "默认 100% 本地离线",
      "hero.fact2": "安装版免 UAC · 中英双语",
      "hero.fact3": "自包含运行时 · 零额外环境",
      "hero.fact4": "B 站功能演示视频 ↗",
      "hero.stageLabel": "WallArchivist v1.2.0 · 实机界面概览",
      heroAlt:
        "WallArchivist v1.2.0 概览界面：1:1 液态玻璃画廊、创意工坊浏览器、B 站 V3 导入与桌面 GPU 氛围滤镜",
      "ui.zoomFull": "查看大图",
      "metrics.kicker": "v1.2.0 实测与事实",
      "metrics.title": "克制、透明、可复现的桌面工程表现",
      "metrics.desc":
        "不堆砌空洞宣传词。以下数据来自 v1.2.0 实际发布构建与本地纯 CPU 资产规格。",
      "metrics.m1Label": "内置社区分类库条目",
      "metrics.m1Detail":
        "覆盖 179 部作品、988 位角色与 21 类景色主题，SHA-256 校验，手动编辑始终优先。",
      "metrics.m2Label": "3 个纯 CPU 本地 ONNX 模型",
      "metrics.m2Detail":
        "TinyCLIP + 双人脸取景模型与 2 组 FP16 向量库；零 Python，空闲 18 秒自动卸载。",
      "metrics.m3Label": "多线程壁纸库体检扫描",
      "metrics.m3Detail":
        "快速识别残缺目录、缺失预览图与孤立配置，4 张 KPI 指标卡直观呈现在维护页签。",
      "metrics.m4Label": "热缓存相似壁纸查重",
      "metrics.m4Detail":
        "原生 WIC + SIMD 亮度 Z-NCC 与多尺度裁切比对，支持保留高画质并退订其余。",
      "metrics.m5Label": "冷启动内存占用",
      "metrics.m5Detail":
        "7 路并行冷启动、流式 UTF-8 JSON 解析，并内置 MemoryTrimHelper 与低占用模式。",
      "metrics.m6Label": "免费开源 · 默认全离线",
      "metrics.m6Detail":
        "零遥测、零账号强绑定；凭据由 Windows DPAPI 本机加密，源码完全公开可审计。",
      "showcase.kicker": "实机功能预览",
      "showcase.title": "九大核心模块，一处统一体验",
      "showcase.desc":
        "全部截图均取自 v1.2.0 实机界面。切换标签查看各工作区细节，点击预览图可全分辨率放大。",
      "tabs.gallery.short": "主画廊与 13 维分类",
      "tabs.studio.short": "Studio V2 与桌面滤镜",
      "tabs.workshop.short": "内置创意工坊浏览器",
      "tabs.bilibili.short": "B 站工作台 V3 导入",
      "tabs.export.short": "高清导出与 PKG 解包",
      "tabs.light.short": "自适应玻璃与主题预设",
      "tabs.stats.short": "统计、体检与保险箱",
      "tabs.random.short": "随机选图卡组与 PK",
      "tabs.tour.short": "9 窗口聚光灯导览",
      "arch.kicker": "工程底座",
      "arch.title": "不折腾环境，不侵入原始工坊目录",
      "arch.desc":
        "所有关键链路围绕“零文件破坏、低后台占用、可回滚备份”设计，作为 Wallpaper Engine 的纯粹配套工具运行。",
      "arch.c1Tag": "零破坏只读",
      "arch.c1Title": "原始工坊文件零改动",
      "arch.c1Body":
        "分类、壁纸集、分级与置顶顺序全部写入 <code>%LOCALAPPDATA%\\WallArchivist</code>，采用原子落盘与 <code>.previous</code> 快照，不移动、不改写任何 Steam Workshop 原始目录。",
      "arch.c2Tag": "纯 CPU 本地视觉",
      "arch.c2Title": "36.7 MB ONNX，18 秒自动卸载",
      "arch.c2Body":
        "基于 <code>OnnxRuntime 1.22.0</code> 纯 CPU 运行，内含 TinyCLIP、二次元与写实双人脸取景模型及 2 组 FP16 向量库；无需安装 Python 或 CUDA，按需加载并在空闲 18 秒后释放会话。",
      "arch.c3Tag": "原生 D3D11 / DComp",
      "arch.c3Title": "静态滤镜 0% 常驻 GPU",
      "arch.c3Body":
        "桌面氛围滤镜直接通过系统自带 <code>d3d11.dll</code> 与 <code>dcomp.dll</code> 渲染在壁纸与桌面图标之间（兼容 Win11 24H2 <code>Progman</code>）；静态滤镜仅渲染 1 帧，全屏游戏或窗口遮挡自动暂停。",
      "arch.c4Tag": "三层数据防丢",
      "arch.c4Title": "38 项数据校验与智能合并",
      "arch.c4Body":
        "本地 7 天滚动自动备份 + 单文件 SHA-256 归档 + 云盘目录镜像。覆盖升级与卸载均完整保留标签、主题预设、滤镜配方与双时钟使用统计；敏感凭据仅用 Windows DPAPI 加密且绝不入档。",
      "dl.kicker": "获取 WallArchivist v1.2.0",
      "dl.title": "选择适合你的分发包",
      "dl.desc":
        "运行前提：Windows 10 (1809+) 或 Windows 11 x64，且已通过 Steam 安装 Wallpaper Engine。两个发布包均已自包含 .NET 10 与精简版 Windows App SDK 1.8 运行时，下载即用。",
      "dl.setupBadge": "推荐 · 标准安装版",
      "dl.setupTitle": "Windows 安装程序",
      "dl.setupP1": "Inno Setup 6 中英双语向导，默认安装到当前用户目录，无需 UAC 管理员权限",
      "dl.setupP2": "自动创建开始菜单与可选桌面快捷方式，支持应用内 SHA-256 无损在线更新",
      "dl.setupP3": "覆盖升级或卸载均不触碰个人资料库与自动备份",
      "dl.setupBtn": "直接下载 Setup.exe",
      "dl.zipBadge": "绿色 · 便携免安装",
      "dl.zipTitle": "便携压缩包 ZIP",
      "dl.zipP1": "解压至任意可写目录运行 <code>WallArchivist.exe</code>，零注册表残留",
      "dl.zipP2": "支持 <code>--windowed</code>、<code>--fullscreen</code>、<code>--tray-start</code> 启动参数",
      "dl.zipP3": "支持 <code>--profile \"&lt;目录&gt;\"</code> 隔离多套独立资料库",
      "dl.zipBtn": "直接下载便携 ZIP",
      "dl.githubLabel": "官方发布页 & SHA-256 校验值",
      "dl.githubLink": "GitHub Releases v1.2.0 ↗",
      "dl.quarkLabel": "国内高速镜像（免提取码）",
      "dl.quarkLink": "夸克网盘直链 ↗",
      "footer.note": "MIT 开源许可 · 面向 Windows 的本地优先 Wallpaper Engine 配套工具",
      "footer.releases": "发布页",
      "footer.changelog": "更新日志",
      "footer.video": "演示视频",
      "footer.quark": "夸克镜像"
    },
    en: {
      metaTitle: "WallArchivist v1.2.0 — Open-Source Wallpaper Engine Library & Desktop FX Workbench",
      metaDesc:
        "WallArchivist v1.2.0: Free, open-source, local-first Windows workbench for organizing, visually searching, styling, and exporting large Wallpaper Engine libraries.",
      "nav.metrics": "Benchmarks",
      "nav.showcase": "Preview",
      "nav.architecture": "Architecture",
      "nav.download": "Download",
      "nav.getApp": "Get v1.2.0",
      "hero.eyebrow": "Windows 10/11 x64 · .NET 10 & WinUI 3 · MIT Open Source",
      "hero.title": "A calm local workbench for massive Wallpaper Engine libraries.",
      "hero.lead":
        "Never moves or modifies original Steam Workshop files. Organize hundreds or thousands of live wallpapers with 13 composable facets, a built-in 3-channel Workshop browser, Bilibili V3 import, native D3D11 desktop FX, and 4-type HD export.",
      "hero.ctaSetup": "Download Setup (80.94 MB)",
      "hero.ctaRelease": "GitHub Release v1.2.0",
      "hero.ctaQuark": "Quark Mirror (No Code)",
      "hero.fact1": "100% local & offline by default",
      "hero.fact2": "No-UAC Setup · Bilingual ZH/EN",
      "hero.fact3": "Self-contained runtime · Zero deps",
      "hero.fact4": "Demo video on Bilibili ↗",
      "hero.stageLabel": "WallArchivist v1.2.0 · Live App Overview",
      heroAlt:
        "WallArchivist v1.2.0 overview featuring 1:1 liquid-glass gallery, built-in Workshop browser, Bilibili V3 import, and Desktop GPU FX",
      "ui.zoomFull": "Inspect full size",
      "metrics.kicker": "v1.2.0 Measured Facts",
      "metrics.title": "Grounded desktop engineering, no hype",
      "metrics.desc":
        "Every number below comes directly from the v1.2.0 release build and bundled CPU-only assets.",
      "metrics.m1Label": "Bundled community catalog IDs",
      "metrics.m1Detail":
        "Covers 179 works, 988 characters, and 21 scenery themes with SHA-256 checks. Manual edits always take priority.",
      "metrics.m2Label": "3 CPU-only local ONNX models",
      "metrics.m2Detail":
        "TinyCLIP + dual face-framing models and 2 FP16 banks. Zero Python runtime; auto-unloads after 18s idle.",
      "metrics.m3Label": "Parallel library health scan",
      "metrics.m3Detail":
        "Surfaces broken folders, missing previews, and orphan configs across 4 KPI cards in the Health tab.",
      "metrics.m4Label": "Warm similarity scan",
      "metrics.m4Detail":
        "Native WIC + SIMD luma Z-NCC and multi-scale crop matching so you can keep the sharpest copy.",
      "metrics.m5Label": "Cold-start memory footprint",
      "metrics.m5Detail":
        "7-way parallel startup, streaming UTF-8 JSON parsing, active MemoryTrimHelper, and Low-Memory mode.",
      "metrics.m6Label": "Free, open source & offline-first",
      "metrics.m6Detail":
        "Zero telemetry and no mandatory login. Optional credentials use local Windows DPAPI encryption.",
      "showcase.kicker": "Interactive Preview",
      "showcase.title": "Nine focused workspaces in one native app",
      "showcase.desc":
        "Real SFW screenshots captured directly from WallArchivist v1.2.0. Switch tabs or click any screenshot to inspect at full resolution.",
      "tabs.gallery.short": "Gallery & 13 Facets",
      "tabs.studio.short": "Studio V2 & Desktop FX",
      "tabs.workshop.short": "Workshop Browser",
      "tabs.bilibili.short": "Bilibili Workbench V3",
      "tabs.export.short": "HD Export & PKG/TEX",
      "tabs.light.short": "Adaptive Glass & Themes",
      "tabs.stats.short": "Stats, Health & Vault",
      "tabs.random.short": "Random Deck & 1v1 PK",
      "tabs.tour.short": "9-Window Spotlight Tours",
      "arch.kicker": "Engineering Foundation",
      "arch.title": "Zero runtime setup, zero Workshop file mutation",
      "arch.desc":
        "Built as a respectful companion to Wallpaper Engine: read-only over Steam folders, quiet in the background, and backed up at three layers.",
      "arch.c1Tag": "Non-Destructive",
      "arch.c1Title": "Original Workshop files stay untouched",
      "arch.c1Body":
        "Tags, sets, ratings, and scoped pins live strictly under <code>%LOCALAPPDATA%\\WallArchivist</code> using atomic writes and <code>.previous</code> snapshots—never moving or editing Steam Workshop folders.",
      "arch.c2Tag": "CPU-Only ONNX",
      "arch.c2Title": "36.7 MB local models, 18s idle unload",
      "arch.c2Body":
        "Runs via <code>OnnxRuntime 1.22.0</code> on CPU with TinyCLIP, anime/portrait face detectors, and 2 FP16 embedding banks. No Python or CUDA required; sessions unload automatically after 18s idle.",
      "arch.c3Tag": "Native D3D11 / DComp",
      "arch.c3Title": "0% steady-state GPU on static filters",
      "arch.c3Body":
        "Desktop FX render directly via system <code>d3d11.dll</code> and <code>dcomp.dll</code> between Wallpaper Engine and desktop icons (including Win11 24H2 <code>Progman</code>). Static filters render 1 frame; animated FX auto-pause during fullscreen games.",
      "arch.c4Tag": "3-Layer Data Vault",
      "arch.c4Title": "38 curated files with Smart Merge",
      "arch.c4Body":
        "Combines 7-day rolling local snapshots, SHA-256 verified archive exports, and optional cloud-folder mirroring. Upgrades and uninstalls keep your data intact; DPAPI secrets are never exported.",
      "dl.kicker": "Get WallArchivist v1.2.0",
      "dl.title": "Pick your preferred Windows package",
      "dl.desc":
        "Requires Windows 10 (1809+) or Windows 11 x64 with Steam and Wallpaper Engine installed. Both packages bundle self-contained .NET 10 and modular Windows App SDK 1.8 runtimes.",
      "dl.setupBadge": "Recommended · Installer",
      "dl.setupTitle": "Windows Setup Wizard",
      "dl.setupP1": "Bilingual ZH/EN Inno Setup 6 installer targeting per-user AppData with no UAC elevation needed",
      "dl.setupP2": "Creates Start Menu and optional Desktop shortcuts with SHA-256 verified in-app updates",
      "dl.setupP3": "Upgrades and uninstalls never remove your personal database or automatic backups",
      "dl.setupBtn": "Download Setup.exe",
      "dl.zipBadge": "Portable · No Install",
      "dl.zipTitle": "Portable ZIP Archive",
      "dl.zipP1": "Extract to any writable folder and launch <code>WallArchivist.exe</code> directly",
      "dl.zipP2": "Supports <code>--windowed</code>, <code>--fullscreen</code>, and <code>--tray-start</code> flags",
      "dl.zipP3": "Use <code>--profile \"&lt;dir&gt;\"</code> for fully isolated libraries and configs",
      "dl.zipBtn": "Download Portable ZIP",
      "dl.githubLabel": "Official Release & SHA-256 Checksums",
      "dl.githubLink": "GitHub Releases v1.2.0 ↗",
      "dl.quarkLabel": "Quark Cloud Mirror (No extract code)",
      "dl.quarkLink": "Quark Direct Link ↗",
      "footer.note": "MIT Licensed · Local-first open-source companion workbench for Wallpaper Engine on Windows",
      "footer.releases": "Releases",
      "footer.changelog": "Changelog",
      "footer.video": "Demo Video",
      "footer.quark": "Quark Mirror"
    }
  };

  const FEATURES = [
    {
      id: "gallery",
      img: "../media/v10-main-gallery.png",
      zh: {
        title: "1:1 液态玻璃主画廊、13 维分类与精细整理",
        summary:
          "将 9 项语义/元数据维度与 4 项离线视觉 V2 维度自由组合下钻，默认 1:1 完整封面配 4 种无黑底排布；提供层级独立多置顶、4 级本地分级（Ctrl+Shift+G 一键公共场合模式）与双模式标签整理。",
        bullets: [
          "13 维双栏无滚动条选单，单子节点自动展平，原目录零变动",
          "手动集 + 动态智能壁纸集统一管理，20 步 Ctrl+Z 撤销栈",
          "Space 液态玻璃快览与 Ctrl+Shift+B 快速回到上一张壁纸"
        ]
      },
      en: {
        title: "1:1 Liquid-Glass Gallery, 13 Facets & Tag Organizer",
        summary:
          "Stack 9 metadata facets and 4 offline Visual V2 facets in any order with default 1:1 full-cover cards and 4 scrim-free layouts, scoped ordered multi-pin, 4-tier ArchiveRating (Ctrl+Shift+G Public Mode), and dual-mode Tag Organizer.",
        bullets: [
          "Two-column no-scrollbar 13-facet picker with automatic single-child flattening",
          "Unified manual + dynamic Smart Wallpaper Sets sharing a 20-step Ctrl+Z stack",
          "Space Quick Look lightbox and Ctrl+Shift+B previous wallpaper history"
        ]
      }
    },
    {
      id: "studio",
      img: "../media/v10-studio-gpu-fx.png",
      zh: {
        title: "Studio V2 工作台与原生 D3D11 桌面 GPU 氛围滤镜",
        summary:
          "4 标签通透工作区（构图 / 调色 / 氛围 / 属性）配 3.5px 精密色域轨推子与拖拽实时窥视桌面；内置 25 款注释 LUT 与零依赖 D3D11/DirectComposition WorkerW 桌面滤镜引擎。",
        bullets: [
          "7 套内置氛围预设（含 Amadeus 动态闪烁扫描线），静态滤镜 0% 常驻 GPU",
          "单击数值精确键入、Shift 0.1× 微调，编辑非当前壁纸自动草稿保护",
          "兼容传统 WorkerW 与 Win11 24H2 新版 Progman，全屏游戏自动暂停"
        ]
      },
      en: {
        title: "Studio V2 Workspace & Native D3D11 Desktop GPU FX",
        summary:
          "A 4-tab translucent studio (Frame / Color / FX / Props) with 3.5px precision color-ramp scrubbers, Drag-to-Peek live desktop preview, 25 annotated LUTs, and a zero-dependency D3D11/DirectComposition WorkerW FX engine.",
        bullets: [
          "7 built-in FX presets incl. Amadeus flickering scanlines; 0% steady GPU on static filters",
          "Click-to-type numeric entry, Shift 0.1x fine scrub, and draft protection for inactive items",
          "Supports classic WorkerW and Win11 24H2 Progman with fullscreen game auto-pause"
        ]
      }
    },
    {
      id: "workshop",
      img: "../media/v10-workshop-browser.png",
      zh: {
        title: "独立三通道 Steam 创意工坊浏览器",
        summary:
          "整合 Steam 原生 ISteamUGC、Web SSR 与可选 Web API Key（DPAPI 加密），支持三态包含/排除标签、1:1 无灰边封面卡片、悬停一键订阅/应用与合集展开批量补订。",
        bullets: [
          "顶栏 380 DIP 紧凑下载队列气泡，不挤占画廊浏览视口",
          "跨窗共享预设条与上次筛选记忆，永不落盘关键词或敏感分级",
          "全链路 WA-* 诊断码与防死转圈超时，内置脱敏诊断一键复制"
        ]
      },
      en: {
        title: "Built-In 3-Channel Steam Workshop Browser",
        summary:
          "Combines Steam native ISteamUGC, Web SSR, and optional DPAPI-encrypted Web API Key with tri-state include/exclude tags, 1:1 cover cards, hover 1-click subscribe/apply, and batch collection expansion.",
        bullets: [
          "Compact 380 DIP top-bar download queue popover without crowding the grid",
          "Shared PresetBar and filter state recall without ever persisting queries or keys",
          "Unified WA-* error codes, stall-proof timeouts, and one-click diagnostic copy"
        ]
      }
    },
    {
      id: "bilibili",
      img: "../media/v10-bilibili-import.png",
      zh: {
        title: "B 站工作台 V3 主从式并发导入",
        summary:
          "左侧固定 9 槽轻弧滚轮与 8 个直白分组，右侧无翻页多行候选网格与合集 4×2 排布；8–10 路并发 HTTP 工坊检索，断点自动恢复，并搭载纯 .NET 双向局部重合封面比对 V2。",
        bullets: [
          "支持官方扫码（DPAPI 加密，扫描严格只读）或外部 JSON/AI 桥接",
          "Space 不透明高清放大对比、版本切换浮层与底部类型/磁盘占用明细抽屉",
          "CleanupIntent 意图状态机防误删，显式保留与其他视频绝不被清理"
        ]
      },
      en: {
        title: "Bilibili Workbench V3 Master-Detail Importer",
        summary:
          "Pairs a 9-slot gentle-arc wheel and 8 plain-language buckets with a non-paginated multi-row candidate grid, 4x2 compilation view, 8-10x concurrent Workshop search, checkpoint auto-restore, and V2 partial-overlap cover matching.",
        bullets: [
          "Supports QR login (Windows DPAPI encrypted, read-only scan) or external JSON/AI bridge",
          "Space 1x-4x zoom inspector, version alternatives flyout, and bottom disk-usage drawer",
          "CleanupIntent state machine prevents accidental removal of kept or non-wallpaper videos"
        ]
      }
    },
    {
      id: "export",
      img: "../media/v10-hd-export.png",
      zh: {
        title: "四类型高清合成导出与纯 C# PKG/TEX 解包器",
        summary:
          "支持 Image / Video / Scene / Web 四类最高 4K / 16384px 高清导出（PNG / JPEG / WebP），并内置零 RePKG 外部依赖的纯 C# 流式 PKG/TEX 解包与贴图预览。",
        bullets: [
          "Scene 壁纸采用隔离渲染窗口捕获完整着色器画面，不改当前桌面",
          "原生解码 DXT1/3/5、RGBA8888 与 LZ4 压缩块，内置路径穿越防护",
          "自动记忆导出目录、格式、分辨率与资源筛选偏好"
        ]
      },
      en: {
        title: "4-Type HD Exporter & Pure C# PKG/TEX Unpacker",
        summary:
          "Exports Image, Video, Scene, and Web wallpapers up to 4K / 16384px in PNG, JPEG, or WebP, paired with a zero-dependency pure C# streaming PKG/TEX unpacker and texture previewer.",
        bullets: [
          "Isolated Scene capture renders full shaders without altering your active desktop",
          "Decodes DXT1/3/5, RGBA8888, and LZ4 blocks directly with path-traversal guards",
          "Remembers export paths, formats, target resolutions, and asset category filters"
        ]
      }
    },
    {
      id: "light",
      img: "../media/v10-light-mode.png",
      zh: {
        title: "5 种窗口材质、自定义主题预设与 OKLCH 可读性",
        summary:
          "支持纯色、云母、亚克力、柔焦与原生 DComp 实时液态玻璃折射（wall_glass.dll）；内置 5 套主题与最多 200 套全量命名预设，三区亮度采样与 OKLCH 配色保证浅色与亮壁纸同样清晰。",
        bullets: [
          "全 8 个独立子窗口接入实时液态玻璃并采用单槽位零卡顿让渡机制",
          "跟随桌面壁纸同步，通过启动锚点消除冷启动旧图闪屏",
          "大画布双 ONNX 人脸取景裁剪器，避免横幅与侧栏裁切人物头部"
        ]
      },
      en: {
        title: "5 Window Materials, Theme Presets & OKLCH Legibility",
        summary:
          "Choose Solid, Mica, Acrylic, Blur, or optional live DComp liquid-glass refraction (wall_glass.dll). Includes 5 built-in and up to 200 custom Theme Presets with 3-zone luminance sampling and OKLCH contrast tuning.",
        bullets: [
          "All 8 secondary windows share live glass with single-slot handoff to avoid contention",
          "Desktop wallpaper sync with cold-start anchor eliminates startup theme flicker",
          "Dual-ONNX face framing cropper keeps banners and sidebar backgrounds cleanly framed"
        ]
      }
    },
    {
      id: "stats",
      img: "../media/v10-usage-stats.png",
      zh: {
        title: "双时钟统计、1.77s 壁纸库体检与三层数据保险箱",
        summary:
          "以 Steam 工坊 ID 为持久主键记录亮屏有效时长与跨重启日历跨度；同窗集成 1.77s 多线程健康体检、0.64s 热缓存相似查重入口与 38 项个人数据 SHA-256 防丢保险箱。",
        bullets: [
          "息屏、变暗与锁屏自动暂停有效时长计时，统计结果真实可信",
          "4 张 KPI 体检卡快速定位体积 Top 排行、残缺目录与孤立配置",
          "支持 7 天本地滚动备份、单文件智能合并归档与云盘同步镜像"
        ]
      },
      en: {
        title: "Dual-Clock Stats, 1.77s Health Scan & 3-Layer Vault",
        summary:
          "Tracks active screen-on time and calendar span keyed by Workshop ID, unified with a 1.77s parallel Health & Maintenance tab, 0.64s warm similarity lookup, and a 38-file SHA-256 Data Vault.",
        bullets: [
          "Pauses active timers automatically on display off, dim, or Windows lock",
          "4 KPI health cards surface top disk consumers, missing previews, and orphan configs",
          "7-day local rolling backups, Smart Merge archive exports, and cloud-folder mirroring"
        ]
      }
    },
    {
      id: "random",
      img: "../media/v10-random-deck.png",
      zh: {
        title: "随机选图卡组与 1v1 快速 PK",
        summary:
          "面向选择困难场景的固定 16:9 发牌工作台：按作品、角色、壁纸集与视觉 V2 维度自由组合抽选池，支持 3/6/9/12 或自定义 1–48 张发牌、图钉锁定重摇与未用优先加权。",
        bullets: [
          "Space / R 快捷重摇未锁定卡片，随时进入 1v1 两两快速 PK",
          "与主窗公共场合模式（Ctrl+Shift+G）实时联动，确保抽选安全",
          "合并双页签定时播单与 Wallpaper Engine 原生播单统一调度"
        ]
      },
      en: {
        title: "Random Pick Deck & 1v1 Quick PK",
        summary:
          "A dedicated 16:9 card deck for rediscovering your collection: combine works, characters, Wallpaper Sets, and Visual V2 facets, deal 1-48 cards, pin favorites, reroll with Space/R, or run 1v1 PK rounds.",
        bullets: [
          "Unused-first weighting brings forgotten subscriptions back to the surface",
          "Respects Public Mode (Ctrl+Shift+G) in real time across every draw",
          "Pairs with unified dual-tab playlists (timed WallArchivist + native WE)"
        ]
      }
    },
    {
      id: "tour",
      img: "../media/v10-spotlight-tour.png",
      zh: {
        title: "全 9 窗口 38 步探头聚光灯导览与 F1 快捷键速查",
        summary:
          "采用连续 PathGeometry 气泡与 EvenOdd 可交互镂空高亮，覆盖主画廊与全部 8 个独立子窗口；未触发时 0 视觉元素、0 字节驻留，各窗口随时按 ? 启动导览或按 F1 查看本窗快捷键。",
        bullets: [
          "四向自适应定位，窄至 310 DIP 边缘停靠侧栏同样清晰贴合",
          "跨重启完整会话恢复（窗口形态、目录面包屑、筛选与滚动位置）",
          "首次关闭可选托盘常驻，免 UAC 开机自启并在任务栏重启后自动恢复图标"
        ]
      },
      en: {
        title: "9-Window (38-Step) Spotlight Tours & Unified F1 Help",
        summary:
          "Interactive EvenOdd cutout spotlight tours span the main window and all 8 secondary windows with zero idle footprint when closed. Trigger anytime via ? or press F1 for per-window keyboard shortcuts.",
        bullets: [
          "Four-way adaptive callouts fit cleanly down to a 310 DIP edge-docked rail",
          "Full session restore across restarts: bounds, breadcrumbs, filters, and scroll position",
          "Minimize-to-tray prompt on first close and no-UAC HKCU startup with tray recovery"
        ]
      }
    }
  ];

  let currentLang = "zh";
  let currentTabIndex = 0;
  let lightboxMode = "feature"; // "hero" | "feature"
  let lightboxFeatureIndex = 0;

  const $ = (sel) => document.querySelector(sel);
  const $$ = (sel) => Array.from(document.querySelectorAll(sel));

  const els = {
    langBtns: $$(".lang-btn"),
    i18nNodes: $$("[data-i18n]"),
    metaDesc: $('meta[name="description"]'),
    heroImg: $("#heroPreviewImg"),
    heroZoomBtn: $("#heroZoomBtn"),
    heroImageTrigger: $("#heroImageTrigger"),
    tabBtns: $$(".tab-btn"),
    panel: $("#showcasePanel"),
    panelBadge: $("#panelBadge"),
    panelTitle: $("#panelTitle"),
    panelImage: $("#panelImage"),
    panelSummary: $("#panelSummary"),
    panelBullets: $("#panelBullets"),
    prevTabBtn: $("#prevTabBtn"),
    nextTabBtn: $("#nextTabBtn"),
    panelZoomBtn: $("#panelZoomBtn"),
    panelImageTrigger: $("#panelImageTrigger"),
    menuToggle: $("#menuToggle"),
    mobileMenu: $("#mobileMenu"),
    lightbox: $("#lightbox"),
    lightboxBackdrop: $("#lightboxBackdrop"),
    lightboxImg: $("#lightboxImg"),
    lightboxCaption: $("#lightboxCaption"),
    lightboxPrev: $("#lightboxPrev"),
    lightboxNext: $("#lightboxNext"),
    lightboxClose: $("#lightboxClose")
  };

  function detectInitialLang() {
    try {
      const params = new URLSearchParams(window.location.search);
      const paramLang = params.get("lang");
      if (paramLang === "en" || paramLang === "zh") return paramLang;
      const saved = window.localStorage.getItem("wallarchivist-landing-lang");
      if (saved === "en" || saved === "zh") return saved;
    } catch (_) {
      // Ignore storage errors in restricted contexts
    }
    const navLang = (navigator.language || "zh").toLowerCase();
    return navLang.startsWith("zh") ? "zh" : "en";
  }

  function applyLanguage(lang) {
    currentLang = lang === "en" ? "en" : "zh";
    const dict = I18N[currentLang];

    document.documentElement.lang = currentLang === "zh" ? "zh-CN" : "en";
    document.title = dict.metaTitle;
    if (els.metaDesc) {
      els.metaDesc.setAttribute("content", dict.metaDesc);
    }

    els.langBtns.forEach((btn) => {
      const active = btn.dataset.lang === currentLang;
      btn.classList.toggle("is-active", active);
      btn.setAttribute("aria-pressed", String(active));
    });

    els.i18nNodes.forEach((node) => {
      const key = node.dataset.i18n;
      const val = dict[key];
      if (typeof val !== "string") return;
      if (val.includes("<code>")) {
        node.innerHTML = val;
      } else {
        node.textContent = val;
      }
    });

    if (els.heroImg) {
      const targetSrc = currentLang === "en" ? els.heroImg.dataset.srcEn : els.heroImg.dataset.srcZh;
      if (targetSrc && els.heroImg.getAttribute("src") !== targetSrc) {
        els.heroImg.setAttribute("src", targetSrc);
      }
      els.heroImg.alt = dict.heroAlt;
    }

    renderFeature(currentTabIndex, false);

    if (!els.lightbox.hidden) {
      syncLightbox();
    }

    try {
      window.localStorage.setItem("wallarchivist-landing-lang", currentLang);
    } catch (_) {
      // Ignore storage errors
    }
  }

  function renderFeature(index, animate) {
    const safeIndex = ((index % FEATURES.length) + FEATURES.length) % FEATURES.length;
    currentTabIndex = safeIndex;
    const item = FEATURES[safeIndex];
    const copy = item[currentLang];

    els.tabBtns.forEach((btn, i) => {
      const active = i === safeIndex;
      btn.classList.toggle("is-active", active);
      btn.setAttribute("aria-selected", String(active));
      btn.tabIndex = active ? 0 : -1;
    });

    els.panel.setAttribute("aria-labelledby", `tab-${item.id}`);
    els.panelBadge.textContent = `${String(safeIndex + 1).padStart(2, "0")} / ${String(FEATURES.length).padStart(2, "0")}`;
    els.panelTitle.textContent = copy.title;
    els.panelSummary.textContent = copy.summary;

    els.panelBullets.innerHTML = "";
    copy.bullets.forEach((line) => {
      const li = document.createElement("li");
      li.textContent = line;
      els.panelBullets.appendChild(li);
    });

    const swapImg = () => {
      els.panelImage.setAttribute("src", item.img);
      els.panelImage.alt = copy.title;
      els.panelImage.classList.remove("is-swapping");
    };

    if (animate && els.panelImage.getAttribute("src") !== item.img) {
      els.panelImage.classList.add("is-swapping");
      window.setTimeout(swapImg, 90);
    } else {
      swapImg();
    }
  }

  function syncLightbox() {
    if (lightboxMode === "hero") {
      const src = currentLang === "en" ? els.heroImg.dataset.srcEn : els.heroImg.dataset.srcZh;
      els.lightboxImg.setAttribute("src", src);
      els.lightboxImg.alt = I18N[currentLang].heroAlt;
      els.lightboxCaption.textContent = I18N[currentLang]["hero.stageLabel"];
      els.lightboxPrev.hidden = true;
      els.lightboxNext.hidden = true;
    } else {
      const item = FEATURES[lightboxFeatureIndex];
      const copy = item[currentLang];
      els.lightboxImg.setAttribute("src", item.img);
      els.lightboxImg.alt = copy.title;
      els.lightboxCaption.textContent = `${String(lightboxFeatureIndex + 1).padStart(2, "0")} / ${String(FEATURES.length).padStart(2, "0")} · ${copy.title}`;
      els.lightboxPrev.hidden = false;
      els.lightboxNext.hidden = false;
    }
  }

  function openLightbox(mode, featureIdx) {
    lightboxMode = mode;
    if (typeof featureIdx === "number") {
      lightboxFeatureIndex = ((featureIdx % FEATURES.length) + FEATURES.length) % FEATURES.length;
    }
    syncLightbox();
    els.lightbox.hidden = false;
    document.body.style.overflow = "hidden";
    els.lightboxClose.focus();
  }

  function closeLightbox() {
    if (els.lightbox.hidden) return;
    els.lightbox.hidden = true;
    document.body.style.overflow = "";
  }

  // Event bindings
  els.langBtns.forEach((btn) => {
    btn.addEventListener("click", () => applyLanguage(btn.dataset.lang));
  });

  els.tabBtns.forEach((btn, idx) => {
    btn.addEventListener("click", () => renderFeature(idx, true));
    btn.addEventListener("keydown", (e) => {
      if (e.key === "ArrowDown" || e.key === "ArrowRight") {
        e.preventDefault();
        const next = (idx + 1) % FEATURES.length;
        renderFeature(next, true);
        els.tabBtns[next].focus();
      } else if (e.key === "ArrowUp" || e.key === "ArrowLeft") {
        e.preventDefault();
        const prev = (idx - 1 + FEATURES.length) % FEATURES.length;
        renderFeature(prev, true);
        els.tabBtns[prev].focus();
      }
    });
  });

  els.prevTabBtn.addEventListener("click", () => renderFeature(currentTabIndex - 1, true));
  els.nextTabBtn.addEventListener("click", () => renderFeature(currentTabIndex + 1, true));

  els.heroZoomBtn.addEventListener("click", () => openLightbox("hero"));
  els.heroImageTrigger.addEventListener("click", () => openLightbox("hero"));
  els.panelZoomBtn.addEventListener("click", () => openLightbox("feature", currentTabIndex));
  els.panelImageTrigger.addEventListener("click", () => openLightbox("feature", currentTabIndex));

  els.lightboxBackdrop.addEventListener("click", closeLightbox);
  els.lightboxClose.addEventListener("click", closeLightbox);
  els.lightboxPrev.addEventListener("click", () => {
    lightboxFeatureIndex = (lightboxFeatureIndex - 1 + FEATURES.length) % FEATURES.length;
    syncLightbox();
  });
  els.lightboxNext.addEventListener("click", () => {
    lightboxFeatureIndex = (lightboxFeatureIndex + 1) % FEATURES.length;
    syncLightbox();
  });

  document.addEventListener("keydown", (e) => {
    if (els.lightbox.hidden) return;
    if (e.key === "Escape") {
      closeLightbox();
    } else if (lightboxMode === "feature" && e.key === "ArrowLeft") {
      lightboxFeatureIndex = (lightboxFeatureIndex - 1 + FEATURES.length) % FEATURES.length;
      syncLightbox();
    } else if (lightboxMode === "feature" && e.key === "ArrowRight") {
      lightboxFeatureIndex = (lightboxFeatureIndex + 1) % FEATURES.length;
      syncLightbox();
    }
  });

  if (els.menuToggle && els.mobileMenu) {
    els.menuToggle.addEventListener("click", () => {
      const open = els.mobileMenu.hidden;
      els.mobileMenu.hidden = !open;
      els.menuToggle.setAttribute("aria-expanded", String(open));
    });
    els.mobileMenu.querySelectorAll("a").forEach((link) => {
      link.addEventListener("click", () => {
        els.mobileMenu.hidden = true;
        els.menuToggle.setAttribute("aria-expanded", "false");
      });
    });
  }

  applyLanguage(detectInitialLang());
})();
