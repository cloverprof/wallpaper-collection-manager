<div align="center">

<img src="../WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />

# WallArchivist

**Open-source Windows workbench for organizing, visually searching, styling, and exporting large Wallpaper Engine libraries**

[![Latest Release](https://img.shields.io/github/v/release/cloverprof/wallpaper-collection-manager?display_name=tag&label=Release&color=2563eb)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-16a34a.svg)](../LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0284c7.svg)](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
[![Stack](https://img.shields.io/badge/.NET%2010%20%7C%20WinUI%203-512bd4.svg)](../WallArchivist/WallArchivist.csproj)
[![Offline & Local](https://img.shields.io/badge/Privacy-Local%20%26%20Offline-475569.svg)](Attribution.md)

[Download (GitHub Releases)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [Quark Mirror (China)](https://pan.quark.cn/s/12e0425b6c56) · [User Guide](User-Guide.en.md) · [Changelog](../CHANGELOG.md) · [简体中文](../README.md) · [Demo Video (Bilibili)](https://www.bilibili.com/video/BV1K8C1zaEb5/)

<br />

![WallArchivist v1.2.0: Open-source Wallpaper Engine workbench with built-in Workshop search, 1:1 liquid-glass gallery, auto classification, Bilibili import, and Desktop GPU FX](media/v10-hero-concept-en.png)

</div>

## Overview

Once a Steam Workshop library grows to hundreds or thousands of Wallpaper Engine subscriptions, remembering titles and folders gets harder. **WallArchivist** is a free, open-source, local-first Windows desktop workbench built on `.NET 10` and `WinUI 3`. Without moving or modifying original Workshop files, it organizes your library into a composable 13-facet hierarchy with default `1:1` full-cover cards and 4 scrim-free layouts, scoped ordered multi-pin, 4-tier local ArchiveRating, dual-mode Tag Organizer, unified manual/smart Wallpaper Sets, custom named Theme Presets, a built-in 3-channel Steam Workshop browser, the Bilibili Workbench V3 master-detail importer (9-slot gentle-arc wheel, 8 plain-language buckets, non-paginated multi-row grid, `Space` zoom inspector, 4×2 compilation grid & version alternatives flyout, bottom type/disk-space drawer, `CleanupIntent` state machine, and V2 partial-overlap cover matcher), a 4-tab Studio V2 with a native Direct3D 11 / DirectComposition `WorkerW` desktop FX engine, a standalone liquid-glass Similar Wallpapers comparison window, 4-type HD export with a pure C# PKG/TEX unpacker, and a 3-layer personal data vault.

## Quick Download & Install

> **Requirements**: Windows 10 (1809+) or Windows 11 x64 with Steam and Wallpaper Engine installed. Both distribution packages bundle self-contained `.NET 10` and modular `Windows App SDK 1.8` runtimes (~46 MB of unused modules trimmed, no `DirectML.dll`), requiring zero separate runtime setup.

| Package | Filename | Highlights |
| --- | --- | --- |
| **Standard Installer (Recommended)** | `WallArchivist-Setup-1.2.0-win-x64.exe` | Built with Inno Setup 6. Installs per-user to `%LOCALAPPDATA%\Programs\WallArchivist` with **no UAC elevation required** (custom path and all-users options supported). Creates Start Menu and optional Desktop shortcuts while preserving personal data and backups across upgrades and uninstalls. |
| **Portable Archive** | `WallArchivist-1.2.0-win-x64.zip` | Extract to any writable folder and run `WallArchivist.exe`. Supports `--windowed`, `--fullscreen`, `--tray-start`, and `--profile "<dir>"` for isolated profiles. |

- **GitHub Releases (Primary)**: [v1.2.0 Release](https://github.com/cloverprof/wallpaper-collection-manager/releases/tag/v1.2.0) (or always-current [Latest Release](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest))
- **Quark Cloud Drive Mirror (No extract code)**: [https://pan.quark.cn/s/12e0425b6c56](https://pan.quark.cn/s/12e0425b6c56)
- **In-App Lossless Updater**: Auto-detects installed vs. portable mode, enforces `.sha256` checksum verification before applying, handles file-lock wait and rollback, and keeps all personal tags, usage stats, GPU FX recipes, and appearance settings in `%LOCALAPPDATA%\WallArchivist` intact.

Fresh installs launch with a curated translucent glass/acrylic preset and desktop wallpaper sync (applied only when no prior config exists, never mutating existing user settings). Toggle between compact edge dock and windowed mode anytime, launch peeking-mascot spotlight tours across all 9 windows (via **Settings -> Help & guides** in the main window or `?` in every secondary window), pick minimize-to-tray or direct exit on first close, and switch between English and Simplified Chinese under **Settings -> Language**.

## Companion Overview: Stock Wallpaper Engine & WallArchivist

| Capability | Stock Wallpaper Engine | WallArchivist v1.2.0 (Companion Workbench) |
| --- | --- | --- |
| **Library Organization & Search** | Organized by Workshop titles and manual folders | **13 composable classification facets** (two-column no-scrollbar picker), **scoped ordered multi-pin** (`ScopedMultiPin` / `pinned-items.json`), **4-tier ArchiveRating** (Safe / Mild / Nsfw / Adult + `Ctrl+Shift+G` & tray one-click Public Mode), **main-gallery `Space` Quick Look lightbox** & **`Ctrl+Shift+B` previous wallpaper back**, **dual-mode Tag Organizer**, bundled Community Catalog (1,827 IDs / 179 works / 988 characters), `1:1` cards, borderless glass toolbar & unified Wallpaper Sets |
| **Workshop Browsing & Subscribe** | Paginated browsing and tag filters inside Steam / client | **Built-in standalone Workshop browser** (Steam native / Web SSR / optional Web API Key), tri-state include/exclude tags, **380 DIP top-bar download queue popover**, card hover 1-click subscribe/apply, comfortable/compact density toggle, collection expansion, saved presets, hover GIFs, and `WA-*` error codes |
| **Framing & Desktop Atmosphere** | Per-wallpaper native properties and positioning | **Studio V2**: translucent 4-tab workspace (`Frame / Color / FX / Props`, 55%–100% opacity), **3.5px precision color-ramp scrubbers** (embedded reset, click-to-type exact entry), **Drag-to-Peek live desktop preview**, 25 annotated LUTs, and a zero-dependency **native D3D11/DirectComposition `WorkerW` Desktop GPU FX engine** (7 presets incl. Amadeus dynamic flickering scanlines, 0% steady-state GPU on static filters) |
| **External Discovery & Import** | Subscribe via Steam links or client entries | **Bilibili Workbench V3 Master-Detail Importer** (8–10x concurrent HTTP Workshop search + batched 75-ID metadata + checkpoint auto-restore + 9-slot gentle-arc wheel & 8 buckets + non-paginated multi-row grid + `Space` zoom inspector + 4×2 compilation grid & version alternatives flyout + cross-video dedup & dual-tab confirmation + `CleanupIntent` state machine) + `Ctrl+V` offline OCR screenshot batch search |
| **Offline Visual Features** | Driven by Workshop metadata and manual tags | 5 bundled local visual assets: 3 ONNX models (~36.6 MB) + 2 FP16 embedding banks (~36.7 MB total) for optional color tone (incl. multicolor/unclassified), brightness, complexity, and style filtering (auto-unloads after 18s idle) |
| **HD Export & Unpacking** | Focused on live desktop playback; unpacking typically pairs with RePKG or similar CLIs | 4-type HD exporter (Image / Video / Scene / Web up to 4K / 16384px, title-bar tabs, remembering paths & options) + zero-dependency **pure C# streaming PKG/TEX unpacker** |
| **Stats, Health & Vault** | Core subscription list and playlists | Dual-clock usage stats + integrated **Health & Maintenance** tab (4 KPI cards, fast parallel scan & safe orphan cleanup) + native WIC/SIMD Similar Wallpapers finder + unified dual-tab playlists + **3-layer Personal Data Vault** (38 curated files with SHA-256 & Smart Merge) + **9-window (38-step) spotlight tours** + unified `F1` shortcuts across all 7 secondary windows |
| **Privacy & Footprint** | Standard desktop playback | 100% local & offline by default, Windows DPAPI credential encryption, atomic writes with `.previous` snapshots, 7-way parallel cold start, streaming UTF-8 JSON, `MemoryTrimHelper` active trim & Low-Memory mode |

## Core Features

### 1. 13-Facet Classification, Community Catalog & Visual Classification V2

- **13 Composable Classification Facets (Two-Column No-Scrollbar Picker)**: The grouping flyout displays **9 regular facets** on the left (Work, Character, Workshop Author, Wallpaper Type, Scenery, Workshop Tag, Favorites, Title Keyword, Custom Tag) and **4 offline visual facets** on the right (Color Tone, Brightness, Complexity, Style & Scale). Stack facets in any order with automatic single-child flattening and zero file duplication.
- **Bundled Community Catalog (`v2026.12.25.2`)**: Ships with the SHA-256 verified [Community Catalog](../community/manifest.json) (supporting online updates with strict **upgrade-only** numeric version checks, offline imports, disable/restore, desensitized contribution packs, plus EN-ZH character normalization and official Chinese naming) with strict priority layering: **Manual Edits > Personal Rules > Community Catalog**. The 7 generic `topic-*` folders sort stably after real IP works and can be toggled in the **By Work** view via **Show generic topic folders in By Work** (`ShowTopicWorksInWorkView`) without affecting search or tags:

  | Works | Characters | Scenery Categories | Curated Workshop IDs |
  | :---: | :---: | :---: | :---: |
  | **179** (incl. 7 `topic-*`) | **988** | **21** | **1,827** |

- **Classification Hygiene & Span Suppression**: Folds CJK character trailing noise suffixes (`DE`, `4K`, `HDR`, `Live2D`, etc.) only when uniquely matching an existing primary name without polluting aliases or altering valid names such as `Yorktown II`; applies longest-match span suppression across works and same-work characters (preventing `Arknights` from swallowing `Arknights: Endfield` or `York` from swallowing `Yorktown II` / `Duke of York`); and strips purely redundant multilingual work-name tails from display prefixes.
- **1:1 Full-Cover Cards & 4 Scrim-Free Layouts**: The main gallery defaults to `1:1` square full-cover cards with customizable aspect ratio (`1:1` / `4:3` / `16:9`), density (`Compact` / `Standard` / `Large`), 4 scrim-free info layouts (**Caption** default, **Frosted Overlay**, **Clean Overlay**, and **Minimal**), title lines (`1–2`), and type/size/rating badge toggles. **Clean Overlay** renders uniform white text with a 5-layer GPU `DropShadow` glyph outline (4 cardinal 1px dilation layers + 1 soft gravity drop; 2 layers in Low-Memory Mode; no scrim box or black ink flip). **Frosted Overlay** and **Minimal** hover bands follow the global Light/Dark polarity lock with a light frosted bottom strip cropped from a 48px-wide cover clone and a subtle single-layer glyph shadow. Category folders use larger bold titles with a soft backing so dense libraries stay easy to scan. Folder cover rotation supports **6 patterns** (*Random*, *Row wave*, *Column wave*, *Diagonal wave*, *One by one*, and *Checkerboard*) and **5 transition duration presets** (`0.3 s`–`1.5 s`, from crisp to gentle), with a live **4×3 dot-matrix preview** in Appearance settings and automatic pause in Low-Memory Mode or when animations are off.

- **Local ONNX Visual Classification & Face Framing**: Bundles 5 local visual assets: 3 ONNX models (~36.6 MB combined: `tinyclip_vit8m_uint8.onnx` 24.3 MB, `anime_face_v1.4_n.onnx` 12.1 MB for anime/2D, and `yunet_2023mar.onnx` 0.23 MB for human portraits with eye landmarks) plus 2 precomputed FP16 text embedding banks (24 scenery + 14 style vectors; ~36.7 MB total). Runs CPU-only on `Microsoft.ML.OnnxRuntime` 1.22.0 with zero Python runtime, lazily loaded and auto-unloaded after **18 seconds** idle.
- **Visual Classification V2 (Mood Removed)**: Stores 4 active dimensions (33 entries including multicolor and 2 unclassified fallbacks) in a separate `visual-style-index.json` (`version: 2`, `analyzerVersion: 2`):
  - **Color Tone (12)**: blue, cyan, red, pink, orange, yellow, green, purple, monochrome, ivory, **multicolor**, **unclassified**
  - **Brightness (3)**: dark, balanced, bright
  - **Complexity (3)**: minimal, moderate, intricate
  - **Style & Scale (14 + unclassified)**: grand-epic, character-closeup, duo-group, ornate-painterly, anime-fresh, scifi-mecha, chinese-ink, high-fantasy, photorealistic, minimal-abstract, pixel-retro, dark-gothic, urban-city, nature-ecology, **unclassified** (strict cosine, adjusted score, lead margin, and probability gates)
- **Unified Wallpaper Sets (Manual + Smart Sets)**: Legacy Saved Views are merged into **Wallpaper Sets** with a 3-section sidebar order: **Pinned (`Ctrl+1..9`) -> nested Manual Sets -> dynamic Smart Sets**. A **Save as smart set** button appears on demand at the end of the filter/sort strip (switching to in-place **Update** / **Save as new set** when an active smart set is modified), and right-clicking a smart set offers **Copy as manual set** to freeze its results; Wallpaper Sets multi-select also supports **Move to…**, **Remove from set**, and batch **Copy as manual set** for selected smart sets. Legacy `wallpaper-sets.json` and `saved-views.json` migrate losslessly on first load, and the pinned strip uses a clean underline indicator.
- **Scoped Ordered Multi-Pin (`ScopedMultiPin` / `pinned-items.json`)**: In All Wallpapers, any classification root, nested folder, or manual/smart set, right-click any folder or wallpaper and choose **Pin in this view** (or batch pin/unpin from **More** in Multi-select). Pin lists are stored per isolated view scope in `pinned-items.json`, stay pinned regardless of regular sorting, return to their slot after clearing search, and show a subtle pill-free pin glyph in the top-right corner. Once `>=2` same-kind items are pinned, the **Pin order** submenu provides **Move to top / Move up / Move down / Unpin from this view** with `Ctrl+Z` undo, inline Toast undo, and Data Vault Smart Merge support.
- **4-Tier Local ArchiveRating & Public Mode**: Unifies filtering and tagging across **Everyone / Mild / NSFW / R-18** (`ArchiveRating`: `Safe` / `Mild` / `Nsfw` / `Adult`, plus Unrated). A one-click **Public Mode** toggle (`Ctrl+Shift+G`) in both the filter panel and the **system tray menu** locks the gallery, timed playlists, open Workshop browser, and Random Pick Deck to Everyone-only and restores your previous selection when toggled off; older rating filter saves migrate losslessly with a conservative bias. `ArchiveRatingPatch` enforces **downgrade guardrails**: cover-only checks can never downgrade a Workshop `Mature` item, full-media downgrades route to pending review for explicit confirmation, and `RatingSource.Manual` always takes precedence without silent AI overwrites.
- **Dual-Mode Tag Organizer (`Organize -> Tag Organizer`)**: Open from the sidebar **Organize -> Tag Organizer** toggle (or **Batch tags… -> Open in Tag Organizer** to carry the active selection); it is mutually exclusive with regular Multi-select and keeps your scroll position. Its 2-row bar spans 6 facets (**Rating, Style, Work & Character, Scenery, Custom Tags, Wallpaper Sets**; cycle with `[` / `]`, collapsing to a dropdown under `720 DIP`), **Multi-select | Brush** mode switching, and `1–9` shortcuts (apply or Gmail tri-state toggle in Multi-select; pick brush target in Brush, with confirmation on `Shift+Click` folders). Style edits automatically lock `VisualStyleIndex` so rescans do not overwrite them. Items that no longer match the active filter stay in place dimmed (`0.55` opacity, `Changed to … · will remove` or `Removed … · will remove`) until you click **Refresh List (N)**, change folders, or click **Done**, and share the 20-step `Ctrl+Z` undo stack (undoing back into scope clears the pending-removal state) plus Workshop `Mature` downgrade confirmations.
- **Gallery Ergonomics & Batch Tools**: Also includes a clean auto-collapsing sticky header (transparent over scenes and translucent chrome with tight glyph shadows), 3-level sorting across 11 metrics, **Smart Hierarchical Display Prefixes** (3 modes, 5-layer anti-duplication), batch-rename template presets with rule memory, a **`7 + More` single-row adaptive batch toolbar** (overflowing automatically into **More** on narrower windows; housing **Batch rename… / Wallpaper config… / Export share pack…** with folder expansion, the single **Clear theme cache…** entry, on-demand **Restore auto cover (N folders)** only when custom-cover folders are selected, and inline Toast undo), an **inline `Undo` button** in the classification status strip sharing the 20-step `Ctrl+Z` stack across tags, groups, ratings, temporary hide, folder-cover set/restore (including batch), and hide/restore category folder actions, plus direct local AI read-only tagging (with contact-sheet export fallback for web chats) and diff-preview rule merging (see [AI Classification Protocol](AI-Classification.md)).

![WallArchivist v1.2.0 main gallery in dark live liquid glass with 1:1 full-cover cards, bold category folder titles, and left-rail Wallpaper Engine shortcut](media/v10-main-gallery.png)

<details>
<summary>Query syntax & keyboard shortcuts reference</summary>

| Query / Shortcut | Purpose |
| --- | --- |
| `Ctrl+F` / `Ctrl+K` | Focus search bar; press Enter to commit input as independent filter chips and clear the box (deleting draft text does not remove committed chips; prefix with `-` e.g. `-landscape` to exclude). Supports Workshop URLs/IDs, voice search, and the `?` helper |
| `work:"Violet Evergarden" type:video size:<16m` | Combine work, media type, and file-size filters (both English and Chinese field prefixes supported) |
| `tone:blue brightness:dark style:anime-fresh -r18` | Combine Visual V2 facets with `-` exclusions (`tone:` / `brightness:` / `complexity:` / `style:`, incl. `multicolor` and `unclassified`) |
| `is:unclassified` / `is:fav` | Quickly filter untagged works or Wallpaper Engine favorites |
| `Space` / `Ctrl+Shift+B` | Press `Space` on any hovered/focused gallery card for a full-ratio liquid-glass Quick Look lightbox (`←`/`→`/wheel browse, `Enter` apply, `C`/`E`/`T`/`F` actions); press `Ctrl+Shift+B` (or use the toast / Random menu / tray) to jump back to the previous wallpaper (20-step history) |
| `Ctrl+Shift+R` / `Ctrl+Shift+G` | Apply a non-repeating random wallpaper from current results (open the Random `SplitButton` dropdown for Random Pick Deck / 1v1 PK or temporary slideshow); `Ctrl+Shift+G` (or the system tray menu) toggles Public Mode (Everyone-only) |
| `Alt+↑` / `Backspace` / `Alt+←` `Alt+→` | Move up one folder level or navigate folder history |
| `Ctrl+Z` / `F1` (`Ctrl+/`) / `Esc` | Undo recent tag, group, R-18, temporary hide, folder-cover set/restore (including batch), or hide/restore category actions (shares the 20-step stack with the status-strip inline **Undo** button); press `F1` in the main window or any of the 7 secondary windows for its shortcuts cheat sheet; dismiss drawers or active modes |

See [Classification & Advanced Query Syntax](library-classification.md) for the complete specification.

</details>

### 2. Wallpaper Engine Studio V2 & Native Desktop GPU Atmosphere Engine

- **Translucent 4-Tab Workspace & Non-Active Draft Safety**: Organizes all tuning controls into four dedicated tabs (**Frame / Color / FX / Props**) on a translucent liquid-glass surface (adjustable **55%–100%** opacity, coordinated with `SecondaryGlassSurfacePalette` in dark live glass). Switches between floating and docked right-sidebar modes, and saves drafts when editing a non-active wallpaper without hijacking your live desktop until you click **Apply**.
- **3.5px Precision Color-Ramp Scrubbers & Drag-to-Peek Live Preview**: Every slider uses a Lightroom-style 36 DIP transparent `StudioScrubberBar` featuring a 3.5px low-glare color-gamut track, 1.5×7px neutral zero tick, 11×11 hover-scaling circular thumb, embedded micro reset button (visible when modified), and **click-to-type exact numeric input** (Enter to commit, Esc to cancel). Hold **`Shift`** for 0.1× fine scrubbing, **double-click** (or press `Delete`) to reset to default, or press **`F2`** to edit. While dragging any live scrubber in floating mode, **Drag-to-Peek** automatically hides studio chrome and cloaks the main window so desktop wallpaper updates stay unobstructed, paired with a dedicated header eye-peek toggle button (click again or press `Esc` to restore).
- **Interactive Multi-Aspect Framing Canvas**: Models 16:10, 16:9, ultrawide, and multi-monitor layouts with a taskbar strip, magnetic snap guides, `0.5%` micro-nudge, horizontal flip, and **5 Smart Fit presets** (`FillCenter`, `FillTop`, `FillBottom`, `AvoidTaskbar`, and ONNX `FaceCenter`). Zoom uses `Ctrl + scroll` so plain scrolling moves the panel cleanly.
- **25 Annotated LUTs & Native Color Grading**: Browse all 25 built-in Wallpaper Engine LUTs with bilingual descriptions across 8 tone categories, alongside brightness, contrast, saturation, hue shift, an intuitive `ShadowMood` curve, and base LUT blend controls.
- **Native D3D11 / DirectComposition `WorkerW` Desktop GPU Atmosphere & Optical FX Engine**:
  - **Zero External Dependencies**: Pure C# P/Invoke using only inbox Windows 10/11 system DLLs (`d3d11.dll`, `dcomp.dll`, `d3dcompiler_47.dll`) and a single-pass premultiplied-alpha HLSL shader (`vs_4_0` / `ps_4_0`).
  - **Safe Desktop Z-Order**: Per-monitor click-through DirectComposition overlays layered strictly above Wallpaper Engine and below `SHELLDLL_DefView` (desktop icons), supporting both classic Win10/11 `WorkerW` and **Windows 11 24H2 raised-desktop `Progman`**.
  - **7 Built-In Presets** (optionally paired with WE native LUT/color suggestions for 1-click dual-layer apply): *35mm Film*, *Morning Mist*, *Rainy Night*, *Night Eye-Care* (zero-animation static preset), *Retro CRT*, *Amadeus Terminal* (dynamic vertical/horizontal flickering scanlines), and *Airy Pastel*.
  - **10 Primary Scrubbers & Amadeus Dynamic Scanlines** in 3 flat-header collapsible groups: *Color & Tone* (Temperature, Tint, Black Point, Night Dim, Vignette Strength & Radius), *Film & Texture* (35mm Film Grain Strength/Scale/24fps toggle, Amadeus-style Horizontal/Vertical/Grid CRT Scanlines, Pitch, Custom Terminal Glow Color, and Dynamic Flicker Speed), and *Atmosphere & Particles* (Static Mist, 4-octave FBM Dynamic Drift Fog, 2-layer parallax ambient dust/bokeh motes).
  - **Power & Gaming Guard**: Static-only profiles render 1 frame and use **0.0% steady-state GPU**. Animated profiles pace at ~30fps with 0.5x soft-FX scaling and auto-pause with idle GPU teardown on Low-Memory Mode, workstation lock, display off, fullscreen D3D games/presentation, or >=98% window occlusion.
  - **Unified FX Recipes, Local Presets & Scoped Batch Apply**: Save combined GPU FX + WE native overrides as named recipes (`wallpaper-fx.json` with `.previous` backup and Data Vault Smart Merge), share via JSON/Base64, and batch-apply across current filter results or aspect-ratio groups. Local per-wallpaper Studio presets support rename, overwrite, and delete (`[WE]` engine presets remain read-only).

![Wallpaper Engine Studio V2 with translucent 4-tab workspace, 3.5px precision scrubbers, live desktop peek button, and Desktop GPU Atmosphere FX](media/v10-studio-gpu-fx.png)

### 3. Built-In Workshop Browser, Bilibili Importer & Screenshot Search

- **Standalone Liquid-Glass Workshop Browser (`WorkshopBrowserWindow`)**:
  - **3-Channel Queries**: Combines Steam native `ISteamUGC`, Web SSR parsing, and an optional user-supplied Steam Web API key (encrypted at rest via **Windows DPAPI `CurrentUser`**, never stored in plaintext JSON).
  - **Tri-State Tags, Shared `PresetBar` & State Memory**: Include/exclude tri-state genre and trait tags, resolution/aspect filters (including dual/triple/ultrawide), neutral age-rating picker (G badge hidden by default), preset and custom MB size caps, and 10 sort orders (`Relevance`, `Trending Day/Week/Month/Year`, `Most Subscribed`, `Most Favorited`, `Top Rated`, `Most Recent`, `Last Updated`). Includes the shared `PresetBar` for creating, renaming, overwriting, and deleting named filter presets, plus automatic recall of last sort, tri-state tags, and Hide Locally Installed (**never persists** keywords, R-18/Mature rating, or your Steam Web API key).
  - **1:1 Edge-Free Cards, Hover 1-Click Subscribe & 380 DIP Queue Popover**: Responsive `1:1` square fill cards (with subtle dark caption scrim for light covers; full uncropped view in details), comfortable/compact density toggle, and hover **+ Subscribe / Apply** quick buttons. Active downloads live inside a compact **380 DIP top-bar queue popover** (with thumbnails, 3px progress bars, retry, and one-click apply) triggered from a badged header button so subscribing never shrinks the gallery viewport. Supports `HoverOnly` / `All` / `Off` animated previews (bounded LRU cache) and Workshop collection expansion.
  - **`WA-*` Error Codes & Anti-Spin Timeouts**: Unified diagnostics across Steam (`WA-STM-001`–`004`), Wallpaper Engine (`WA-WE-001`–`003`), Workshop requests (`WA-WS-TIMEOUT`/`DNS`/`TLS`/`NET`/`429`/`403`/`401`/`404`/`5XX`/`PARSE`/`ERR`), image CDN (`WA-CDN-001`), and disk/IO (`WA-DISK-001`/`WA-IO-001`), with redacted diagnostic clipboard copy and anti-spinner timeouts. Network/CDN failures include a **Steamcommunity 302** reference link (noting potential hosts conflicts when running alongside a proxy).

![Built-in Steam Workshop browser in a standalone liquid-glass window with tri-state filter rail, 1:1 cover grid, and compact download queue](media/v10-workshop-browser.png)

- **Dual-Mode Bilibili Importer & Encrypted Credentials**:
  - **Official QR Login**: Generates standard QR codes using a pure C# ISO/IEC 18004 encoder to scan Watch Later and selected Favorite folders. Session cookies are encrypted at rest with **Windows DPAPI (`CurrentUser` scope)** and never written in plaintext or exported to backups/logs.
  - **JSON / AI-Agent Bridge**: Export pending video lists (`wallarchivist-bilibili-pending-v1`), supply hints via an external AI agent, and import results (`wallarchivist-bilibili-harvest-v1`, 8 MB safety cap) without signing in.
- **Bilibili Workbench V3 Master-Detail Architecture (9-Slot Gentle-Arc Wheel, 8 Buckets & Non-Paginated Grid)**:
  - **Concurrent Discovery & Full Text Recall**: Keeps 8–10x concurrent HTTP Steam Workshop search and 75-ID batched metadata lookups (zero native SteamAPI churn), recovers full Watch-Later descriptions beyond the **255-character truncation limit**, parses pinned and non-pinned UP self-replies, and flags hidden compilations and cloud-drive-only bait links. Progress persists serially to `bilibili-harvest-checkpoint.json` (schema V3, `CurrentDiscoveryVersion = 2`, `CurrentVisualScorerVersion = 2`, zero cookies), restores automatically on reopen, supports **3→10 candidate supplement**, and offers **Recalculate covers** (`RescoreCoversAsync`) using the pure-.NET **BilibiliCoverMatcher V2** bidirectional partial-overlap matcher (`12×12 → 24×24 → 40×40`, WIC decoding, corner-badge masks, Huber watermark suppression).
  - **8 Plain-Language Buckets & 9-Slot Gentle-Arc Wheel**: Organizes videos into **Ready to subscribe / In library / Review / Cloud link only / Collections / No match / Other videos / History** (`可订阅 / 已在库中 / 需要确认 / 仅网盘链接 / 壁纸合集 / 没找到壁纸 / 其他视频 / 操作记录`). Below the groups sits a pooled **9-slot gentle-arc wheel** (`RenderTransform` reuse with zero rebuild) featuring a center selection frame, 3-state status dot, mouse-wheel and keyboard navigation, and a **96 / 24 MiB** (normal / low-memory) decoded `WriteableBitmap` LRU cache with single-flight decoding to eliminate flashing.
  - **Non-Paginated Multi-Row Grid, 4×2 Compilation Grid & `Space` Zoom Inspector**: Replaces legacy `3/5/8/10` pagination with a full non-paginated adaptive multi-row grid featuring **Large / Compact** toggle and preset filters (4 locked built-in presets: *Balanced*, *Quality Scene*, *4K Video*, *Compact Storage* plus custom named presets; remembers selected sources, scan limit, and cover OCR). Press **`Space`** to open the opaque zoom comparison overlay (`1x–4x` `Ctrl+wheel` zoom, `←`/`→` switch candidates, `0` reset zoom, `Enter` select & close, `Space`/`Esc` return). **Collections** render in a **4×2 grid** (expanding to 5 columns above 8 items on wide screens) with a per-entry **Find other versions / Other versions N ▾** alternatives flyout.
  - **Bottom Type + Disk-Space Drawer & `CleanupIntent` State Machine**: The footer summarizes pending subscriptions, Scene/Video/Web/Other share bars, and total disk footprint; clicking it opens a detail drawer with per-entry **Locate**, **Remove**, and multi-source **Undo**. Removal tracking is governed by the **`CleanupIntent` state machine** (`None` / `ExplicitKeep` / `ExplicitRemoval` / `AfterSuccessfulSubscription`), protecting explicit keeps and `Other videos` and preserving subscription-bound intents across filter hides rather than converting them into direct removals.
- **Screenshot Batch Search & Bulk Links**: Press `Ctrl+V` in **Workshop -> Search & subscribe -> Find from Screenshots** to split multi-card screenshots locally, run offline Windows OCR, and score Steam covers without uploading raw screenshots. Includes type/size filters, GIF previews, owned dedup, unmatched numbered collage export, and bulk URL/collection/chat-log parsing.

![Bilibili Workbench V3 with 9-slot gentle-arc wheel, 8 plain-language buckets, non-paginated candidate grid, and bottom disk-space drawer](media/v10-bilibili-import.png)

### 4. Full-Composite HD Exporter & Pure C# PKG/TEX Unpacker

- **4-Type HD Wallpaper Exporter with Preference Memory**: Export **Image**, **Video**, **Scene**, and **Web** wallpapers at `Original`, `1080p`, `1440p`, `4K`, or custom dimensions up to `16384 px` in PNG, JPEG, or WebP, automatically remembering last export/unpack directories, image format, resolution preset/custom size, TEX-to-PNG toggle, and unpack filter (`hd-export-preferences.json`):
  - **Video**: Uses optional `ffmpeg`/`ffprobe` on `PATH` for fast-seek extraction with automatic Windows `MediaComposition` fallback and an interactive filmstrip timeline picker.
  - **Scene**: Launches an isolated Wallpaper Engine render window (`WPEOverlappedWallpaper`) and captures the full shader composite via `PrintWindow` without altering your active desktop or WE `config.json`.
  - **Web**: Resolves local entry URIs and captures high-resolution static frames via WebView2.
- **Built-In Pure C# PKG/TEX Unpacker**: Clean-room streaming C# unpacker with **zero external `RePKG.exe` dependency**. Parses `.pkg`/`.mpkg` (`PKGV0001`–`PKGV0022`) and decodes `.tex` (`TEXV`/`TEXI`/`TEXB` v1–v4: `DXT1`/`DXT3`/`DXT5`, `RGBA8888`/`RG88`/`R8`, LZ4 blocks, and embedded BMP/JPEG/PNG/GIF/WebP/MP4 containers) with path-traversal and Windows reserved-name validation, category tabs, live 4K TEX preview, and one-click PNG export.

![HD Wallpaper Exporter and built-in pure C# PKG/TEX unpacker](media/v10-hd-export.png)

### 5. Adaptive Glass Material, Custom Theme Presets, Face Cropper & OKLCH Readability

- **5 Window Materials & Live Liquid Glass Across All 8 Secondary Windows**: Supports `Solid`, `Mica`, `Acrylic`, `Blur`, and `Glass`, plus optional x64 live desktop refraction (`wall_glass.dll`, disabled by default; local GPU sampling only, never saved or uploaded). All 8 standalone secondary windows (Studio V2, Bilibili Importer, Random Pick Deck, Usage Stats & Data Vault, HD Export & Unpacker, Theme Cropper, Workshop Browser, and Similar Wallpapers Comparison) integrate `wall_glass.dll` DComp live glass with a shared opacity floor, uncropped full-aspect previews, and **single-slot yield** so the main window yields automatically while a secondary window holds the slot. Global flyouts and dialogs share native acrylic tokens (falling back to solid in Low-Memory or High-Contrast modes). Configure left sidebar material inheritance, surface opacity (0–100), and artwork opacity (0–100) independently; the left-rail **Open WE** button dynamically extracts the live 48px icon from your local Wallpaper Engine executable (`wallpaper64.exe` / `wallpaper32.exe` / `launcher.exe`).
- **5 Built-In Themes, Full Custom Theme Presets & Flash-Free Wallpaper Follow**: Choose from 5 built-in themes (*Mono*, *Tokyo haze*, *Wild lakeside*, *Blue prism*, *Gilded gallery*) or apply any wallpaper as an app theme. Full **custom Theme Presets** (`theme-presets.json`, up to 200 presets) let you save multiple differently named looks per wallpaper with reference-counted artwork stored under `theme-presets/`, accessible from a horizontal `16:9` preset strip and the top-right palette quick-switcher without overwriting card layout or system behavior settings. Live follow syncs from Wallpaper Engine's `WallpaperEngineOverride.jpg` (with one-click WE config enable and safe restart), backed by `desktop-theme.anchor` to avoid cold-start flashes, per-wallpaper persistent overrides, and a configurable LRU theme cache (250 MB default).
- **3-Zone Adaptive Text Readability & Light-Wallpaper OKLCH Accent**: Samples perceptual luminance and texture variance separately across the **Header Banner**, **Left Sidebar Rail**, and **Main Content Area**, adapting ink contrast across dark, light, and translucent backdrops (including Light-Mode collapsed sticky headers and native titlebar buttons). Light wallpapers use public-domain Oklab/OKLCH adjustments for softer accent colors and pill-free secondary count readability, attaching WinUI Composition `DropShadow` visuals only where needed (`Auto` / `AlwaysShadow` / `Off`).
- **Large-Canvas Face-Aware Cropper & Optional Procedural UI Sounds**: Frame top header and full-height sidebar backdrops independently with 100%–250% scroll zoom and one-click dual-ONNX face framing, plus custom app icon cropping. Optional procedural UI sound engine offers 5 synthesized packs plus custom WAV folders over shared-mode Win32 `waveOut` (auto-releases handles after 12s idle and disables automatically in Low-Memory Mode).

![Light translucent mode gallery demonstrating 3-zone adaptive dark-ink readability and crisp card browsing](media/v10-light-mode.png)

### 6. Random Pick Deck, Dual-Clock Usage Stats & 3-Layer Personal Data Vault

- **Random Pick Deck**: Draw 3, 6, 9, 12, or custom 1–48 fixed-16:9 cards from the current filter, full library, or a custom multi-facet pool (Works, Characters, Sets/Groups, Color Tone, Brightness, Complexity, Style). Supports **Pin & Reroll** (`Space`/`R`), **Unplayed-First** weighting, and **Quick 1v1 PK** head-to-head tournaments.
- **Dual-Clock Usage Statistics**: Records **Active Screen Time** (auto-pauses on display off, dim, or lock) and **Calendar Span** across restarts, keyed by Steam Workshop ID so library moves never erase history, with multi-metric leaderboards and a clean warming-up state when usage data is sparse.
- **3-Layer Personal Data Vault**:
  - **Layer 1 (Local Rolling Auto-Backup)**: Maintains `latest.wallarchivist-backup.zip` and 7 daily rolling snapshots under `%LOCALAPPDATA%\WallArchivist\AutoBackup\`.
  - **Layer 2 (Verified Single-File Archive)**: Bundles **38 curated personal JSON/state files** (tags, rules, overrides, history, appearance, session state, unified manual & smart sets, **scoped multi-pin ordering**, **custom Theme Presets and referenced artwork**, WE configs, **GPU FX profiles & recipes**, saved presets/memory for Bilibili, Workshop, batch rename, and HD export, usage stats, visual index, tour state, ignored similar pairs, playlists, and favorites; excludes heavy caches and DPAPI credentials) with per-file SHA-256 verification, ZipSlip checks, an 80 MB limit, pre-import rollback snapshots, and **Semantic Smart Merge** or **Replace** modes.
  - **Layer 3 (Cloud-Synced Folder Mirror)**: Mirrors backups automatically into any local cloud sync directory (OneDrive, Quark, Nutstore, iCloud Drive).
- **Library Maintenance Suite**: Includes the standalone liquid-glass **Similar Wallpapers Comparison** window (32×32 luminance Z-NCC + spatial chroma + multi-scale crop, joined `[<][Group][>]` navigation, `← / →` keys, `Esc` close, resolution/size advantage highlights, set/playlist reference warnings, keep-this/unsubscribe-others, persistent ignore), integrated **Health & Maintenance** tab inside Usage Stats (4 KPI cards, largest items, broken projects/previews, and safe orphaned JSON cleanup), **Unified Dual-Tab Playlists** (WallArchivist timed & WE native playlists in one dialog), and **Share Packs** (with one-click Everyone-only safe export).

![Random Pick Deck with fixed 16:9 cards, custom pool filtering, pin-and-reroll, and 1v1 PK mode](media/v10-random-deck.png)

![Dual-clock Usage Statistics dashboard and 3-layer Personal Data Vault](media/v10-usage-stats.png)

### 7. 9-Window Peeking-Mascot Spotlight Tours & Desktop Essentials

- **Peeking-Mascot Spotlight Tour Engine**: Continuous `PathGeometry` callout bubbles with EvenOdd live cutouts keeping target controls interactive, adaptive 4-way placement down to 310 DIP Dock mode, a peeking chibi mascot, full coverage across all **9 windows (38 total steps)** (Settings -> Help & guides in the main window and `?` in all 8 secondary windows), and **0 visuals / 0 bytes at rest**.
- **Cross-Restart Full Session Persistence**: Debounced (`400ms`) atomic `session-state.json` restores window mode (`Dock` / `Windowed` / `Fullscreen`), bounds, maximized state, sidebar state, active section, folder breadcrumb, per-level groupings, search/filters/ratings, sort rules, selected set, and scroll offset.
- **First-Close Prompt & Zero-UAC `--tray-start` Startup**: Asks once on initial close whether to minimize to tray or exit directly (adjustable anytime in Settings). Enabling Windows startup writes per-user `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` with `--tray-start` (zero UAC prompt and deferred maximize for zero startup flash).
- **Enriched System Tray, Quick Settings Flyout & Unified About/Updates Dialog**: Right-click tray controls for *Open Main Window*, *Toggle Edge Dock*, *Pick Random Wallpaper*, *Pause / Resume Desktop Filter (GPU FX)*, *Launch on Windows Startup*, and *Exit*, with Explorer taskbar-restart recovery. The bottom-left settings button opens a lightweight acrylic **Quick Settings** flyout (3 segmented switch tracks for color mode, language, and close behavior, startup toggle, plus 4 shortcuts to Appearance, Data Vault, Help, and the unified dual-tab **About & updates** dialog with Installed/Portable badges, in-app updates, and sanitized diagnostics export). All 7 standalone secondary windows support **`F1`** to open their dedicated shortcut cheat sheet.

![Interactive peeking-mascot spotlight tour highlighting live UI controls](media/v10-spotlight-tour.png)

<details>
<summary>All 9 windows covered by interactive spotlight tours (38 steps total)</summary>

| Window | Tour ID | Steps | Trigger |
| --- | --- | :---: | --- |
| Main Gallery & Navigation | `main-window` | 5 | Settings -> Help & guides -> Feature tour |
| Wallpaper Config Studio V2 & Desktop GPU FX | `wallpaper-config-studio` | 3 | Studio header `?` |
| Bilibili Watch-Later / Favorites Importer | `bilibili-import` | 6 | Top-right `?` |
| Random Pick Deck | `random-pick-deck` | 4 | Top-right `?` |
| Usage Stats & Personal Data Vault | `usage-stats` | 4 | Top-right `?` |
| HD Export & PKG/TEX Unpacker | `hd-export` | 6 | Top-right `?` |
| Visual Theme Cropper | `theme-cropper` | 4 | Dialog top-right `?` |
| Wallpaper Sets Manager | `wallpaper-sets` | 3 | View top-right `?` |
| Workshop Search, Links & Screenshot Import | `workshop-subscribe` | 3 | Top-right `?` |

</details>

## Architecture & Privacy Guarantees

- **Offline-First by Default**: Browsing, 13-facet classification, Visual V2 indexing, face framing, Desktop GPU FX, screenshot splitting/OCR, and PKG/TEX unpacking run 100% locally. Network requests occur only on explicit update checks, Community Catalog updates, Steam Workshop lookups, or Bilibili QR sign-in.
- **Credential Isolation & Sanitized Diagnostics**: Bilibili session cookies are DPAPI-encrypted (`CurrentUser`) and excluded from all exports, backups, and logs. Built-in diagnostic report exports strip local usernames and user profile paths automatically.
- **Atomic Writes & Zero Workshop Mutation**: Personal JSON stores and diff-only Wallpaper Engine `config.json` writes use atomic replacement with `.previous` snapshots. Browsing, organizing, and desktop filters never move or alter original Workshop media files.
- **Parallel Cold Start & Active Memory Trim**: Uses 7-way parallel cold start, streaming UTF-8 JSON parsing, and 24 `[GeneratedRegex]` patterns to keep startup crisp. ONNX sessions unload after 18s idle, UI audio handles release after 12s idle, and closing secondary windows or minimizing to tray invokes `MemoryTrimHelper` to clear realized bitmaps and reclaim working set / LOH memory. Low-Memory Mode caps the thumbnail cache at 36 images (128px decode) and pauses animated desktop filters.
- **Automated Verification & Early-Close Hardening**: Release x64 builds with 0 warnings alongside C# regression suites, Community Catalog schema/hash checks, and Python unit tests. Sets `System.Diagnostics.Debugger.IsSupported=false`, uses native WinRT image streams, and guards shutdown reentrancy / GIF decode cancellation to eliminate `.NET 10` `ComWrappers` early-close `0xc000027b` crashes.

## Build from Source & Verification

Requires **Windows 10/11 x64**, **.NET 10 SDK**, **Windows SDK**, and **Python 3** (optional: **Inno Setup 6** for the standard installer; **Rust toolchain** for `wall_glass.dll`).

### 1. Run Automated Checks

```powershell
# Run C# classification, visual search, Studio V2 / Desktop FX, export/unpack, and localization checks
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release

# Validate community classification catalog schema, Workshop IDs, and SHA-256 manifest
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community

# Run Python release & community script unit tests
python -m unittest discover -s tests -p "test_*.py"
```

### 2. (Optional) Build Native Desktop Refraction (`wall_glass.dll`)

Skipping this step does not affect building or running the application; Mica, Acrylic, Blur, and built-in Liquid Glass remain available:

```powershell
# See native/WallGlass/README.md for details
./native/WallGlass/Build.ps1
```

### 3. Build Installer & Portable Package

```powershell
# Publish self-contained Release x64, build Inno Setup installer WallArchivist-Setup-*-win-x64.exe, and create portable ZIP
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -BuildPortableZip

# Or publish the standalone portable folder directly
dotnet publish WallArchivist/WallArchivist.csproj -c Release -r win-x64 --self-contained true `
  -p:Platform=x64 -p:PublishProfile= -p:WindowsAppSDKSelfContained=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish/win-x64
```

## AI Harness Collaboration & Self-Customization

If you use a local AI Harness (Claude Code, Codex, Antigravity, Cursor, DeepSeek, etc.), pass the dedicated docs (also bundled right next to `WallArchivist.exe` in installer and portable packages) straight to your assistant:

- **Vision-based tagging for 2025–2026 works and characters**: By default, pass [AI-Classification.md](AI-Classification.md) (and the Chinese walkthrough [AI-Classification-Tutorial.md](AI-Classification-Tutorial.md)) to a local multimodal AI to read active profile rules and original Workshop `preview.*` covers read-only by `WorkshopId` (no manual export needed) and emit a validated `version: 1` `patch.json` for in-app preview & incremental merge. Exported batches or 20-grid contact sheets serve only as a fallback for web-only chats without local disk access. If connecting to the DeepSeek API for image recognition, pick `deepseek-flash` (**DeepSeek-V4.1-Flash**, OpenAI/Anthropic-compatible, ~384 tokens/image), not text-only `deepseek-chat` or `deepseek-reasoner`.
- **Architecture guide, bug fixes, and custom features**: Hand [AI-Developer-Guide.md](AI-Developer-Guide.md) (ZH) to your local AI Harness for the module map, data safety rules, static guard red lines, and verification commands.

## Documentation & Contributing

- **Documentation**: [User Guide (EN)](User-Guide.en.md) · [User Guide (ZH)](User-Guide.md) · [Classification & Query Syntax](library-classification.md) · [AI Classification Protocol](AI-Classification.md) · [AI Tutorial (ZH)](AI-Classification-Tutorial.md) · [AI Developer Guide (ZH)](AI-Developer-Guide.md) · [Community Catalog Guide](Community-Classification.md) · [Changelog](../CHANGELOG.md)
- **Issues & Pull Requests**: Report bugs or propose features via [GitHub Issues](https://github.com/cloverprof/wallpaper-collection-manager/issues), or open a [Pull Request](https://github.com/cloverprof/wallpaper-collection-manager/pulls).
- **Contribute Community Tags**: Export a compact tag-only pack via **Rules & data -> Share & contribute -> Export community contribution pack**, then submit via a [contribution issue](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml), email at [wallarchivist@163.com](mailto:wallarchivist@163.com), or a PR. Please do not upload personal profile archives.

## Acknowledgments & Third-Party Licenses

WallArchivist is open-sourced under the [MIT License](../LICENSE) and evolves from SpacervalLam's [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock). We gratefully acknowledge the following projects, model authors, standards, and tool maintainers (exact versions, SHA-256 model checksums, and asset attributions are recorded in **[docs/Attribution.md](Attribution.md)**):

| Project / Component | Author / Source | Role | License |
| --- | --- | --- | --- |
| [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock) | SpacervalLam | Original upstream foundation (copyright and MIT terms preserved) | MIT |
| [.NET 10 Runtime](https://github.com/dotnet/runtime) & `Microsoft.Extensions.DependencyInjection` (8.0.1) | .NET Foundation / Microsoft | Application runtime, BCL, and dependency injection container | MIT |
| [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) (v1.8) & [Microsoft.Windows.SDK.BuildTools](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools) | Microsoft | Modular native Windows desktop UI framework and WinRT build tools | MIT / Microsoft License |
| [Microsoft.Web.WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) (1.0.4370.26) | Microsoft | Web wallpaper HD export rendering and WinUI transitive dependency | Microsoft WebView2 SDK License |
| [Microsoft.ML.OnnxRuntime](https://github.com/microsoft/onnxruntime) (1.22.0) | Microsoft | CPU-only offline ONNX inference runtime | MIT |
| [deepghs/anime_face_detection](https://huggingface.co/deepghs/anime_face_detection) (`face_detect_v1.4_n`) | DeepGHS | Bundled offline anime/2D face detection model (`anime_face_v1.4_n.onnx`) | MIT |
| [OpenCV Zoo / face_detection_yunet](https://huggingface.co/opencv/face_detection_yunet) (`yunet_2023mar`) | Shiqi Yu / OpenCV | Bundled offline human face & eye-landmark model (`yunet_2023mar.onnx`) | MIT |
| [wkcn/TinyCLIP](https://github.com/wkcn/TinyCLIP) & [TinyCLIP-ViT-8M-ONNX](https://huggingface.co/onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX) | Microsoft / wkcn / onnx-community | Bundled offline multimodal feature extractor (`tinyclip_vit8m_uint8.onnx`) and precomputed scenery/style embedding banks | MIT |
| [RustyFiles `rf-glass`](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass) (v1.2.1) & `tomacco/amazing-glass` | Özer Güzel (`gelenmedya`) & Ivan Tomac | Optional native live desktop refraction module `wall_glass.dll` and upstream optical refraction model & presets | MIT |
| 18 Transitive Rust Crates | Crossbeam / dtolnay / Microsoft `windows-rs` | Build dependencies of `wall_glass.dll` (`crossbeam-channel`, `crossbeam-utils`, `log`, `proc-macro2`, `quote`, `syn`, `unicode-ident`, and 11 `windows-*` crates; full notices in [`native/WallGlass/NOTICES.txt`](../native/WallGlass/NOTICES.txt)) | MIT / Apache-2.0 / BSD-3-Clause / CC-BY-3.0 / Unicode |
| Oklab / OKLCH Color Space | Björn Ottosson | Light-wallpaper accent and readability math (`OklchColorMath.cs`) | Public Domain |
| [RePKG](https://github.com/notscuffed/repkg) & [RePKG.Neo](https://github.com/masterLazy/RePKG.Neo) | notscuffed / masterLazy | Format specification reference for `.pkg`/`.mpkg` and `.tex` (clean-room pure C# implementation in WallArchivist) | MIT |
| QR Code Standard (ISO/IEC 18004) | ISO/IEC | Clean-room pure C# QR encoder (`QrCodeEncoder.cs`, zero external QR libraries) | Public Standard |
| [FFmpeg (`ffmpeg` / `ffprobe`)](https://ffmpeg.org/) | FFmpeg Project | Not bundled; optionally invoked from user `PATH` for fast-seek video frame export (auto-falls back to Windows `MediaComposition`) | LGPL / GPL |
| [Inno Setup 6](https://github.com/jrsoftware/issrc) | Jordan Russell / Martijn Laan | Windows standard installer compiler (`WallArchivist-Setup-*-win-x64.exe`) | Inno Setup License |
| [Rust Toolchain](https://github.com/rust-lang/rust) & [Python 3](https://www.python.org/) | Rust / PSF | Optional native refraction build toolchain and stdlib-only release/community scripts | MIT / Apache-2.0 / PSF |
| Windows 10/11 Inbox Platform APIs | Microsoft | Direct3D 11 (`d3d11.dll`), DirectComposition (`dcomp.dll`), HLSL (`d3dcompiler_47.dll`), WIC, Windows OCR, `MediaComposition`, DPAPI (`crypt32.dll`), Win32 `waveOut` (`winmm.dll`), DWM | Windows OS Components |

- **Bundled Artwork & Icon Attribution**: The built-in app icon and peeking tour mascot reference a minimalist line-art sketch of **Shima Rin** from *Laid-Back Camp* (Afro). The 5 built-in themes use 4 hero backdrop PNGs and 12 texture tiles (16 PNGs total) supplied by the project provider, plus the solid-color *Mono* theme (full details in [Attribution.md](Attribution.md)).
- **Maintainer & Community Credits**: Thank you to project maintainer and initial catalog seed curator (`cloverprof`), all Community Catalog contributors, and Steam Workshop wallpaper creators. This open-source project was developed and verified with AI-assisted engineering.
- **Trademarks & Non-Affiliation**: Wallpaper Engine (Kristjan Skutta), Steam and Steam Workshop (Valve Corporation), Windows (Microsoft), and Bilibili are trademarks or services of their respective owners. WallArchivist is an independent third-party community tool with no official affiliation.
