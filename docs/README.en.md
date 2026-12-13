<div align="center">

[![WallArchivist for Wallpaper Engine. Watch the demo on Bilibili.](screenshots/bilibili-BV1K8C1zaEb5.jpg)](https://www.bilibili.com/video/BV1K8C1zaEb5/)

**[Download Windows x64](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [Quark mirror](https://pan.quark.cn/s/12e0425b6c56)**<br>[▶ Bilibili demo](https://www.bilibili.com/video/BV1K8C1zaEb5/) · [User guide](User-Guide.en.md) · [简体中文](../README.md)

</div>

# WallArchivist

Sometimes I forget the name of the wallpaper I want. Sometimes I remember it perfectly and get **26 results with the exact same title**.

Who downloads 2,267 wallpapers in Wallpaper Engine, anyway? Apparently I do.

I built **WallArchivist** to find them again. It’s a free, open source manager for Wallpaper Engine. Browse by character, series or scenery, or paste a screenshot from a recommendation video to look up the original on Steam Workshop.

**Getting started**　Install Steam and Wallpaper Engine, then download the [portable archive ending in `-win-x64.zip`](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest). Extract the whole archive and run `WallArchivist.exe`. The app opens in a sidebar. Use the window button at the top right to expand it. Choose **Settings → Language** to switch to English. The screenshots show the Chinese interface. [Upgrade instructions](User-Guide.en.md#start-or-upgrade) · [Changelog](../CHANGELOG.md)

## [▶ 00:12](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=12)　All I remember is Perlica

The wallpaper on the second folder is called [终末地（冬至）](https://steamcommunity.com/sharedfiles/filedetails/?id=3388636604). Perlica’s name is missing from the title, but the community catalog has her tag. In my library, **Folders → Arknights: Endfield → Perlica** narrows 28 wallpapers down to seven.

![WallArchivist v0.7.0 grouping Endfield wallpapers by character. The Perlica folder contains seven wallpapers.](screenshots/v07-folders.jpg)

Folders come from tags. You can also start with night scenes and then pick Wuthering Waves. One wallpaper can appear in several folders without taking up extra disk space.

## [▶ 00:20](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=20)　Play just these five tonight

With the G rating selected, I have 123 wallpapers from Punishing: Gray Raven. Ten feature Liv. Five are videos under 16 MB.

Press `Ctrl+F` and try the same search with English field names. Counts depend on your subscriptions and tags.

```text
work:战双帕弥什 char:丽芙 type:video size:<16m
```

![A recording of v0.7.0 narrowing 123 results to ten, then five, and opening the temporary slideshow menu](screenshots/v07-filter.webp)

Open the context menu on **Shuffle** to start a temporary slideshow. Your playlists stay intact. Use **Saved views** to keep the search, folder, rating filters and sort order for next time.

## [▶ 00:34](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=34)　26 wallpapers, one title

Choose **Names & prefixes → Smart by folder level**. In the full library, Liv, Bianca and Lucia now appear at the start of their respective titles. Open a character’s folder and the repeated name disappears.

![WallArchivist v0.7.0 showing character names before the matching Workshop titles](screenshots/v07-prefixes.jpg)

Only the local display names change. Workshop titles and files stay untouched.

## [▶ 01:04](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=64)　I saved the video but lost the link

Open **Workshop → Search & subscribe → Find from Screenshots** and press `Ctrl+V`. One screenshot can contain several wallpaper cards with titles and covers.

WallArchivist separates the cards and reads the titles and Workshop IDs locally with Windows OCR. Review the search terms, then choose **Batch search** to query Steam and compare covers. The screenshot stays on your computer.

![Workshop results for the violin wallpaper. The 91 MB version is already installed and the 115 MB version is over the limit.](screenshots/v07-cover-match.jpg)

The search found two versions of [the same violin scene](https://steamcommunity.com/sharedfiles/filedetails/?id=3782183942). The 115 MB version exceeded my 100 MB limit. The 91 MB version? **Already installed.**

<details>
<summary>See the full search window, batch subscriptions and unmatched results</summary>

![WallArchivist v0.7.0 showing the screenshot search dialog, filters and cover comparisons](screenshots/v07-screenshot-search.jpg)

- Compare larger previews and filter by type, rating and size. Choose **Subscribe & download selected** to confirm. The app skips duplicate IDs and wallpapers already installed or subscribed to.
- Export unmatched cards as a numbered contact sheet with a list of search terms. You can try different terms or ask your own AI tool to identify the images.
- Already have Workshop links? Paste item URLs, collection links, IDs or a chat message into **Batch links & collections**. You can also search for multiple titles, one per line.

</details>

## [▶ 01:20](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=80)　Who tagged all those wallpapers?

Someone had already tagged Perlica. You can use the **community catalog** without setting up an AI tool. The [catalog shipped with v0.7.0](../community/manifest.json) includes the following entries.

| Works | Characters | Scenery categories | Tagged Workshop IDs |
| :--: | :--: | :--: | :--: |
| **178** | **980** | **21** | **1,638** |

Open **Rules & data → Check community catalog updates** to get new tags. Manual edits take priority over personal rules, and personal rules take priority over community tags.

- **Fill gaps in your library.** Edit individual tags from a wallpaper’s context menu. For larger batches, export contact sheets, use [the classification instructions](AI-Classification.md) with your own AI tool, then preview and merge the changes. [Illustrated tutorial in Chinese](AI-Classification-Tutorial.md)
- **Contribute tags.** Choose **Rules & data → Share & contribute → Export community contribution pack**. Review the IDs, ratings, nickname and notes. [Open a contribution issue](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml), email [wallarchivist@163.com](mailto:wallarchivist@163.com) or follow the [contribution guide](Community-Classification.md) to submit a PR. Keep your personal profile private.

## Appearance and library tools

<details>
<summary><strong>Appearance</strong>　Desktop colors, glass, custom artwork and memory use</summary>

[▶ 00:44 Watch the theme demo](https://www.bilibili.com/video/BV1K8C1zaEb5/?t=44) · [Appearance guide](User-Guide.en.md#make-the-app-your-own)

The portable package includes .NET 10 and the Windows App SDK. Start with `WallArchivist.exe --windowed` to open a window directly. To recall the sidebar, move the pointer to the right edge of the screen.

Use the palette to choose from nine themes or pick a wallpaper from your library. Select a video frame, crop the header and sidebar separately, or click the portrait to change the app icon.

- **Follow desktop wallpaper** uses the still image that Wallpaper Engine exports to Windows. The header, sidebar and colors update together.
- **Liquid glass** refracts the app header. Live refraction is off by default. When enabled, it samples your screen locally without saving or uploading frames. Turn it off if the window disappears from recordings.
- **Low memory mode** keeps the colors but disables backdrop images, materials, screen capture and cover rotation.

</details>

<details>
<summary><strong>Search</strong>　Nine ways to group wallpapers, sorting and shortcuts</summary>

Use each grouping once along a folder path. Click a breadcrumb to go back or choose **All wallpapers** to include everything below the current folder. You can rename and merge work, character and scenery folders from their context menus.

| Group by | Where the tags come from |
| --- | --- |
| Work | Titles, aliases in multiple languages and Workshop ID assignments |
| Character | Character tags scoped to a series or game |
| Workshop author | Steam uploader information, available from **Rules & data** |
| Wallpaper type | Scene, video, web, app, preset or image in the project file |
| Scenery | Visual tags such as night, snow or coast |
| Workshop tag | Original tags from the Workshop and local project |
| Favorites | Local favorites and groups, plus Wallpaper Engine favorites, likes and dislikes |
| Title keyword | Frequent terms in titles and display names, with a search for rarer terms |
| Custom tag | Your own labels, such as “dual monitors” or “low brightness” |

Combine up to three of 11 sort criteria. Cards show the relevant values when you sort by size, date or Workshop popularity.

| Action | Shortcut or query |
| --- | --- |
| Search by text, Workshop URL or ID | `Ctrl+F` or `Ctrl+K` |
| Find video wallpapers | `type:video` |
| Find items missing a work tag | `is:unclassified` |
| Pick a random result | `Ctrl+Shift+R` |
| Go up one level | `Alt+↑` or `Backspace` |
| Undo tags, groups, rating overrides or hiding | `Ctrl+Z` (excludes Steam subscription changes) |

[Search syntax and examples](library-classification.md#进阶检索语法)

</details>

<details>
<summary><strong>Library</strong>　Similar wallpapers, storage, playlists, sharing and backups</summary>

- **Compare similar wallpapers** shows previews side by side with file sizes and favorites. **Library health inspector** checks for broken folders, missing previews, orphaned settings and large files.
- **Wallpaper sets** store references. Select wallpapers or folders to add them to a WallArchivist or local Wallpaper Engine playlist. Exit Wallpaper Engine from the tray when prompted before writing to its local playlists. You can save a cloud playlist as a local copy.
- **Wallpaper share packs** let friends import Workshop IDs, tags and optional folder layouts. Steam downloads the missing items they choose. Use a **community contribution pack** to submit tags for everyone.
- **Check subscriptions → Review tags** lets you review newly downloaded items. Imported AI classifications stay associated with Workshop IDs so missing tags can return after you subscribe again.
- **Rules & data → Backup & restore** exports settings and restores snapshots. Copy the entire profile to keep custom artwork and icons. The default location is `%LOCALAPPDATA%\WallArchivist`. Use `--profile "folder"` to choose another location.

</details>

**[Report a problem or request a feature](https://github.com/cloverprof/wallpaper-collection-manager/issues)　 · 　[Contribute code](https://github.com/cloverprof/wallpaper-collection-manager/pulls)　 · 　[Build from source](../README.md#从源码构建)**

## Credits and license

WallArchivist is an independent project developed with AI assistance and based on SpacervalLam’s [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock). It retains the original copyright and [MIT license](../LICENSE). Live refraction uses [rf-glass](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass) from RustyFiles. See the [WallGlass notices](../native/WallGlass/NOTICES.txt) and [artwork credits](Attribution.md).

The cover comes from the [project video](https://www.bilibili.com/video/BV1K8C1zaEb5/). The images here show v0.7.0 in use. The video also includes animated sequences. Thanks to the wallpaper artists. Steam, Wallpaper Engine and Workshop content belong to their respective owners.
