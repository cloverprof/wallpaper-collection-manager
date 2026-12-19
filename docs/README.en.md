<div align="center">

<img src="../WallArchivist/Assets/Icons/WallArchivist.png" alt="WallArchivist Logo" width="92" />

# WallArchivist

**Open-source Windows workbench for organizing, searching, configuring, and exporting large Wallpaper Engine libraries**

[![Latest Release](https://img.shields.io/github/v/release/cloverprof/wallpaper-collection-manager?display_name=tag&label=Release&color=2563eb)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-16a34a.svg)](../LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0284c7.svg)](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
[![Stack](https://img.shields.io/badge/.NET%2010%20%7C%20WinUI%203-512bd4.svg)](../WallArchivist/WallArchivist.csproj)
[![Offline & Local](https://img.shields.io/badge/Privacy-Offline%20%26%20Open%20Source-475569.svg)](Attribution.md)

[Download (GitHub Releases)](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [Quark Mirror (China)](https://pan.quark.cn/s/12e0425b6c56) · [User Guide](User-Guide.en.md) · [Changelog](../CHANGELOG.md) · [简体中文](../README.md) · [Demo Video (Bilibili)](https://www.bilibili.com/video/BV1K8C1zaEb5/)

<br />

![WallArchivist v0.8.0 main gallery featuring full-height sidebar artwork, quiet trailing navigation glyphs, liquid-glass aesthetics, and categorized folders](media/v08-main-gallery.png)

</div>

---

## Overview

Once a Steam Workshop library grows into hundreds or thousands of Wallpaper Engine subscriptions, flat lists and raw titles stop scaling. **WallArchivist** is a free, open-source, local-first Windows desktop manager built on `.NET 10` and `WinUI 3`. Without moving or modifying your original Workshop files, it adds multi-level tag organization, 42-dimension offline visual search, Bilibili and screenshot-based Workshop discovery, a native Wallpaper Engine configuration studio, full-composite HD export with a pure C# PKG/TEX unpacker, and a three-layer personal data vault.

---

## Quick Download & Install

> **Requirements**: Windows 10 (1809+) or Windows 11 x64 with Steam and Wallpaper Engine installed. Both distribution packages bundle `.NET 10` and `Windows App SDK 1.8` runtimes—no separate runtime installation is required.

| Package | Filename | Highlights |
| --- | --- | --- |
| **Standard Installer (Recommended)** | `WallArchivist-Setup-<version>-win-x64.exe` | Built with Inno Setup 6. Installs per-user to `%LOCALAPPDATA%\Programs\WallArchivist` with **no UAC elevation required** (custom path and all-users options available). Preserves personal data across upgrades and uninstalls. |
| **Portable Archive** | `WallArchivist-<version>-win-x64.zip` | Extract to any writable folder and run `WallArchivist.exe`. Supports `--windowed` to launch directly into a full window and `--profile "<dir>"` for isolated profile directories. |

- **GitHub Releases (Primary)**: [Latest Release](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)
- **Quark Cloud Drive Mirror (No extract code)**: [https://pan.quark.cn/s/12e0425b6c56](https://pan.quark.cn/s/12e0425b6c56)
- **In-App Lossless Updater**: Checks GitHub Releases, verifies `.sha256` checksums before applying, automatically detects installed vs. portable mode, and keeps all personal tags, statistics, and appearance data in `%LOCALAPPDATA%\WallArchivist` intact.

WallArchivist starts as a compact edge sidebar by default (move the cursor to the right screen edge to recall it, or click the top-right window button to expand). Switch between English and Simplified Chinese anytime under **Settings → Language**. *(Note: Screenshots below show the Chinese UI; full English localization is built in.)*

---

## Why WallArchivist

| Capability | Stock Wallpaper Engine | WallArchivist |
| --- | --- | --- |
| **Library Organization & Search** | Flat list and manual folders tied to original titles; duplicate titles are hard to distinguish | 9 composable dynamic folder facets, bundled Community Catalog (1,638 curated IDs), smart hierarchical display prefixes, and structured query syntax |
| **Visual Tone & Mood Search** | No offline visual-style indexing | Built-in lightweight TinyCLIP offline classifier covering 42 categories across `tone:`, `brightness:`, `complexity:`, `mood:`, and `style:`, plus Saved Views |
| **16:10 Framing & Color Grading** | Manual numeric sliders per wallpaper without monitor geometry previews or scoped presets | Interactive 16:10 / multi-aspect framing canvas (magnetic snap, taskbar avoidance, ONNX face alignment), 25 annotated LUTs, custom recipes, and filter/aspect-scoped batch presets |
| **Workshop Discovery & Import** | Manual URL copy-pasting into Steam one item at a time | Dual-mode Bilibili Watch Later / Favorites import (4-tier matching + non-Workshop link detection) and `Ctrl+V` screenshot batch search via local Windows OCR & cover scoring |
| **HD Composite Export & Unpacking** | No native 4-type HD composite exporter; unpacking requires external RePKG CLI | Full-composite HD exporter (Image / Video / Scene / Web up to 4K or custom resolution) and built-in zero-dependency pure C# PKG/TEX unpacker |
| **Usage Stats & Cross-PC Migration** | No active-screen usage tracking or verified incremental profile sync | Dual-clock usage analytics (active screen time + calendar span, Workshop-ID keyed) and 3-layer personal data vault (rolling backups + SHA-256 archive + cloud mirror) |
| **Footprint & Privacy** | — | ~190–220 MB typical RAM (lower in Low-Memory Mode); ONNX models auto-unload after 18s idle (0 MB resting RAM); 100% local & offline by default |

---

## Feature Reference

### 1. Smart Classification, Community Catalog & 42-Dimension Visual Search

- **Composable 9-Facet Hierarchy & Bundled Community Catalog**: Drill down in any order across **Work, Character, Workshop Author, Wallpaper Type, Scenery, Workshop Tag, Favorites, Title Keyword, and Custom Tag**. A single wallpaper can appear in multiple virtual folders with zero file duplication. The bundled [Community Catalog](../community/manifest.json) works out of the box without configuring any external AI:

  | Works | Characters | Scenery Categories | Curated Workshop IDs |
  | :---: | :---: | :---: | :---: |
  | **178** | **980** | **21** | **1,638** |

  Tag resolution enforces strict layering: **Manual Edits > Personal Rules > Community Catalog**, so community updates never overwrite your manual fixes. For untagged items, export numbered contact sheets for your preferred vision model and merge diffs with a live impact preview (see [AI Classification Protocol](AI-Classification.md)).
- **42-Dimension Offline Visual Classification**: Powered by a quantized local TinyCLIP-ViT-8M model and pixel analyzer across five visual axes:
  - **Color Tone (10)**: `tone:blue`, cyan, red, pink, orange, yellow, green, purple, monochrome, ivory
  - **Brightness (3)**: `brightness:dark`, balanced, bright
  - **Complexity (3)**: `complexity:minimal`, moderate, intricate
  - **Mood (12)**: `mood:melancholic`, healing, dark-brooding, dreamy, epic-intense, cyber-neon, fresh-breezy, mysterious, romantic, solitary, retro-nostalgic, lively-playful
  - **Style & Scale (14)**: `style:grand-epic`, character-closeup, duo-group, ornate-painterly, anime-fresh, scifi-mecha, chinese-ink, high-fantasy, photorealistic, minimal-abstract, pixel-retro, dark-gothic, urban-city, nature-ecology
- **Structured Search, Saved Views & Smart Prefixes**: Combine up to three of 11 sort criteria, pin **Saved Views** to the sidebar (`Ctrl+1..9` instant switch), enable **Smart Hierarchical Display Prefixes** (prepends character/work names in broad views and hides redundant prefixes inside matching folders without touching Workshop titles or files), and rely on a 20-step `Ctrl+Z` undo stack.

![Auto-collapsing 48px sticky header with active-context query pill maximizing vertical browsing space](media/v08-header-collapsed.png)

<details>
<summary>Query syntax & keyboard shortcuts reference</summary>

| Query / Shortcut | Purpose |
| --- | --- |
| `Ctrl+F` / `Ctrl+K` | Focus search bar; supports direct Workshop URLs/IDs and the `?` syntax helper |
| `work:战双帕弥什 char:丽芙 type:video size:<16m` | Combine work, character, media type, and file-size filters (supports both English and Chinese field prefixes) |
| `tone:blue brightness:dark mood:melancholic -r18` | Combine 42-dimension visual facets with `-` exclusions (`tone:` / `brightness:` / `complexity:` / `mood:` / `style:`) |
| `is:unclassified` / `is:fav` | Quickly filter untagged works or favorited wallpapers |
| `Ctrl+Shift+R` | Apply a non-repeating random wallpaper from current results; right-click Shuffle to launch an in-memory temporary slideshow |
| `Alt+↑` / `Backspace` / `Alt+←` `Alt+→` | Navigate up one folder level or move through folder history |
| `Ctrl+Z` / `F1` (`Ctrl+/`) / `Esc` | Undo recent tag/group/R-18/hide edits; open shortcuts cheat sheet; dismiss drawers or active modes |

See [Classification & Advanced Query Syntax](library-classification.md#进阶检索语法) for the complete reference.

</details>

---

### 2. Bilibili Watch Later / Favorites Import & Screenshot Batch Search

- **Dual-Mode Bilibili Wallpaper Importer**:
  - **Official QR Login**: Generates standard QR codes in pure C# to scan your Watch Later queue or specific Favorite folders. Session cookies are encrypted at rest with **Windows DPAPI (`CurrentUser` scope)**—never stored in plaintext.
  - **External JSON / AI Bridge Import**: Import structured video lists or AI-assisted hint payloads without signing in.
  - **4-Tier Matching Pipeline**: Resolves Workshop items via `Tier 1 Direct Workshop ID` → `Tier 2 Cleaned Title` → `Tier 3 Work/Character Alias Recall` → `Tier 4 Cover Visual/OCR Verification`, while automatically flagging cloud-drive-only posts (Quark, Baidu, 123pan, Aliyun, Lanzou, etc.) that do not link to real Steam Workshop entries.
  - **Controlled Cleanup & History**: Filter candidates by wallpaper type and file-size cap (50–500 MB, custom, or unlimited); optionally remove processed items from Watch Later or Favorites only after confirmed subscription, with persisted cleanup history.
- **Screenshot Batch Workshop Search & Bulk Links**:
  - Open **Workshop → Search & subscribe → Find from Screenshots** and press `Ctrl+V` (or select multiple images). WallArchivist splits multi-card screenshots locally, extracts titles and IDs via offline Windows OCR, and queries Steam only after review to score candidate covers. Original screenshots never leave your machine.
  - Supports animated GIF cover previews, automatic owned/subscribed deduplication, oversized-item flagging, numbered collage + search-list export for unmatched cards, and bulk Workshop URL / collection / chat-log parsing.

![Screenshot batch search dialog with type filters, size caps, and cover comparison](screenshots/v07-screenshot-search.jpg)

![Side-by-side cover comparison highlighting already-owned and over-size-limit versions](screenshots/v07-cover-match.jpg)

---

### 3. Native Wallpaper Engine Configuration Studio

- **Floating & Docked Workspace Modes**: Toggle between an auto-collapsing floating overlay for live desktop tuning and a docked sidebar mode for browsing and configuring side by side.
- **Interactive Multi-Aspect Framing Canvas**: Accurately models 16:10, 16:9, ultrawide, and multi-monitor work areas with **magnetic snap guides**, **automatic taskbar avoidance**, and **one-click ONNX face-aligned framing**.
- **25 Annotated LUT Presets & Custom Filter Recipes**: Browse all 25 built-in Wallpaper Engine LUTs with bilingual descriptions and tone categories, or craft custom recipes combining brightness, contrast, saturation, hue shift, an intuitive `ShadowMood` curve, and base LUT blending—saved persistently and shareable as JSON/Base64.
- **Scoped Modular Batch Presets**: Bundle framing, color, or audio adjustments into reusable presets and apply them across the **current filter results** or a specific **aspect-ratio group**, writing diff-only overrides cleanly to Wallpaper Engine `config.json`.

![Wallpaper Engine Configuration Studio V2 featuring the interactive monitor framing canvas, taskbar strip, 5 Smart Fit presets, and fine controls](media/v08-config-studio.png)

---

### 4. Full-Composite HD Wallpaper Exporter & Built-In Pure C# PKG/TEX Unpacker

- **4-Type HD Wallpaper Exporter**: Export **Image**, **Video**, **Scene**, and **Web** wallpapers at `Original`, `1080p`, `1440p`, `4K`, or custom dimensions up to `16384 px` (PNG, JPEG, or WebP):
  - **Video**: `ffmpeg` fast-seek with Windows `MediaComposition` fallback and an interactive filmstrip frame selector.
  - **Scene**: Launches an isolated standalone Wallpaper Engine render window and captures the full shader/effect composite via `PrintWindow`, never modifying your active desktop wallpaper or WE `config.json`.
  - **Web**: Resolves local entry URIs and captures native high-resolution frames via WebView2.
- **Built-In Pure C# PKG/TEX Unpacker**: Clean-room C# implementation with zero external `RePKG.exe` dependency. Streams `.pkg`/`.mpkg` (`PKGV0001`–`PKGV0022`) archives and decodes `.tex` (`TEXV`/`TEXI`/`TEXB` v1–v4, `DXT1`/`DXT3`/`DXT5`, `RGBA8888`/`RG88`/`R8`, LZ4 blocks, and embedded BMP/JPEG/PNG/GIF/WebP/MP4 containers) with strict bounds and path-traversal validation and zero full-archive RAM copies.

![HD Composite Exporter and built-in pure C# PKG/TEX unpacker with category filters, live 4K TEX previews, and PNG conversion](media/v08-tools-export-or-stats.png)

---

### 5. Visual Customization, Smart Framing & UI Craft

- **9 Built-In Themes & Instant Follow-Wallpaper Sync**: Pick from nine curated themes, right-click any wallpaper as an app theme, or sync the header, full-height sidebar backdrop, and palette automatically from Wallpaper Engine's exported still frame (`WallpaperEngineOverride.jpg`). Includes **per-wallpaper persistent theme overrides** and a manageable **LRU theme cache** (250 MB default cap).
- **Large Interactive Box-Drag Cropper**: Independently pan, zoom, and frame the top header and full-height sidebar backdrop (with adaptive legibility scrim) on a spacious interactive canvas, plus custom app icon cropping.
- **Offline ONNX Face-Aware Framing**: Uses bundled lightweight anime (`anime_face_v1.4_n.onnx`) and portrait (`yunet_2023mar.onnx`) detectors to prevent awkward head crops automatically, lazily loaded and unloaded after 18 seconds idle (0 MB resting RAM).
- **Window Materials, Fluid Motion & Optional Procedural UI Sounds**:
  - Supports Solid, Mica, Acrylic, Blur, and Liquid Glass materials, with an optional native `wall_glass.dll` live desktop refraction module on x64 (disabled by default; local GPU sampling only, never saved or uploaded).
  - Features an **auto-collapsing sticky header** with scroll hysteresis and **zero-flash double-buffered folder cover crossfades**.
  - Optional **procedural UI sound effects** with 5 built-in synthesized packs (*Soft Glass*, *Soft Tactile*, *Dewdrop*, *Soft Wood*, *Muted Synth*) plus custom WAV folder support over shared-mode Win32 `waveOut`, releasing all audio handles after 12 seconds idle.

![Large interactive visual cropper with corner-handle selection and real-proportion live sidebar and header previews](media/v08-visual-cropper.png)

---

### 6. Random Pick Deck, Dual-Clock Usage Stats & 3-Layer Personal Data Vault

- **Random Pick Deck**: Build custom selection pools across works, characters, tags, and 42-dimension visual mood/tone filters; draw batches of 3, 6, 9, or 12 cards with **Pin & Reroll**, **Unplayed-first weighting**, and a **Quick 1v1 PK** head-to-head picker.
- **Dual-Clock Usage Statistics**: Tracks both **Active Screen Time** (respecting display off/dimmed states) and **Calendar Span**, keyed by Steam Workshop ID so moving or reinstalling Steam libraries preserves history, with Composite, Active Screen, Calendar Span, and Switch Count rankings.
- **3-Layer Personal Data Vault & Cross-PC Migration**:
  - **Layer 1 (Local Rolling Auto-Backups)**: Maintains `latest` plus 7 rolling daily snapshots under `%LOCALAPPDATA%\WallArchivist\AutoBackup\`.
  - **Layer 2 (Verified Single-File Archive)**: One-click `.wallarchivist-backup.zip` export/import with per-file SHA-256 verification, ZipSlip protection, automatic pre-import rollback snapshots, and semantic **Merge** or **Replace** modes (heavy thumbnail/theme caches excluded).
  - **Layer 3 (Cloud-Synced Folder Mirror)**: Optionally mirrors backups into any local cloud sync directory (OneDrive, Quark, Nutstore, iCloud Drive, etc.).
- **Library Maintenance Suite**: Side-by-side **Similar Wallpaper Comparison** (32×32 luminance Z-NCC + spatial chroma + multi-scale crop matching, set/playlist reference warnings, persistent ignore), **Library Health Inspector** (read-only broken `project.json`, missing previews, orphaned config cleanup with `.previous` backups, top-20 disk usage), **Wallpaper Sets & Multi-Monitor Playlists**, **Share Packs**, and **Community Contribution Packs**.

![Random Pick Deck with pinned card, multi-scope custom pool drawer across Works, Characters, Sets, and 42-dimension Tone & Mood filters](media/v08-random-deck.png)

---

## Engineering & Privacy Guarantees

- **Local & Offline by Default**: Browsing, tagging, 42-dimension visual classification, face framing, screenshot splitting/OCR, and PKG/TEX unpacking run entirely locally. Network calls occur only when you explicitly check for updates, query Steam Workshop, or sign in to Bilibili.
- **DPAPI Credential Protection**: Bilibili session cookies are encrypted at rest via Windows DPAPI (`CurrentUser` scope) and excluded from exports, backups, and logs.
- **Atomic Writes & Pre-Change Backups**: Personal rules, tags, and Wallpaper Engine `config.json` writes use atomic replacement with `.previous` snapshots; browsing and organizing never move or delete Workshop files.
- **Bounded Memory & Auto-Reclaim**: Typical runtime footprint is ~190–220 MB. ONNX inference sessions auto-unload after 18s idle (0 MB resting RAM), UI sound handles release after 12s idle, minimizing/hiding to tray reclaims native bitmaps and compacts the LOH, and Low-Memory Mode caps the thumbnail cache at 36 images (down from 128).
- **Privacy-Sanitized Diagnostics**: The built-in diagnostics exporter automatically redacts local usernames and profile paths before saving reports.
- **Zero-Warning Release Builds**: Maintained with 0-warning Release compilation alongside automated C# regression tests, community catalog validation, and Python unit tests.

---

## Build from Source & Verification

Requires **Windows 10/11 x64**, **.NET 10 SDK**, **Windows SDK**, and **Python 3** (optional: **Inno Setup 6** for the standard installer; **Rust toolchain** for `wall_glass.dll`).

### 1. Run Verification & Regression Suites

```powershell
# Run C# classification, visual search, exporter/unpacker, and guide-example checks
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release

# Validate the community classification catalog schema, Workshop IDs, and manifest hash
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community

# Run Python unit tests
python -m unittest discover -s tests -p "test_*.py"
```

### 2. (Optional) Build Native Desktop Refraction (`wall_glass.dll`)

Skipping this step does not affect building or running the app (Mica, Acrylic, Blur, and header Liquid Glass remain available):

```powershell
# See native/WallGlass/README.md for details
./native/WallGlass/Build.ps1
```

### 3. Build Installer & Portable Package

```powershell
# Publish self-contained Release x64, compile WallArchivist-Setup-*-win-x64.exe, and build portable ZIP
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -BuildPortableZip

# Or publish the standalone portable directory directly
dotnet publish WallArchivist/WallArchivist.csproj -c Release -r win-x64 --self-contained true `
  -p:Platform=x64 -p:PublishProfile= -p:WindowsAppSDKSelfContained=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish/win-x64
```

---

## Documentation & Contributing

- **Documentation**: [User Guide (EN)](User-Guide.en.md) · [User Guide (ZH)](User-Guide.md) · [Classification & Query Syntax](library-classification.md) · [AI Classification Protocol](AI-Classification.md) · [AI Tutorial (ZH)](AI-Classification-Tutorial.md) · [Community Catalog Guide](Community-Classification.md) · [Changelog](../CHANGELOG.md)
- **Issues & Pull Requests**: Bug reports and feature requests are welcome via [GitHub Issues](https://github.com/cloverprof/wallpaper-collection-manager/issues), and code contributions via [Pull Requests](https://github.com/cloverprof/wallpaper-collection-manager/pulls).
- **Contribute Tags**: Export a compact tag-only pack from **Rules & data → Share & contribute → Export community contribution pack**, then submit via a [contribution issue](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml), email at [wallarchivist@163.com](mailto:wallarchivist@163.com), or a PR. Please do not upload personal profile archives.

---

## Acknowledgments & Third-Party Open-Source Licenses

WallArchivist is open-sourced under the [MIT License](../LICENSE) and builds upon SpacervalLam's [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock). We gratefully acknowledge the following open-source projects, model authors, and contributors. For exact versions, SHA-256 model checksums, all 19 Rust dependencies, and bundled artwork attributions, see **[docs/Attribution.md](Attribution.md)**:

| Project / Component | Role | License |
| --- | --- | --- |
| [SpacervalLam/wallpaperdock](https://github.com/SpacervalLam/wallpaperdock) | Original upstream foundation | MIT |
| [gelenmedya/rustyfiles (`rf-glass`)](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass) | Optional native live desktop refraction module `wall_glass.dll` (full crate notices in [`native/WallGlass/NOTICES.txt`](../native/WallGlass/NOTICES.txt)) | MIT |
| [deepghs/anime_face_detection](https://huggingface.co/deepghs/anime_face_detection) | Bundled offline anime face detection model (`anime_face_v1.4_n.onnx`) | MIT |
| [opencv/face_detection_yunet](https://huggingface.co/opencv/face_detection_yunet) | Bundled offline human face & eye-landmark detector (`yunet_2023mar.onnx`) | MIT |
| [wkcn/TinyCLIP](https://github.com/wkcn/TinyCLIP) / [onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX](https://huggingface.co/onnx-community/TinyCLIP-ViT-8M-16-Text-3M-YFCC15M-ONNX) | Bundled offline image feature extractor (`tinyclip_vit8m_uint8.onnx`) and precomputed scenery/vibe embedding banks | MIT |
| [notscuffed/repkg](https://github.com/notscuffed/repkg) & [masterLazy/RePKG.Neo](https://github.com/masterLazy/RePKG.Neo) | Binary format specification references for `.pkg`/`.mpkg` and `.tex` (implemented independently in pure C#) | MIT |
| [Microsoft.ML.OnnxRuntime](https://github.com/microsoft/onnxruntime) | Local CPU ONNX inference runtime | MIT |
| [.NET 10](https://github.com/dotnet/runtime) & [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) | Application runtime and native Windows desktop UI framework | MIT / Microsoft License |
| [Microsoft.Web.WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) | Web wallpaper HD export rendering and WinUI dependency | Microsoft WebView2 SDK License |
| [Inno Setup 6](https://github.com/jrsoftware/issrc) | Windows standard installer compiler | Inno Setup License |

Thank you to all Community Catalog contributors and Steam Workshop wallpaper creators. Bundled theme artwork and icon attributions are detailed in [Attribution.md](Attribution.md). Steam, Wallpaper Engine, and Workshop items remain the property of their respective owners.
