# WallArchivist

Search and organize your local Wallpaper Engine subscriptions by work, character, creator and scenery. Browse folders, find wallpapers from screenshots, manage subscriptions, collect wallpapers and build playlists without moving Workshop files.

[Download Windows x64](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [User guide](User-Guide.en.md) · [Changelog](../CHANGELOG.md) · [简体中文](../README.md) · [AI protocol](AI-Classification.md) · [Community catalog](Community-Classification.md)

## Get started

1. Let Steam finish downloading your Wallpaper Engine subscriptions. Extract the entire `-win-x64.zip` archive. Run `WallArchivist.exe` for the sidebar or add `--windowed` to start in a window. The portable package includes .NET 10 and Windows App SDK.
2. Use the chapter selector in the first-run guide. Reopen it under **Settings → Beginner guide & feature tour…**. Switch language in **Settings → Language**.
3. Browse **Folders**, press Ctrl+F or Ctrl+K for smart search (`type:video -r18`, `work:`, `is:unclassified`, or Workshop URLs), Ctrl+Shift+R for a filtered random pick, Ctrl+Z to undo edits, and Alt+↑/←/→ to navigate. The palette opens **Appearance & performance** (follows your Wallpaper Engine desktop wallpaper by default). See the [upgrade and profile instructions](User-Guide.en.md#start-or-upgrade) before replacing an installation.

| Quick start in the sidebar | Themes and colors | Optional desktop refraction |
| --- | --- | --- |
| ![English quick start](screenshots/v05-tour-en.png) | ![Theme picker](screenshots/v05-themes.png) | ![Material controls](screenshots/v05-materials.png) |

## Community catalog

Version 0.7.0 includes 178 works, 980 characters, 21 scenery categories and 1,638 Workshop ID assignments. Manual edits take priority over personal rules, which take priority over the community layer. At startup the app checks for a newer manifest. Choose **Update now** or **Rules & data → Check community catalog updates…** to fetch the catalog. You can also load a local file (with pre-apply library diff preview), restore the bundled version or disable this layer.

Use **Rules & data → Share & contribute** to export a contribution. Check Workshop IDs, ratings, nickname and notes before sharing. Send a reviewed file to `wallarchivist@163.com`, open a [contribution issue](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml), or follow the [submission guide](Community-Classification.md) to create a PR.

Personal AI classifications survive removal. Reinstall the same Workshop ID to recover missing tags. Whole-library contributions can include removed wallpapers. Review or opt out of the history before sharing. See the [user guide](User-Guide.en.md).

## Features

| What you want to do | Where to start |
| --- | --- |
| Browse by work, character, creator, or scenery & smart search | **Folders**, top search bar (`type:video -r18`, `work:`, `is:unclassified`, `size:>100m`, Workshop URLs), **Search current folder** |
| Random wallpaper or temporary slideshow from current filter | Toolbar **Shuffle button** (click / `Ctrl+Shift+R` for random; right-click for in-memory temporary slideshow) |
| Sort by size, dates, Steam popularity, Approved trophy, or random | **Sort** (11-dimension multi-level sort with context-aware card badges) |
| Show clean, context-aware title prefixes per folder level | **Names & prefixes** |
| Rename or merge classification folders in place | Right-click a Work / Character / Scenery folder → **Rename category…** / **Merge into another category…** |
| Find visually similar wallpapers and unsubscribe directly | **Rules & data → Compare similar wallpapers** (handles crops, zoom & brightness changes) |
| Scan broken folders, missing previews, orphan config & top disk hogs | **Rules & data → Library health inspector…** (read-only scan; never deletes wallpaper files) |
| Jump back to a saved path, age filter, and sort order | **Saved views** |
| Paste wallpaper-share screenshots to find matches, batch paste links/collections, or search by name | **Workshop → Search & subscribe** (`Ctrl+V` screenshot split, cover scoring, type & size caps, GIF previews, and unmatched AI collage export) |
| Share curated wallpapers & classifications for one-click friend import | **Rules & data → Share & contribute → Export / Import wallpaper share pack…**, folder context menus |
| Tag newly downloaded subscriptions or find missing characters | **Check subscriptions → Review tags**, **Filters → Missing character tags / Unclassified works only** |
| Folder-aware multi-select batch actions & `Ctrl+Z` undo | **Multi-select** (add/remove tags, clear overrides, R-18, groups, sets, playlists), **Wallpaper sets** |
| Edit WallArchivist or Wallpaper Engine playlists | **Playlists**, **Playlists → Wallpaper Engine playlists** |
| Hot-update shared community tags & keywords, or export desensitized contributions | **Rules & data → Check community catalog updates… / Export community contribution pack…** |
| Preview local library impact before import, AI export, or rollback snapshots | **Rules & data → AI & rules** or **Backup & restore → Rollback snapshots…** |

### Multi-level folders, in-place rename & merge, and search

Open **Folders** and pick a grouping dimension for the current level. Inside any folder, choose another dimension to drill down further—for example, **By Work → By Character**, or **By Scenery → By Wallpaper type**. Each dimension can be used once along a path.

A wallpaper with multiple tags can appear in multiple folders. Click any breadcrumb segment to jump back, or select **All wallpapers** to flatten the current folder and its subfolders. Redundant single-child folders are automatically flattened.

| Menu label | What it groups |
| --- | --- |
| **By Work** | A series, game, or IP. Matches canonical names and multilingual aliases in titles and display names, or explicit Workshop ID assignments. Unmatched items appear in **Unconfirmed work**. |
| **By Character** | Characters scoped to their works. Inside a work folder, only that work's characters are listed. Shared names can require a work match (`requiresWork`). |
| **By Workshop author** | Steam Workshop uploaders. Use **Rules & data → Fetch Workshop authors from Steam** to fetch public creator names and Workshop tags with 6-way concurrency, optional current-scope filtering, and automatic/manual direct-connection fallback. |
| **By Wallpaper type** | Project types from `project.json`: scene, video, web, application, preset, and image. |
| **By Scenery** | Visual themes such as rain, snow, night, forest, or coast. |
| **By Workshop tag** | Original tags from project files and Steam Workshop metadata (e.g., `Anime`, `Landscape`). |
| **By Favorites** | WallArchivist favorites and manual groups alongside Wallpaper Engine's local favorites, likes, and dislikes. |
| **By Title keyword** | Frequent title terms extracted from the library, plus on-the-fly matching for rare terms entered in **Search current folder**. |
| **By Custom tag** | Your own labels (e.g., `Low brightness`, `Dual monitor`, `Office`), editable individually, in bulk, or via imported rules. |

- **Right-click folder rename & merge.** Right-click any Work, Character, or Scenery folder to **Rename category…** or **Merge into another category…** (with keyword filtering for target folders). Changes are written atomically to `classification.rules.json`, can optionally preserve the old name as a matching alias, and automatically migrate item assignments and folder covers.
- **Rich wallpaper context menu.** Right-click any wallpaper to apply it (choosing a monitor on multi-display setups), open Wallpaper Engine's configuration UI (**Configure wallpaper…**), reveal files in File Explorer (**Open local folder**), open the **Steam Workshop page**, pin it as the current folder cover, inspect/edit tags, manage groups, toggle manual R18, or unsubscribe.
- **Smart search & folder filtering.** Press `Ctrl+F` or `Ctrl+K` to focus the top bar. Supports multi-term AND, quoted phrases, `-exclusions` (e.g., `-r18`, `-video`), structured prefixes (`type:`, `work:`, `char:`, `rating:`, `group:`, `is:unclassified`, `is:fav`, `size:>100m`), direct Workshop URLs/IDs, and Windows speech recognition via the microphone button. **Search current folder** filters folders at the current depth. Use `Alt+↑` / `Backspace` to go up, `Alt+←/→` for history, `Enter` to open/apply, and `Esc` to step back out of drawers, multi-select, or search.

### 11-dimension multi-level sorting, dynamic badges, and saved views

- **11-dimension multi-level sorting.** Click **Sort** to combine up to three tie-breaking rules across **Wallpaper count**, **Disk size**, **Name (alphabetical)**, **Subscription date**, **Created date (published)**, **Modified date (last updated)**, **Workshop subscribers**, **Workshop favorites**, **Workshop rating**, **Approved trophy**, and **Random** (ascending or descending). Steam Workshop timestamps and stats persist to `workshop.stats-cache.json` for instant subsequent sorting, while Approved trophies scan directly from `project.json` offline.
- **Context-aware top-right card badges.** Cards dynamically display the active primary sort metric (`K/M/G` disk size, subscribers, favorites, approval `%`, year-month/date, or `🏆 Approved`), while folder cards aggregate total size, top subscribers/favorites/rating, latest date, or approved wallpaper count. Badges hide automatically for Name/Count/Random sorting.
- **Live total size summaries.** The folder toolbar displays the deduplicated total disk usage of the current view (e.g., `· 58.9G`), and **Multi-select** dynamically sums the total size of all selected wallpapers and folders.
- **Saved views.** Save the current folder path, grouping, age rating filter, search text, and sort rules as a named view for one-click recall.
- **Filtered random pick & temporary slideshow.** Click the toolbar shuffle button (or press `Ctrl+Shift+R`) to pick a non-repeating random wallpaper from the current filter. Right-click the button to start an in-memory temporary slideshow of the current filtered set without modifying local playlists.

### Context-aware display prefixes & batch renaming

Open **Names & prefixes** to automatically prepend helpful work/character context where needed—without repeating redundant names or modifying original Steam titles:

- **Three prefix modes:**
  - **Smart by folder level (recommended):** By default shows `Work · Character · Title` for root single items, `Character · Title` for single items inside a work folder, no prefix inside a character folder, and `Character · Title` in flat / All wallpapers view. Each level's tag list and order are fully customizable.
  - **Uniform prefix everywhere:** Applies one consistent tag combination across all levels.
  - **Off:** Shows clean original titles (or manual custom names).
- **Flexible separators & live preview:** Choose middle dot (`·`), full-width brackets (`【】`), square brackets (`[]`), hyphen, slash, vertical bar, space, or a custom separator with real-time multi-scenario previews.
- **Five-layer deduplication:** Automatically skips prefixes when the title already contains the tag name, matches a multilingual alias, repeats the current folder path, is shared by every item in the current folder/filter scope (such as flattened single-character folders), or belongs to a generic placeholder work (`topic-…`).
- **Fixed batch rename & restore:** Switch tabs inside the same dialog to preview and write fixed custom display names in bulk (whole library, current folder, filtered results, or selection) or restore original Workshop titles at any time.

### Tag review, screenshot search, Workshop subscribe & library health

1. **Inspect tag evidence.** Right-click a wallpaper and choose **View tags** to see why each tag matched (title alias, imported rule, Workshop cache, visual evidence, or manual edit).
2. **Edit & protect manual tags.** Use **Edit tags…** to search by name or alias, add/remove tags, or create new work, character, scenery, and custom tags. Manual overrides live in `classification.manual.json` and survive future rule imports; click **Restore automatic tags** to reset.
3. **Screenshot batch wallpaper search (v0.7.0).** Open **Workshop → Search & subscribe → Find from screenshot** and press `Ctrl+V` to paste multi-card wallpaper-share screenshots (or add multiple local images). Local card detection and Windows OCR extract titles and Workshop IDs offline without uploading screenshots; cover visual scoring handles corner badges, crops, and brightness shifts, ranks duplicate-title wallpapers independently per card with side-by-side zoom comparison, merges duplicate IDs across sources, skips already-owned/subscribed items, and lets you export a numbered collage plus AI search prompt for unmatched cards.
4. **Workshop search, batch link/collection subscribe & type/size caps.** Click **Subscribe** in the toolbar (or **Workshop → Search & subscribe**) to query Steam directly with multi-select type filters (`Video / Scene / Web / Application`), optional file-size caps (`≤ 50 / 100 / 200 / 500 MB`, flagging over-limit entries in red and excluding them from batch selection), and animated GIF cover previews enabled by default. Paste mixed links, IDs, or Steam Workshop Collection URLs (auto-expanded) to subscribe immediately or preview covers first; or search by single/multi-line names with sort options (Trending 1d/7d/30d/365d, Last updated, Most subscribed, Top rated), one-click **Auto-subscribe #1**, live Steam download tracking, optional auto-apply on single download, and automatic refresh into **Review tags**.
5. **Wallpaper share packs (export & one-click friend replication).** Export any folder, wallpaper set, filtered view, or full library via **Rules & data → Share & contribute → Export wallpaper share pack…** (or right-click any category/set folder), choosing age ratings on the spot (R-18 unchecked by default; private favorites and local paths are never exported), optionally bundling nested set trees, custom display names, or a plain-text link list, or copying straight to clipboard. Recipients import via **Import wallpaper share pack…** or clipboard, choose ratings and work groups on the spot, and one-click subscribe missing wallpapers via Steam while non-destructively merging classifications and creating a dedicated Wallpaper Set.
6. **New subscription queue & gap filters.** After Steam finishes downloading, click **Check subscriptions** and review suggestions one by one in **Review tags**. Under **Filters**, quickly find **Missing character tags**, **Unclassified works only**, or **WE favorites only**.
7. **Folder-aware multi-select & `Ctrl+Z` undo.** Use **Multi-select** across both wallpapers and folders to bulk-add/remove tags, clear manual overrides, toggle R-18, edit favorites/groups, add to wallpaper sets or playlists, or batch-unsubscribe from Steam Workshop. Press `Ctrl+Z` to undo recent tag, group, R-18, or hide edits (20-step undo stack).
8. **Actionable similar-wallpaper deduplication & health inspector.** Open **Rules & data → Compare similar wallpapers** to detect visually similar duplicates across crops, zoom, and brightness changes and step through groups with **Previous / Next**. Each card displays wallpaper type, `K/M/G` disk size, and favorite status with one-click **Set as wallpaper**, **Open folder**, **Workshop page**, and **Unsubscribe…**. Open **Rules & data → Library health inspector…** for a read-only scan of broken/missing `project.json` folders, missing previews, orphan local config entries, and the top 20 largest wallpapers, with optional safe cleanup of checked orphan JSON entries (creating `.previous` backups; never deleting wallpaper files).

### Wallpaper sets and dual playlist editing

**Wallpaper sets** let you organize custom multi-level folder hierarchies (e.g., `Work → Low brightness`) by picking individual wallpapers or importing existing classification categories with their subfolder structure. Sets store lightweight references rather than duplicating files.

1. **Queue anything.** Right-click a folder, multi-select folders and wallpapers, or select folders/sets inside **Wallpaper sets**, then click **Add to playlist**.
2. **Target either engine.** Add to WallArchivist's built-in timed playlists or directly to local Wallpaper Engine playlists; subfolders are expanded and duplicates are skipped automatically.
3. **Edit & schedule.** Open **Playlists** to manage WallArchivist's timed rotation (5 minutes to 2 hours or custom seconds, sequential or shuffle). Open **Playlists → Wallpaper Engine playlists** to inspect, rename, reorder, or prune local Wallpaper Engine playlists, or save Steam Cloud playlists as local copies (exit Wallpaper Engine from the tray when prompted before saving).

### Sidebar mode, age ratings, bilingual UI, and performance

- **Follow desktop wallpaper & transparent title bar.** The window title bar shares the header backdrop. **Follow desktop wallpaper** is on by default, reading Wallpaper Engine's exported override image to sync header, sidebar artwork, and accent colors (colors only in low memory mode). If Wallpaper Engine's "Override wallpaper image" option is off, use the one-click setup button to back up WE config and enable it.
- **Appearance & performance** opens from the palette or Settings. Choose a scene and edit colors, or right-click a wallpaper and choose **Use as app theme…**. Video frames come from the original file. Scene and web projects briefly run in a [Wallpaper Engine pop-out](https://help.wallpaperengine.io/en/functionality/cli.html) and may play sound. Use trusted projects. You can also choose a local image. The profile stores one still and the settings in `appearance.json`.
- **Independent crops**. In a custom theme, select Header or Sidebar. Each remembers its own zoom and position. Sidebar artwork fades into the pane and can be hidden in Performance.
- **App icon**. Click the top-left portrait, or open Appearance & performance → App icon. Import PNG, JPEG, WebP or ICO, adjust the crop, and save. This updates the running window, taskbar and tray. The profile keeps independent copies. Existing shortcuts and pinned icons may still use the executable's built-in icon.
- **Materials**. Choose Solid, Mica, Acrylic, Blur or Liquid glass. Adjust the sliders or type numeric values. By default only the app's header is refracted. Optional [RustyFiles live glass](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass) uses the bundled renderer without installing RustyFiles. It samples the screen locally, without recording or uploading it. Some capture modes hide the window from screenshots and sharing. Switch off live glass to avoid this. Low memory mode turns off all backdrop materials and capture.
- **Performance** controls folder cover rotation. Mature and unrated covers are separate opt-ins. Rotation respects the active filters and skips pinned covers. Low memory mode keeps the colors, disables the scenery, glass capture and rotation, and limits the cache to 36 previews at 128 pixels tall.
- **Shared window & sidebar state.** Window and sidebar modes share search, folder path, selection, and scroll position. Hover the right edge of the screen to summon a parked sidebar; fullscreen apps automatically park the sidebar and release thumbnail memory.
- **Age rating combinations & G-rated scenery mode.** Freely combine **Everyone (G)**, **Parental Guidance (PG-13)**, **Mature (R-18)**, and **Unknown rating** under **Filters**. Turn on **G-rated scenery** (with an optional custom keyboard shortcut) to jump straight to general-audience scenery wallpapers and restore your prior filters on exit.
- **Multi-monitor & bilingual UI.** Choose target monitors when applying wallpapers. Switch between Simplified Chinese and English under **Settings → Language** (the app reopens automatically and remembers your preference).
- **Built for 2,000+ wallpaper libraries.** Single-pass deduplicated 8-thread scanning persists metadata and folder sizes to `workshop.scan-cache.json` for fast cold startups, paired with a 128-entry LRU thumbnail cache (36 in low memory mode), single-frame background GIF decoding with non-blank frame fallback, and automatic native bitmap / LOH reclamation when minimized or hidden to tray.


### AI classification and backup

Go to **Rules & data → AI & rules**. Export compact JSON for a local assistant, text batches of up to 75 rows for chat, or 20-cell sheets for image models. Only the current-results scope keeps active filters. Review your files before sharing. See the [illustrated tutorial in Chinese](AI-Classification-Tutorial.md) or [English protocol for AI agents](AI-Classification.md).

Preview local library impact (gained, changed, or lost tags) before applying with **Merge AI rules from clipboard…**, rule file import, or local community catalog import. When importing a file, choose incremental merge. Full replacement removes personal rules omitted from the file. Manual edits are stored separately. Use **Rules & data → Backup & restore** to export/restore configuration or **Rollback snapshots…** to revert `.previous` backups. Back up the full profile to preserve custom artwork and icons.

## Build and license

See the [build commands](../README.md#从源码构建). WallArchivist is based on SpacervalLam's [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock). The original copyright and MIT license are in [LICENSE](../LICENSE). The portable ZIP includes licenses and notices for bundled components in `licenses/`. Build [WallGlass](../native/WallGlass/README.md) before publishing for x64 to include optional live refraction. RustyFiles is not required at runtime. See [artwork credits](Attribution.md) and [WallGlass notices](../native/WallGlass/NOTICES.txt).

WallArchivist is an independent third-party tool. Steam, Wallpaper Engine, and Workshop content belong to their respective owners.
