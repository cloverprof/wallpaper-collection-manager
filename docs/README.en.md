<div align="center">

<img src="../WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />

# WallArchivist

**Open-source Windows workbench for Wallpaper Engine: library organization, cross-language search, desktop GPU filters, and 4K export**

[![Latest Release](https://img.shields.io/github/v/release/cloverprof/wallpaper-collection-manager?display_name=tag&label=Release&color=2563eb)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-16a34a.svg)](../LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0284c7.svg)](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
[![Stack](https://img.shields.io/badge/.NET%2010%20%7C%20WinUI%203-512bd4.svg)](../WallArchivist/WallArchivist.csproj)
[![Offline & Local](https://img.shields.io/badge/Privacy-Local%20%26%20Offline-475569.svg)](Attribution.md)

[Download Latest (GitHub)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [Quark Mirror (China)](https://pan.quark.cn/s/12e0425b6c56) · [User Guide](User-Guide.en.md) · [Changelog](../CHANGELOG.md) · [简体中文](../README.md) · [Demo Video (Bilibili)](https://www.bilibili.com/video/BV1K8C1zaEb5/)

<br />

![WallArchivist v1.4.0: Open-source Wallpaper Engine workbench with Search v2 cross-language Workshop browser, 1:1 liquid-glass gallery, Bilibili V3 import, and Desktop GPU Atmosphere FX](media/v10-hero-concept-en.png)

</div>

## Overview

Once a Steam Workshop library grows to hundreds or thousands of Wallpaper Engine subscriptions, finding wallpapers by raw titles and folders gets tedious. **WallArchivist** is an open-source `.NET 10` and `WinUI 3` Windows desktop workbench that runs offline by default without moving or modifying original Workshop files.

It brings everyday wallpaper curation into one lightweight glass workspace:

- **14-Facet Organization & Search v2**: Composable 14-facet folders (including 14-class offline Object Element detection), 2,195 out-of-the-box community rules + 1,720 object annotations, local ONNX visual filtering, and Search v2 multi-keyword queries with automatic CN/EN/JP/Romaji alias expansion.
- **Discovery & Batch Import**: Built-in 3-channel Steam Workshop browser, Bilibili Watch-Later & Favorites concurrent importer, and `Ctrl+V` offline OCR screenshot batch search.
- **Framing Studio & Desktop GPU FX**: 4-tab liquid-glass tuning studio paired with a native D3D11 desktop atmosphere filter engine (0% steady-state GPU on static filters).
- **4K Export, Stats & Vault**: 4-type HD composite export, zero-dependency pure C# PKG/TEX unpacker, dual-clock usage stats, library health checks, and a 3-layer personal data vault.

## Quick Download & Install

> **Requirements**: Windows 10 (1809+) or Windows 11 x64 with Wallpaper Engine installed via Steam. Both packages bundle self-contained `.NET 10` and modular `Windows App SDK 1.8` runtimes (~46 MB of unused modules trimmed, no `DirectML.dll`), requiring zero separate runtime setup.

| Package | Filename | Highlights |
| --- | --- | --- |
| **Standard Installer (Recommended)** | `WallArchivist-Setup-1.4.0-win-x64.exe` | Built with Inno Setup 6. Installs per-user with **no UAC elevation required**; upgrades and uninstalls preserve personal profiles and automatic backups. |
| **Portable Archive** | `WallArchivist-1.4.0-win-x64.zip` | Extract to any writable folder and run `WallArchivist.exe`; supports `--windowed`, `--fullscreen`, `--tray-start`, and `--profile "<dir>"`. |

- **GitHub Releases (Primary)**: [Latest Release](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
- **Quark Cloud Drive Mirror (No extract code)**: [https://pan.quark.cn/s/12e0425b6c56](https://pan.quark.cn/s/12e0425b6c56)
- **In-App Lossless Updater**: Auto-detects installed vs. portable mode, enforces `.sha256` checksum verification with rollback protection, and preserves all settings in `%LOCALAPPDATA%\WallArchivist`.

Fresh installs launch with a curated liquid-glass preset and desktop wallpaper sync (never mutating existing configs), toggle between compact edge dock and windowed mode anytime, include interactive spotlight tours across all 9 core windows, prompt on first close for tray vs. exit, and switch between English and Simplified Chinese under **Settings -> Language**.

## Companion Overview

| Capability | Stock Wallpaper Engine | WallArchivist v1.4.0 |
| --- | --- | --- |
| **Organization & Cross-Language Search** | Workshop titles and manual folders | **14 composable facets** + Search v2 multi-keyword & CN/EN/JP/Romaji alias recall, 2,195 community rules + 1,720 object annotations, scoped multi-pin & 4-tier local ratings |
| **Workshop Browsing** | Paginated browsing inside Steam | **Built-in 3-channel Workshop browser** with cross-language search, tri-state include/exclude tags, hover 1-click subscribe, hidden-in-library counts & 380 DIP queue popover |
| **Framing & Desktop FX** | Per-wallpaper native properties | **4-tab glass Studio V2** with 3.5px precision scrubbers, 25 annotated LUTs & zero-dependency D3D11 desktop GPU FX (0% static GPU) |
| **External Discovery & Import** | Manual link-by-link subscribing | **Bilibili V3 concurrent importer** (checkpoint resume, cover diff, compilation grids) + `Ctrl+V` offline OCR screenshot batch search |
| **Offline Visual Filtering** | Metadata and manual tags | **6 bundled local visual assets** (~35.0 MB, incl. `TinyCLIP-ViT-8M`) for color tone, brightness, complexity, style & 14-class objects, auto-unloading after 18s idle |
| **HD Export & Unpacking** | Desktop rendering; unpacking via RePKG | **Image / Video / Scene / Web 4K export** + zero-dependency pure C# PKG/TEX unpacker |
| **Stats, Health & Vault** | Basic list and playlists | **Dual-clock stats + fast parallel health checks**, similar-wallpaper dedup, dual-tab playlists & 39-file 3-layer vault |
| **Privacy & Footprint** | Standard desktop playback | **100% local & offline by default**, DPAPI credentials, 6 reused secondary windows; W9 soak **7/7 green** (`16.65 MB` cold, `-5.5` handles/rnd, `0` crashes) |

## Core Features

### 1. 14-Facet Classification, Search v2 & Tag Organizer

- **14 Composable Classification Facets**: A two-column no-scrollbar picker pairs **9 semantic facets** (Work, Character, Workshop Author, Type, Scenery, Workshop Tag, Favorites, Title Keyword, Custom Tag) with **5 offline visual facets** (Color Tone, Brightness, Complexity, Style & Scale, Object Elements). Stack facets in any order with single-child flattening and zero file duplication.
- **Search v2 Multi-Keyword & Cross-Language Recall**: Works across both the **built-in Workshop browser** and your **local library**. Supports space-separated `AND`, `OR` (`|`), `"exact phrases"`, and `-exclude` filters. A bundled `258 KB` compressed offline alias pack covers `1,800` works and `6,500` characters (zero-allocation local span matching), expanding CN/EN/JP/Romaji variants automatically alongside the Workshop's persistent **Auto-search aliases** toggle and alias suggestion strip.
- **Bundled Community Catalog (`v2026.12.30.8`)**: Ships with the SHA-256 verified [Community Catalog](../community/manifest.json) plus `CommunityObjectPack.json` (1,720 curated 14-class object entries) under strict priority layering (**Manual Edits > Local Index > Community Pack > Offline ONNX**), upgrade-only online updates, and desensitized contribution packs. The 7 generic `topic-*` folders can be hidden or shown in **By Work** without affecting search:

  | Works | Characters | Scenery Themes | Curated Workshop IDs | Curated Object Entries |
  | :---: | :---: | :---: | :---: | :---: |
  | **179** (incl. 7 `topic-*`) | **988** | **31** | **2,195** | **1,720** (14 classes) |

- **1:1 Full-Cover Cards & 4 Scrim-Free Layouts**: Defaults to `1:1` full-cover cards with customizable aspect ratio (`1:1` / `4:3` / `16:9`), density (`Compact` / `Standard` / `Large`), and 4 scrim-free layouts (**Caption**, **Frosted Overlay**, **Clean Overlay**, **Minimal**). **Clean Overlay** renders crisp white ink with hardware glyph shadows instead of dark bars; folder cover rotation offers 6 matrix patterns and 5 transition speeds, pausing automatically in Low-Memory Mode.
- **Local ONNX Visual Classification, 14-Class Object Detection & Face Framing**: Bundles 3 CPU ONNX models (incl. `TinyCLIP-ViT-8M`) and 3 precomputed embedding banks (~35.0 MB total, no `DirectML.dll`, zero Python runtime), auto-unloading after **18 seconds** idle:
  - **Color Tone (12)**: blue, cyan, red, pink, orange, yellow, green, purple, monochrome, ivory, multicolor, unclassified
  - **Brightness (3)**: dark, balanced, bright
  - **Complexity (3)**: minimal, moderate, intricate
  - **Style & Scale (14 + unclassified)**: grand-epic, character-closeup, duo-group, ornate-painterly, anime-fresh, scifi-mecha, chinese-ink, high-fantasy, photorealistic, minimal-abstract, pixel-retro, dark-gothic, urban-city, nature-ecology, unclassified
  - **Object Elements (14 classes)**: buildings, sky, plants, umbrellas, vehicles, animals, and more, searchable across facets and scannable inline from Tag Organizer
- **Unified Wallpaper Sets & Scoped Ordered Multi-Pin**: Sidebar flows cleanly from **Pinned (`Ctrl+1..9`) -> nested Manual Sets -> dynamic Smart Sets**. Save active filters as a smart set or freeze a smart set into a manual set with one click. Every view and subfolder supports isolated ordered multi-pinning with a clean pill-free pin glyph.
- **4-Tier Local Ratings & Public Mode**: Unifies filtering across **Everyone / Mild / NSFW / R-18** (plus Unrated). Press `Ctrl+Shift+G` or use the system tray menu to toggle **Public Mode** (Everyone-only) across the main gallery, playlists, Workshop browser, and Random Pick Deck simultaneously; manual ratings always take precedence and Workshop `Mature` items are never silently downgraded from covers alone.
- **Dual-Mode Tag Organizer**: Open **Tag organizer** from the left rail to tag across 7 facets (Rating, Style, Work & Character, Scenery, Object Elements, Custom Tags, Wallpaper Sets) in **Multi-select** or **Brush** mode (`1–9` hotkeys). Items modified out of the active filter stay dimmed in place to prevent scroll jumps and share the 20-step `Ctrl+Z` undo stack.
- **Quick Look, Previous Wallpaper & AI Tagging**: Hover any card and press `Space` for a full-ratio liquid-glass Quick Look lightbox, press `Ctrl+Shift+B` to step back to your previous wallpaper, or hand local multimodal AI agents our read-only protocol (see [AI Classification Protocol](AI-Classification.md)).

![WallArchivist v1.4.0 main gallery in dark live liquid glass with 1:1 full-cover cards, integer typography, and left-rail Wallpaper Engine shortcut](media/v10-main-gallery.png)

<details>
<summary>Query syntax & keyboard shortcuts reference</summary>

| Query / Shortcut | Purpose |
| --- | --- |
| `Ctrl+F` / `Ctrl+K` | Focus search bar; Enter commits input as independent filter chips (`-term` excludes, `|` means OR, `"phrase"` exact match). Supports CN/EN/JP/Romaji aliases, Workshop URLs/IDs, voice search, and the `?` syntax helper |
| `work:"Violet Evergarden" type:video size:<16m` | Combine work, media type, and file-size filters (English and Chinese field prefixes supported) |
| `tone:blue brightness:dark style:anime-fresh -r18` | Combine Visual V2 facets with `-` exclusions (`tone:` / `brightness:` / `complexity:` / `style:`) |
| `is:unclassified` / `is:fav` | Filter untagged works or Wallpaper Engine favorites |
| `Space` / `Ctrl+Shift+B` | Press `Space` on a gallery card for full-ratio Quick Look (`←`/`→`/wheel browse, `Enter` apply); press `Ctrl+Shift+B` to return to the previous wallpaper |
| `Ctrl+Shift+R` / `Ctrl+Shift+G` | Apply a non-repeating random wallpaper from current results; `Ctrl+Shift+G` (or tray menu) toggles Public Mode |
| `Alt+↑` / `Backspace` / `Alt+←` `Alt+→` | Move up one folder level or navigate folder history |
| `Ctrl+Z` / `F1` (`Ctrl+/`) / `Esc` | Undo recent organization edits (20-step stack); press `F1` in the main window or any of the 7 secondary windows for its shortcut sheet; dismiss layers step by step |

See [Classification & Advanced Query Syntax](library-classification.md) for the complete specification.

</details>

### 2. Wallpaper Studio V2 & Native Desktop GPU Atmosphere FX

- **Translucent 4-Tab Workspace & Draft Safety**: Organizes controls into **Frame / Color / FX / Props** with adjustable **55%–100%** floating opacity or docked right-sidebar mode. Editing a non-active wallpaper saves a draft without switching your desktop until you click **Apply**.
- **3.5px Precision Scrubbers & Drag-to-Peek**: Lightroom-style 36 DIP scrubbers feature 3.5px low-glare color-gamut tracks, tabular numeric readouts, click-to-type exact entry, `Shift` fine scrubbing, and double-click reset. Dragging any live scrubber in floating mode automatically hides panels so you see desktop changes unobstructed.
- **Multi-Aspect Framing Canvas**: Models 16:10, 16:9, ultrawide, and taskbar areas with magnetic snap guides, `0.5%` micro-nudge, horizontal flip, and **5 Smart Fit presets** (Fill Center, Fill Top, Fill Bottom, Avoid Taskbar, and ONNX Face Center).
- **25 Annotated LUTs & Native Color Grading**: Browse all 25 built-in Wallpaper Engine LUTs with bilingual descriptions across 8 tone groups alongside brightness, contrast, saturation, hue shift, shadow mood curve, and LUT blend.
- **Native D3D11 / DirectComposition Desktop GPU Atmosphere FX**:
  - **Zero External Dependencies & Safe Layering**: Pure inbox Windows Direct3D 11 / DirectComposition rendering layered strictly above Wallpaper Engine and below desktop icons across Win10/11 and Windows 11 24H2.
  - **7 Presets & 10 Primary Scrubbers**: Includes *35mm Film*, *Morning Mist*, *Rainy Night*, *Night Eye-Care*, *Retro CRT*, *Amadeus Terminal* (dynamic flickering scanlines), and *Airy Pastel*, covering temperature, tint, vignette, film grain, scanlines, drift fog, and ambient dust motes.
  - **Power Guard & Shareable Recipes**: Static profiles render 1 frame with **0.0% steady-state GPU**. Animated effects auto-pause on lock screen, display off, fullscreen games, or occluded windows. Save combined recipes, share via JSON/Base64, or batch-apply by scope.

![Wallpaper Engine Studio V2 with translucent 4-tab workspace, active Desktop GPU Atmosphere FX, and 3.5px precision scrubbers](media/v10-studio-gpu-fx.png)

### 3. Built-In Workshop Browser, Bilibili V3 Import & Screenshot Search

- **Standalone Liquid-Glass Workshop Browser**:
  - **3-Channel Queries & Search v2 Auto-Alias**: Combines Steam native `ISteamUGC`, Web SSR, and an optional DPAPI-encrypted Steam Web API key. Typing a Chinese, English, Japanese, or Romaji title surfaces clickable alias chips and character pills for concurrent cross-language recall.
  - **Tri-State Tags & Filter Memory**: Include/exclude genre and trait tags, resolution/aspect filters, Steam age ratings, size caps, and 10 sort orders, with saved presets and filter memory (never persists keywords, R-18 rating, or API keys).
  - **1:1 Full-Cover Grid & 380 DIP Queue Popover**: Edge-free 1:1 covers with hover 1-click subscribe/apply and comfortable/compact density toggle. Active downloads stay tucked inside a compact 380 DIP title-bar popover without shrinking the gallery viewport, alongside hover GIF previews and collection expansion.
  - **Unified `WA-*` Diagnostics**: Clear error cards with redacted diagnostic copy and network troubleshooting links across Steam, Wallpaper Engine, Workshop HTTP, CDN, and disk errors.

![Built-in Steam Workshop browser in dark liquid glass showing Search v2 cross-language auto-alias strip, tri-state filters, and 1:1 cover grid](media/v10-workshop-browser.png)

- **Bilibili Watch-Later & Favorites Importer V3**:
  - **QR Sign-In & Offline JSON Bridge**: Pure C# QR login scans Watch Later and selected Favorite folders (cookies encrypted via DPAPI, excluded from backups and logs), or use the signed-out JSON bridge with an external AI agent.
  - **Concurrent Discovery & Bidirectional Cover Diff**: Runs 8–10x concurrent Workshop queries, recovers full descriptions and UP pinned replies, persists resumable checkpoints, and ranks candidates with multi-scale bidirectional cover matching.
  - **8 Plain-Language Buckets & 9-Slot Gentle-Arc Wheel**: Organizes videos into **Ready to subscribe / In library / Review / Cloud link only / Collections / No match / Other videos / History**, paired with a smooth 9-slot wheel and flash-free thumbnail cache.
  - **Non-Paginated Grid, `Space` Zoom Diff & Footprint Drawer**: Displays all candidates in an adaptive grid with `Space` `1x–4x` zoom comparison, `4×2` compilation grids with version switching, and a footer breakdown drawer for per-item locate, remove, and undo while keeping scanning strictly read-only.
- **Screenshot Batch Search & Bulk Links**: Press `Ctrl+V` in the main window or Workshop screenshot finder (or drag images in) to split cards locally and run offline Windows OCR before matching Workshop covers (raw screenshots never leave your PC).

![Bilibili Workbench V3 with 9-slot gentle-arc wheel, 8 plain-language buckets, tabular counters, and crisp dark liquid glass](media/v10-bilibili-import.png)

### 4. 4K Composite HD Export & Pure C# PKG/TEX Unpacker

- **4-Type HD Still Exporter**: Export **Image**, **Video**, **Scene**, and **Web** wallpapers at `Original`, `1080p`, `1440p`, `4K`, or custom sizes up to `16384 px` in PNG, JPEG, or WebP, automatically remembering folders and export options:
  - **Video**: Detects optional `ffmpeg` / `ffprobe` on `PATH` for fast extraction, falling back automatically to Windows `MediaComposition` with an interactive filmstrip frame bar.
  - **Scene**: Launches an isolated Wallpaper Engine render window to capture full shader output without touching your active desktop or WE config.
  - **Web**: Renders local entry pages cleanly via WebView2.
- **Built-In Pure C# PKG/TEX Unpacker**: Zero `RePKG.exe` dependency. Streams `.pkg`/`.mpkg` archives and decodes `.tex` (`DXT1/3/5`, `RGBA8888/RG88/R8`, LZ4 blocks, and embedded image/video containers) with category filtering, live 4K preview, and one-click PNG export.

![HD Wallpaper Exporter and built-in pure C# PKG/TEX unpacker showing live video preview, filmstrip timeline, and tabular resolution controls](media/v10-hd-export.png)

### 5. Adaptive Liquid Glass, Cuvii Typography & High-DPI / EN-US Polish

- **5 Window Materials & Crystal `surface = 0` Live Glass**: Supports Solid, Mica, Acrylic, Blur, and Liquid Glass, plus optional x64 live desktop refraction (`wall_glass.dll`, off by default). All standalone secondary windows share unified glass chrome with single-slot yield, true dark `surface = 0` transparency without milky haze, and crisp Light-mode frost readability.
- **5 Built-In Themes & Up to 200 Custom Presets**: Ships with 5 built-in themes (*Mono*, *Tokyo haze*, *Wild lakeside*, *Blue prism*, *Gilded gallery*) and up to 200 named custom presets. Enabling **Follow desktop wallpaper** syncs Wallpaper Engine's live wallpaper with cold-start anchor protection against theme flashes.
- **3-Zone Adaptive Readability & Cuvii Integer Typography**: Samples Header, Left Rail, and Main Content luminance separately with Oklab/OKLCH soft accents and conditional GPU shadows on bright wallpapers. Enforces an integer UI type scale (`11–28`), CJK-safe line heights, and `Tabular` aligned counters across stats, export, Studio V2, Bilibili, and Workshop, plus 125% high-DPI dialog sizing and 100% EN-US UI parity.
- **Face-Aware Theme Cropper & Optional UI Sounds**: Frame top banners and full-height sidebars independently with one-click dual-ONNX face centering, plus 5 optional Win32 `waveOut` procedural sound packs (releasing handles after 12s idle).

![Light translucent mode gallery with crisp white-mist liquid glass, adaptive dark-ink readability, and integer typography](media/v10-light-mode.png)

### 6. Random Pick Deck, Dual-Clock Usage Stats & 3-Layer Data Vault

- **Random Pick Deck**: Draw 3, 6, 9, 12, or custom 1–48 fixed-16:9 cards from the current filter, full library, or a custom multi-facet pool, with pin-and-reroll (`Space` / `R`), unplayed-first weighting, and **1v1 Quick PK**.
- **Dual-Clock Usage Statistics**: Keyed permanently by Steam Workshop ID, recording both **Active Screen Time** (auto-pauses on lock or display off) and **Calendar Span** across restarts, with tabular KPI cards and multi-metric leaderboards.
- **3-Layer Personal Data Vault**:
  - **Local Rolling Auto-Backup**: Keeps `latest.wallarchivist-backup.zip` and 7 daily snapshots under `%LOCALAPPDATA%\WallArchivist\AutoBackup\`.
  - **Verified Single-File Archive**: Bundles 39 curated personal configs, rules, object vision index, sets, pins, FX recipes, and preset artwork (excluding caches and DPAPI credentials) with SHA-256 verification, pre-import rollback snapshots, and Smart Merge / Replace modes.
  - **Cloud Sync Folder Mirror**: Mirrors backups automatically into local OneDrive, Quark, Nutstore, or iCloud Drive folders.
- **Library Maintenance Suite**: Includes the standalone **Similar Wallpapers Comparison** window (WIC/SIMD fast dedup with resolution/size highlights), integrated **Health & Maintenance** tab inside Usage Stats (parallel scan and safe orphan cleanup), unified dual-tab playlists, and share packs.

![Random Pick Deck with fixed 16:9 cards, crisp high-contrast active pill, custom pool filtering, and 1v1 PK](media/v10-random-deck.png)

![Dual-clock Usage Statistics Overview dashboard with tabular KPI cards, leaderboard, and 3-layer Personal Data Vault](media/v10-usage-stats.png)

### 7. 9-Window Spotlight Tours & Desktop Essentials

- **Peeking-Mascot Spotlight Tours**: Interactive live cutouts highlight controls across all 9 core windows (38 guided steps total) with zero footprint at rest; trigger from **Settings -> Help & guides** in the main window or `?` in every secondary window.
- **Full Cross-Restart Session Restore**: Automatically restores window/dock/fullscreen mode, bounds, active section, folder path, filters, sort rules, selected set, and scroll position.
- **Zero-UAC Startup & Enriched Tray**: Launching on Windows startup writes a per-user `--tray-start` entry without elevation. Right-click the tray for random wallpaper, previous wallpaper, Public Mode, pause/resume desktop GPU FX, and dock toggle; press **`F1`** in the main window or any of the 7 standalone secondary windows for its shortcut cheat sheet.

![Interactive peeking-mascot spotlight tour highlighting live UI controls across 9 windows](media/v10-spotlight-tour.png)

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

- **Offline-First by Default**: Browsing, 14-facet classification, Search v2 local alias expansion, Visual V2 indexing, face framing, Desktop GPU FX, screenshot OCR, and PKG/TEX unpacking run 100% locally; network traffic occurs only on explicit user actions.
- **Credential Isolation & Sanitized Diagnostics**: Bilibili session cookies and Steam Web API keys are encrypted via Windows DPAPI (`CurrentUser`) and excluded from backups, contribution packs, and logs. Exported diagnostic reports redact usernames and local profile paths automatically.
- **Atomic Writes & Zero Workshop Mutation**: Personal JSON stores and diff-only Wallpaper Engine config updates use atomic replacement with `.previous` backups; regular organizing never moves or alters original Workshop files.
- **7/7 Live Soak & Non-Destructive DComp Reuse**: Uses parallel cold start, streaming JSON parsing, active working-set trimming, 18s ONNX idle unload, 12s audio handle release, and non-destructive `SuspendForHide` DComp/LiveGlass reuse across all 6 heavy secondary windows. Passed **7/7 live soak gates** across 3 full cycles: `16.65 MB` cold WS, `60.63 MB` settled reuse WS, `-2.68 MB/rnd` private memory, **`-5.5 H/rnd`** handles (`Composition 63->63`, zero permanent DComp/Mutant/ALPC/Section growth), `0.55 s` clean exit, and `0` crashes.
- **Automated Verification & Crash Hardening**: Release x64 builds with 0 warnings alongside C# regression suites, Community Catalog verification, and Python unit tests. Hardened against Windows 11 WinRT WIC async cancellation AVs, Workshop `RO_E_CLOSED` races, and non-packaged WinUI 3 early-close reentrancy.

## Build from Source & Verification

Requires **Windows 10/11 x64**, **.NET 10 SDK**, **Windows SDK**, and **Python 3** (optional: **Inno Setup 6** for the installer; **Rust toolchain** for `wall_glass.dll`).

### 1. Run Automated Checks

```powershell
# Run C# classification, Search v2, visual search, Studio V2 / Desktop FX, export/unpack, and localization checks
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release

# Validate community classification catalog schema, Workshop IDs, and SHA-256 manifest
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community

# Run Python release, alias-pack, and community script unit tests
python -m unittest discover -s tests -p "test_*.py"
```

### 2. (Optional) Build Native Desktop Refraction (`wall_glass.dll`)

Skipping this step does not affect building or running the app; Mica, Acrylic, Blur, and built-in Liquid Glass remain available:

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

If you use a local AI Harness (Claude Code, Codex, Antigravity, Cursor, DeepSeek, etc.), hand the two dedicated guides (also bundled right next to `WallArchivist.exe`) directly to your assistant:

- **Vision-based tagging for 2025–2026 works and characters**: Pass [AI-Classification.md](AI-Classification.md) (and [AI-Classification-Tutorial.md](AI-Classification-Tutorial.md)) to a local multimodal AI to read active profile rules and Workshop `preview.*` covers read-only by Workshop ID and emit a validated `patch.json` for in-app preview and merge (web-only chats can use 20-grid contact sheet export as a fallback).
- **Architecture guide, bug fixes, and custom features**: Pass [AI-Developer-Guide.md](AI-Developer-Guide.md) (ZH) to your local AI Harness for the module map, local data conventions, static guard rules, and verification commands.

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
