# WallArchivist

WallArchivist is an all-in-one Windows library manager for Wallpaper Engine, built for large collections with hundreds or thousands of subscriptions. Starting from WallpaperDock's sidebar and wallpaper switching, it adds multi-level tag classification, AI-assisted rule import/export, context-aware display prefixes, disk-size sorting and badges, in-place folder rename and merge, actionable similar-wallpaper deduplication, wallpaper sets, dual playlist editing, and a bilingual interface.

[Download for Windows x64](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [简体中文](../README.md) · [AI classification tutorial (Chinese)](AI-Classification-Tutorial.md) · [AI protocol (for AIs/agents)](AI-Classification.md)

![WallArchivist windowed gallery filtered to Everyone (G), showing wallpaper thumbnails, top-right disk size badges, and smart display prefixes](screenshots/library.jpg)

## Get started

1. Install Steam and Wallpaper Engine, and wait for Steam to finish downloading your Workshop subscriptions.
2. Download `WallArchivist-…-win-x64.zip` from [Releases](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) and extract all files to one folder.
3. Run `WallArchivist.exe`. WallArchivist scans your Steam libraries for downloaded Workshop wallpapers and caches metadata and folder sizes locally for fast subsequent startups. It opens in sidebar mode by default; switch to windowed mode from the tray menu or top-right window button (or launch directly with `--windowed`).

The portable ZIP bundles the .NET 10 and Windows App SDK runtimes. [Supported Windows versions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)

## Features

| What you want to do | Where to start |
| --- | --- |
| Browse by work, character, creator, or scenery | **Folders**, top search bar, **Search current folder** |
| Sort by size, dates, Steam popularity, Approved trophy, or random | **Sort** (11-dimension multi-level sort with context-aware card badges) |
| Show clean, context-aware title prefixes per folder level | **Prefixes & naming** |
| Rename or merge classification folders in place | Right-click a Work / Character / Scenery folder → **Rename category…** / **Merge into another category…** |
| Find visually similar wallpapers and unsubscribe directly | **Rules & data → Compare similar wallpapers** |
| Jump back to a saved path, age filter, and sort order | **Saved views** |
| Batch paste Workshop links/collections or search by name & cover | **Subscribe** (toolbar or **Rules & data → Workshop search & batch subscribe…**) |
| Share curated wallpapers & classifications for one-click friend import | **Rules & data → Export / Import wallpaper share pack…**, folder context menus |
| Tag newly downloaded subscriptions or find missing characters | **Check subscriptions → Review tags**, **Missing character tags** |
| Multi-select to tag, calculate total size, unsubscribe, or queue | **Multi-select**, **Wallpaper sets** |
| Edit WallArchivist or Wallpaper Engine playlists | **Playlists**, **Playlists → Wallpaper Engine playlists** |
| Export for multi-AI classification, paste-merge, or back up | **Rules & data** (compact/batch/contact-sheet export, **Merge AI rules from clipboard…**), gear **Settings** |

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
- **Dual search.** The top bar searches titles, display names, aliases, and tags (with Windows speech recognition via the microphone button); **Search current folder** filters folders at the current depth.

![Classification folders grouped by work with Everyone (G) filter enabled, showing real folder covers, item counts, disk size badges, and total library size](screenshots/classification.jpg)

### 11-dimension multi-level sorting, dynamic badges, and saved views

- **11-dimension multi-level sorting.** Click **Sort** to combine up to three tie-breaking rules across **Wallpaper count**, **Disk size**, **Name (alphabetical)**, **Subscription date**, **Created date (published)**, **Modified date (last updated)**, **Workshop subscribers**, **Workshop favorites**, **Workshop rating**, **Approved trophy**, and **Random** (ascending or descending). Steam Workshop timestamps and stats persist to `workshop.stats-cache.json` for instant subsequent sorting, while Approved trophies scan directly from `project.json` offline.
- **Context-aware top-right card badges.** Cards dynamically display the active primary sort metric (`K/M/G` disk size, subscribers, favorites, approval `%`, year-month/date, or `🏆 Approved`), while folder cards aggregate total size, top subscribers/favorites/rating, latest date, or approved wallpaper count. Badges hide automatically for Name/Count/Random sorting.
- **Live total size summaries.** The folder toolbar displays the deduplicated total disk usage of the current view (e.g., `· 58.9G`), and **Multi-select** dynamically sums the total size of all selected wallpapers and folders.
- **Saved views.** Save the current folder path, grouping, age rating filter, search text, and sort rules as a named view for one-click recall.

### Context-aware display prefixes & batch renaming

Open **Prefixes & naming** to automatically prepend helpful work/character context where needed—without repeating redundant names or modifying original Steam titles:

- **Three prefix modes:**
  - **Smart by folder level (recommended):** By default shows `Work · Character · Title` for root single items, `Character · Title` for single items inside a work folder, no prefix inside a character folder, and `Character · Title` in flat / All wallpapers view. Each level's tag list and order are fully customizable.
  - **Uniform prefix everywhere:** Applies one consistent tag combination across all levels.
  - **Off:** Shows clean original titles (or manual custom names).
- **Flexible separators & live preview:** Choose middle dot (`·`), full-width brackets (`【】`), square brackets (`[]`), hyphen, slash, vertical bar, space, or a custom separator with real-time multi-scenario previews.
- **Five-layer deduplication:** Automatically skips prefixes when the title already contains the tag name, matches a multilingual alias, repeats the current folder path, is shared by every item in the current folder/filter scope (such as flattened single-character folders), or belongs to a generic placeholder work (`topic-…`).
- **Fixed batch rename & restore:** Switch tabs inside the same dialog to preview and write fixed custom display names in bulk (whole library, current folder, filtered results, or selection) or restore original Workshop titles at any time.

![Prefixes and display name settings dialog showing context-aware folder level rules, deduplication options, and live previews](screenshots/prefix-rules.jpg)

### Tag review, new subscriptions, and actionable similar-wallpaper comparison

1. **Inspect tag evidence.** Right-click a wallpaper and choose **View tags** to see why each tag matched (title alias, imported rule, Workshop cache, visual evidence, or manual edit).
2. **Edit & protect manual tags.** Use **Edit tags…** to search by name or alias, add/remove tags, or create new work, character, scenery, and custom tags. Manual overrides live in `classification.manual.json` and survive future rule imports; click **Restore automatic tags** to reset.
3. **Workshop search, visual comparison & batch link/collection subscribe.** Click **Subscribe** in the toolbar (or **Rules & data → Workshop search & batch subscribe…**) to query Steam directly: paste mixed links, IDs, or Steam Workshop Collection URLs (auto-expanded) to subscribe immediately or preview covers first; or search by single/multi-line wallpaper names with sort options (including Trending 1d/7d/30d/365d, Last updated, Most subscribed, Top rated), type, and explicit on-the-spot age-rating checkboxes, one-click **Auto-subscribe #1**, visual cover/size/rating cards with rich hover tooltips, live Steam download progress tracking, optional auto-apply on single download, and automatic refresh into **Review tags**.
4. **Wallpaper share packs (export & one-click friend replication).** Export any folder, wallpaper set, filtered view, or full library via **Rules & data → Export wallpaper share pack…** (or right-click any category/set folder), choosing age ratings on the spot (R-18 unchecked by default; private favorites and local paths are never exported), optionally bundling nested set trees, custom display names, or a plain-text link list, or copying straight to clipboard. Recipients import via **Import wallpaper share pack…** or clipboard, choose ratings and work groups on the spot, and one-click subscribe missing wallpapers via Steam while non-destructively merging classifications and creating a dedicated Wallpaper Set.
5. **New subscription queue & gap finder.** After Steam finishes downloading, click **Check subscriptions** and review suggestions one by one in **Review tags**. Use **Missing character tags** to locate wallpapers that have a work tag but still lack a character tag.
6. **Batch actions & actionable similar-wallpaper deduplication.** Use **Multi-select** to bulk-add tags, edit favorites/groups, add folders to playlists, or batch-unsubscribe from Steam Workshop. Open **Rules & data → Compare similar wallpapers** to scan previews in the current view and inspect matching groups side by side with wallpaper type, `K/M/G` disk size, and favorite status—plus one-click **Set as wallpaper**, **Open folder**, **Workshop page**, and **Unsubscribe…** (automatically removing unsubscribed items and staying in the comparison dialog for the remaining groups).

### Wallpaper sets and dual playlist editing

**Wallpaper sets** let you organize custom multi-level folder hierarchies (e.g., `Work → Low brightness`) by picking individual wallpapers or importing existing classification categories with their subfolder structure. Sets store lightweight references rather than duplicating files.

1. **Queue anything.** Right-click a folder, multi-select folders and wallpapers, or select folders/sets inside **Wallpaper sets**, then click **Add to playlist**.
2. **Target either engine.** Add to WallArchivist's built-in timed playlists or directly to local Wallpaper Engine playlists; subfolders are expanded and duplicates are skipped automatically.
3. **Edit & schedule.** Open **Playlists** to manage WallArchivist's timed rotation (5 minutes to 2 hours or custom seconds, sequential or shuffle). Open **Playlists → Wallpaper Engine playlists** to inspect, rename, reorder, or prune local Wallpaper Engine playlists, or save Steam Cloud playlists as local copies (exit Wallpaper Engine from the tray when prompted before saving).

![WallArchivist playlist editor showing G-rated wallpapers and timed playback controls](screenshots/playlists.jpg)

### Sidebar mode, age ratings, bilingual UI, and performance

- **Shared window & sidebar state.** Window and sidebar modes share search, folder path, selection, and scroll position. Hover the right edge of the screen to summon a parked sidebar; fullscreen apps automatically park the sidebar and release thumbnail memory.
- **Age rating combinations & G-rated scenery mode.** Freely combine **Everyone (G)**, **Parental Guidance (PG-13)**, **Mature (R-18)**, and **Unknown rating** under **Age rating**. Turn on **G-rated scenery** (with an optional custom keyboard shortcut) to jump straight to general-audience scenery wallpapers and restore your prior filters on exit.
- **Multi-monitor & bilingual UI.** Choose target monitors when applying wallpapers. Switch between Simplified Chinese and English under **Settings → Language** (the app reopens automatically and remembers your preference).
- **Built for 2,000+ wallpaper libraries.** Parallel 8-thread scanning persists metadata and folder sizes to `workshop.scan-cache.json` for near-instant cold startups, paired with a 400-entry true LRU thumbnail cache and automatic non-blank frame fallback for dark-intro GIF previews.

![WallArchivist sidebar in English filtered to Everyone (G), displaying real folder covers and compact controls](screenshots/sidebar.jpg)

### Multi-AI classification and configuration backup

- **Built for every AI workflow (web chatboxes to coding agents).** Open **Rules & data → Export AI classification data…** and pick from four smart scopes (**Current filtered results**, **Unconfirmed works only**, **Known works missing characters**, or **Entire library**) plus three modes: **Compact delta-ready JSON** (omits historical `rules.items` to save 80%+ tokens), **Web chat batch prompt pack** (generates Round-1 alias expansion + 75-item TXT batches with pre-screened top-25 relevant work character rosters for 8K-output web chats like DeepSeek), or **Full legacy JSON**. Check **Also export numbered preview contact sheets (20/JPG + ready-to-paste vision prompts)** to generate `sheet-00X.jpg` alongside `00-vision-prompt.txt` for multimodal vision AIs, and optionally auto-open the output folder on completion.
- **One-click clipboard merge & anti-poisoning guardrails.** Copy an AI's delta JSON reply and choose **Rules & data → Merge AI rules from clipboard…** (auto-strips code fences, filters generic poison aliases like `4K`/`Live2D`/`wallpaper`, defaults 1-character CJK names to `requiresWork`, and aligns same-work character names/aliases to prevent duplicate splits), or use **Import classification rules…** in **Merge delta (recommended)** or **Replace all** mode without losing unmentioned rules or manual tag overrides. Docs are split into the human [AI classification tutorial](AI-Classification-Tutorial.md) (also reachable in-app via **Rules & data → Open AI classification tutorial**) and the pure machine-facing [AI-Classification.md](AI-Classification.md) protocol.
- **Backup & portable profiles.** Export or restore full configuration backups from **Rules & data** or the settings menu. The default profile lives in `%LOCALAPPDATA%\WallArchivist`; pass `--profile "path"` or set `WALLARCHIVIST_DATA_DIRECTORY` for isolated profiles.

## Build and license

See the [build commands](../README.md#从源码构建). WallArchivist is based on SpacervalLam's [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock). The original copyright and MIT license are in [LICENSE](../LICENSE). The portable ZIP includes licenses and notices for bundled components in `licenses/`.

WallArchivist is an independent third-party tool. Steam, Wallpaper Engine, and Workshop content belong to their respective owners.
