# WallArchivist v1.0.0 User Guide

**To get started, open a Work inside Folders, then switch the next level grouping to Character or Mood.** WallArchivist reads your already-downloaded Steam Workshop Wallpaper Engine items in place; browsing, categorizing, applying display prefixes, overlaying desktop filters, and theming the app never move or modify original Workshop media files.

[简体中文](User-Guide.md) · [Classification Syntax](library-classification.md) · [AI Protocol](AI-Classification.md) · [Community Catalog](Community-Classification.md) · [Attributions](Attribution.md)

## 1. Install, Launch & Lossless Upgrades

1. Install Wallpaper Engine via Steam and let your subscribed wallpapers finish downloading.
2. Download a release package from [GitHub Releases](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) or the [Quark Mirror](https://pan.quark.cn/s/12e0425b6c56). Both packages bundle self-contained `.NET 10` and `Windows App SDK 1.8` runtimes:
   - **Standard Installer (Recommended)**: Run `WallArchivist-Setup-1.0.0-win-x64.exe`. Installs per-user into `%LOCALAPPDATA%\Programs\WallArchivist` with no UAC elevation required, creates shortcuts automatically, and preserves personal libraries and backups across upgrades and uninstalls.
   - **Portable ZIP**: Extract `WallArchivist-1.0.0-win-x64.zip` to any writable folder and launch `WallArchivist.exe`.
3. **Useful CLI Flags**:
   - `--windowed` opens as a standard window; `--fullscreen` opens maximized/fullscreen; `--tray-start` launches silently into the system tray with zero window flash.
   - `--profile "<dir>"` selects an isolated profile directory (overrides `WALLARCHIVIST_DATA_DIRECTORY` and sidecar `WallArchivist.profile.txt`).
4. **Daily Tray Behavior & Startup**:
   - Closing the window for the first time shows a one-time choice between **Minimize to tray** and **Exit** (changeable anytime under **Settings -> When closing window**).
   - Enabling **Settings -> Launch on Windows startup** writes a per-user `--tray-start` entry under `HKCU\...\Run` with zero UAC prompt.
   - Right-click the tray icon for quick actions: Open Main Window, Toggle Edge Dock, Pick Random Wallpaper, Pause / Resume Desktop Filter (GPU FX), Launch on Startup, and Exit.
5. **Lossless Updates**: Choose **Settings -> Check for updates** to auto-detect installed vs. portable mode, verify `.sha256` checksums, and upgrade without touching `%LOCALAPPDATA%\WallArchivist`. When upgrading a portable copy manually, exit from the tray first and keep your profile folder plus any sidecar `WallArchivist.profile.txt` or `WallArchivist.recovery.txt`.

## 2. 14-Facet Folders, 42-Dimension Offline Visual Search & Shortcuts

WallArchivist supports **14 composable classification facets**: 9 semantic/metadata facets (Work, Character, Workshop Author, Wallpaper Type, Scenery, Workshop Tag, Favorites, Title Keyword, Custom Tag) and 5 offline visual facets (Color Tone, Brightness, Complexity, Mood, Style & Scale, totaling 42 visual categories). Bundled ONNX models (TinyCLIP-ViT-8M) run locally on CPU and auto-unload after 18 seconds idle.

| Goal | How to Do It |
| --- | --- |
| Search & visual filtering | Press `Ctrl+F` or `Ctrl+K` to focus search; press Enter to commit input as independent filter chips and clear the box without affecting committed chips when editing or clearing draft text (prefix with `-`, e.g. `-landscape`, to exclude). You can also paste a Workshop URL/ID or click `?` to insert syntax tokens such as `work:"Violet Evergarden" type:video size:<16m`, `tone:blue brightness:dark mood:melancholic -r18`, `is:unclassified`, or `is:fav`. |
| Community catalog & updates | Bundles `v2026.12.24.3` (178 works / 978 characters / 21 scenery / 1,638 entries) with EN-ZH character normalization and official Chinese naming (preserving aliases). Online checks use strict **upgrade-only** numeric version comparisons to prevent false downgrade prompts. |
| Multi-level folders | Pick a grouping in **Folders**, open a folder, and pick another facet for the next level. Scrolling collapses the header into a 48 / 42 DIP sticky bar. Use `Alt+↑` or `Backspace` to go up, `Alt+←/→` for history, and `Enter` to open or apply. |
| Filters, sorting & Saved Views | Combine age ratings (G / PG-13 / R-18 / Unrated), Unclassified works, and WE favorites in **Filters**; stack up to 3 of 11 metrics in **Sort**; save presets in **Saved views** and pin them to the sidebar for `Ctrl+1..9` switching. |
| Random shuffle & slideshow | Click the toolbar Shuffle button or press `Ctrl+Shift+R` for a non-repeating random wallpaper from the current filter. Right-click Shuffle to start an in-memory temporary slideshow without modifying saved playlists. |
| Multi-select & undo | Turn on **Multi-select** to select wallpapers or entire folders for batch tag edits, resetting overrides, confirming pending tags, toggling R-18, or adding to sets/playlists. Press `Ctrl+Z` for 20-step undo. |
| Card layout & folder hierarchy | The gallery defaults to `1:1` full-cover cards. Customize aspect ratio (`1:1` / `4:3` / `16:9`), density (`Compact` / `Standard` / `Large`), info layout (`Overlay` / `Footer` / `Minimal`), title lines (`1–2`), and type/size/rating badges under **Appearance & performance**. Folders use larger bold titles with contrast scrims. Classification folds CJK trailing noise suffixes, suppresses short-term overlap on longer work/character names, and strips purely redundant work-name tails from display prefixes. |
| Quick WE launcher | The **Open WE** button in the left rail dynamically extracts the live icon from your local Wallpaper Engine executable (`wallpaper64.exe` / `wallpaper32.exe` / `launcher.exe`). |
| Shortcuts & Esc chain | Press `F1` or `Ctrl+/` for the full shortcuts cheat sheet; press `Esc` to step out of drawers, multi-select, or active filters. |

## 3. Discover & Subscribe: Built-In Workshop Browser, Bilibili Importer & Screenshot Search

### Built-In Workshop Browser

Open **Workshop** from the left rail to use the standalone liquid-glass browser window without switching back to Steam:

1. **3-Channel Discovery**: Combines Steam native `ISteamUGC`, Web SSR parsing, and an optional user-supplied Steam Web API key (encrypted at rest via Windows DPAPI `CurrentUser`, never saved in plaintext JSON).
2. **Tri-State Tags & Filters**: Toggle genre and trait tags between neutral, include, and exclude; filter by resolution/aspect (including dual/triple/ultrawide), age rating (G badge hidden by default, non-G shown neutrally), preset or custom MB size caps, and 10 sort orders (`Relevance`, `Trending Day/Week/Month/Year`, `Most Subscribed`, `Most Favorited`, `Top Rated`, `Most Recent`, `Last Updated`); save reusable filter presets.
3. **Previews, Collections & Download Queue**: Displays responsive `1:1` square cards with `HoverOnly`, `All`, or `Off` animated preview playback (automatically downgraded to static in Low-Memory Mode), expands collections for batch subscribing, and shows target-drive free space in the bottom queue dock.
4. **Error Codes & Anti-Spin Timeouts**: Network stalls time out cleanly instead of spinning forever. Diagnostics categorize Steam (`WA-STM-*`), Wallpaper Engine (`WA-WE-*`), Workshop HTTP/network (`WA-WS-*`), image CDN (`WA-CDN-001`), and disk/IO (`WA-DISK-001`/`WA-IO-001`) errors with one-click redacted clipboard copy. Network and CDN errors include a **Steamcommunity 302** reference link (watch for hosts conflicts if you also run a proxy).

### Bilibili Watch-Later / Favorites Importer

Open **Bilibili import** from the left navigation rail:

1. **Two Input Modes**: Click **QR sign-in** to scan a locally encoded ISO/IEC 18004 QR code (session cookies are encrypted via Windows DPAPI `CurrentUser` scope and never stored in plaintext), or stay signed out and use the **JSON / AI-Agent Bridge**.
2. **Scope & Caps**: Select Watch Later and/or specific Favorite folders, choose a scan limit (or Unlimited), and configure wallpaper type and file-size filters.
3. **V2 Fast/Zero-Miss Scan & Auto Checkpoint Restore**: Clicking **Start scan** runs **8–10x concurrent HTTP Steam Workshop discovery** with **75-ID batched metadata lookups** (zero native SteamAPI churn), recovers full Watch-Later descriptions beyond the **255-character truncation limit**, parses pinned and non-pinned UP self-replies, and flags hidden compilations and cloud-drive-only bait links. Progress persists to `bilibili-harvest-checkpoint.json` (zero cookies stored) and auto-restores immediately on reopen.
4. **Side-by-Side Comparison, Tri-Pane HD Zoom & Safe Cleanup**: Scanning is strictly read-only (with Dry-Run support). Multi-candidate cards display **Author, Subscribers, Honest Approval Rating, Type / Size / Resolution / Age Rating**, and functional traits led by `#1 Customizable` side by side. Open the **Tri-Pane HD Comparison Zoom Inspector** (Bilibili source / Pinned reference / Active candidate, `1x–4x` zoom, `1`–`6` and arrow keys) to verify details before subscribing and optionally removing only explicitly checked entries with cleanup history logging.

### Find from Screenshots & Bulk Links

Open **Workshop -> Search & subscribe**:

- **Find from Screenshots**: Press `Ctrl+V` to paste single or multi-card wallpaper recommendation screenshots (or pick local image files). WallArchivist splits cards locally and runs offline Windows OCR before querying Steam covers; raw screenshots are never uploaded. Unmatched cards export to a numbered collage and search list.
- **Bulk Links / Collections**: Paste Workshop URLs, collections, or raw chat logs to parse, deduplicate, filter by type/size, and preview animated GIF covers.

## 4. Wallpaper Studio V2 & Native Desktop GPU Atmosphere Engine

Open **Wallpaper studio** from the left rail (or right-click any wallpaper) in either floating or docked right-sidebar mode:

- **4-Tab Workspace & Non-Active Draft Safety**: Organizes controls into **Frame / Color / FX / Props** tabs on a clean solid-backed surface (94%–100% opacity, zero stacked transparency washout). Editing a wallpaper that is not currently active saves a draft without switching your live desktop; click **Apply** when ready.
- **36 DIP Semantic Gradient Scrubbers & Drag-to-Peek Live Preview**: Every numeric control uses a 36 DIP `StudioScrubberBar` with semantic color ramps; hold **`Shift`** to fine-scrub, **double-click** (or press `Delete`) to reset, or press **`F2`** for exact numeric entry. Dragging any live scrubber in floating mode activates **Drag-to-Peek** (hiding studio chrome and cloaking the main window so desktop changes remain 100% unobstructed), paired with a dedicated header eye-peek button (click again or press `Esc` to return).
- **Interactive Framing Canvas**: Accurately models 16:10, 16:9, ultrawide, and multi-monitor layouts with a taskbar strip. Hold `Ctrl + scroll` to zoom the canvas while plain scrolling moves the panel. Includes magnetic snap guides, `0.5%` nudge, horizontal flip, and 5 Smart Fit presets (`FillCenter`, `FillTop`, `FillBottom`, `AvoidTaskbar`, and ONNX `FaceCenter`).
- **25 Annotated LUTs & Native Color Grading**: Browse all 25 Wallpaper Engine LUTs across 8 tone categories with bilingual descriptions, plus brightness, contrast, saturation, hue shift, and the `ShadowMood` shadow curve.
- **Native D3D11 / DirectComposition `WorkerW` Desktop GPU FX**:
  - Uses inbox Windows Direct3D 11 and DirectComposition with zero external dependencies, layering click-through shaders strictly above Wallpaper Engine and below desktop icons (Win10/11 and Win11 24H2 supported).
  - Includes **6 built-in presets** (*35mm Film*, *Morning Mist*, *Rainy Night*, *Night Eye-Care*, *Retro CRT*, *Airy Pastel*) and 3 slider groups (10 primary / 22 total parameters: Color & Tone, Film & CRT Texture, Static Mist / 4-octave FBM Dynamic Drift Fog / Parallax Dust & Bokeh Motes).
  - Static-only profiles render 1 frame (0.0% steady-state GPU). Animated profiles auto-pause and tear down idle GPU resources on Low-Memory Mode, lock screen, display off, fullscreen D3D games, or >=98% window occlusion. You can also toggle **Pause / Resume Desktop Filter** from the system tray.
  - Save combined GPU FX + WE native parameters as named recipes (shareable as JSON/Base64) or batch-apply across current filter results or aspect-ratio groups.

## 5. Random Pick Deck, Wallpaper Sets & Dual Playlists

- **Random Pick Deck**: Draw 3, 6, 9, 12, or custom 1–48 fixed-16:9 cards from the current filter, entire library, or a custom multi-facet pool (Works, Characters, Sets/Groups, Color Tone, Brightness, Mood, Style). Pin favorites and press `Space` or `R` to reroll the rest, enable **Unplayed-first** weighting, or run a **Quick 1v1 PK** bracket.
- **Wallpaper Sets & Playlists**: Sets support dedicated search, sorting, and instant random/slideshow playback. Playlists support both WallArchivist and native Wallpaper Engine playlists with per-monitor targeting.

## 6. HD Wallpaper Export & Pure C# PKG/TEX Unpacker

Right-click any wallpaper and choose **HD export / unpack**:

- **4-Type HD Still Exporter**: Export Image, Video, Scene, and Web wallpapers at `Original`, `1080p`, `1440p`, `4K`, or custom sizes up to `16384 px` (PNG, JPEG, or WebP).
  - Video wallpapers use optional `ffmpeg` / `ffprobe` on `PATH` for fast seek or fall back automatically to Windows `MediaComposition`, paired with a filmstrip frame picker.
  - Scene wallpapers launch an isolated standalone WE render window and capture full shader output via `PrintWindow` without touching your active desktop.
  - Web wallpapers render static frames via WebView2; click the empty preview stage to capture a preview or export directly.
- **Built-In Pure C# PKG/TEX Unpacker**: Zero external `RePKG.exe` needed. Streams `.pkg`/`.mpkg` archives and decodes `.tex` textures (DXT1/3/5, RGBA8888/RG88/R8, LZ4, embedded containers) with category filtering, live 4K preview, and one-click PNG export.

## 7. Appearance, Separate Sidebar Transparency, Face Cropper & Sounds

Click the palette icon or **Settings -> Appearance & performance**:

- **Themes & Follow Desktop Wallpaper**: Pick from 9 built-in themes, right-click any wallpaper to use as an app theme, or sync live from Wallpaper Engine's `WallpaperEngineOverride.jpg` (enable **Override wallpaper image** in WE, or use the one-click **Enable and restart WE** action). A `desktop-theme.anchor` startup state prevents stale-theme or stale-artwork flashes on cold start. Supports per-wallpaper overrides and a configurable LRU theme cache.
- **Face-Aware Cropper & Custom App Icon**: Open the large-canvas cropper to drag and zoom (100%–250%) top header and full-height sidebar framing independently, with one-click dual-ONNX face framing and custom icon import (PNG/JPG/WebP/ICO).
- **Window Materials & Live Glass on All 7 Secondary Windows**: Choose Solid, Mica, Acrylic, Blur, or Liquid Glass, plus optional x64 live desktop refraction (`wall_glass.dll`, off by default; local GPU sampling only, never saved/uploaded; disable if screen capture hides the window). All 7 secondary windows (Studio V2, Bilibili Importer, Random Pick Deck, Usage Stats & Data Vault, HD Export & Unpacker, Theme Cropper, and Workshop Browser) support `wall_glass.dll` DComp live glass with adaptive readability floors and single-slot yield (the main window yields automatically while a secondary window holds the slot). Configure sidebar material inheritance, surface opacity, and artwork opacity independently.
- **3-Zone Text Readability & Light Mode**: Samples Header, Left Rail, and Main Content luminance separately to maintain legible ink on dark, light, and translucent backdrops, attaching conditional GPU shadows only where needed (`Auto` / `AlwaysShadow` / `Off`).
- **Procedural UI Sounds & Low-Memory Mode**: Enable 5 built-in synthesized packs or a custom WAV folder over Win32 `waveOut` (12s idle handle release). Low-Memory Mode reduces thumbnail cache from 128 to 36 (128px decode) and pauses animated effects; minimizing to tray reclaims VRAM and compacts the LOH.

## 8. Usage Statistics, 3-Layer Personal Data Vault & Maintenance

- **Dual-Clock Usage Statistics**: Open **Usage stats** in the left rail to track **Active Screen Time** (auto-pauses when display is off/dimmed/locked) and **Calendar Span**, keyed by Steam Workshop ID so library relocations preserve history.
- **3-Layer Personal Data Vault** (switch to the **Data vault** tab in the same window):
  1. **Local Rolling Auto-Backup**: Maintains `latest.wallarchivist-backup.zip` and 7 daily snapshots in `%LOCALAPPDATA%\WallArchivist\AutoBackup\`.
  2. **Verified Migration Archive**: Exports/imports `.wallarchivist-backup.zip` covering 29 curated personal files (tags, rules, appearance, session state, sets, WE configs, GPU FX profiles/recipes, usage stats; excluding heavy caches and DPAPI credentials) with per-file SHA-256 checks, pre-import rollback snapshots, and semantic **Smart Merge** or **Replace** modes.
  3. **Cloud Sync Mirror**: Automatically mirrors backups to any local OneDrive, Quark, Nutstore, or iCloud Drive folder.
- **Tag Retention & Maintenance Tools**:
  - Manual edits take priority over personal rules and the Community Catalog. Removing or unsubscribing a wallpaper retains its Workshop-ID history in `classification.rules.json` and `classification.history.json`, automatically restoring tags if resubscribed.
  - **Rules & data** also includes **Compare similar wallpapers**, the read-only **Library health inspector** (broken `project.json`, missing previews, top-20 largest items, safe orphaned JSON cleanup), **Rollback snapshots**, and desensitized community contribution packs.

## 9. Interactive Spotlight Tours & Troubleshooting

All **9 core windows (38 guided steps)** feature a peeking-mascot interactive spotlight tour. Launch the 5-step main gallery tour anytime under **Settings -> Help & guides -> Beginner guide & feature tour**, and click `?` in the top-right corner of any of the 8 secondary windows to start its live walkthrough.

| Issue | What to Check |
| --- | --- |
| Library is empty or missing new downloads | Clear search and filters, verify Steam finished downloading, and click **Check subscriptions**. If using `--profile`, verify the path. |
| Desktop GPU FX appears inactive or paused | Verify Low-Memory Mode is off, check the tray menu for **Pause / Resume Desktop Filter**, and note that fullscreen games or >=98% window occlusion auto-pause animated effects. Static filters render 1 frame (0% GPU) by design. |
| Bilibili session does not auto-login or scan stopped midway | Bilibili cookies are bound to your current Windows user via DPAPI (re-scan QR on a new PC). Reopening the importer after closing resumes cleanly from `bilibili-harvest-checkpoint.json`. |
| Live refraction hides the window in screenshots/recording | Turn off **Appearance & performance -> Live desktop refraction**; Acrylic, Mica, Blur, and built-in Liquid Glass remain available. |
| Workshop shows `WA-WS-*` or covers show `WA-CDN-001` | Local network access to Steam Workshop or image CDNs failed (the app is not frozen). Try the built-in **Steamcommunity 302** reference link (check hosts conflicts if running alongside a proxy). For `WA-STM-*` or `WA-WE-*`, use the card action button to launch Steam/Wallpaper Engine or free disk space. |
| Will upgrading erase my personal data? | Standard installs live under `%LOCALAPPDATA%\Programs\WallArchivist` while personal data stays in `%LOCALAPPDATA%\WallArchivist`, preserved across upgrades and uninstalls. For portable copies, keep your profile directory and sidecar path files. |

[Project Homepage](https://github.com/cloverprof/wallpaper-collection-manager) · [Changelog](../CHANGELOG.md) · [Report an Issue](https://github.com/cloverprof/wallpaper-collection-manager/issues)
