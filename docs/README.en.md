# WallArchivist

WallArchivist is a Windows companion for Wallpaper Engine. It builds on WallpaperDock’s sidebar and wallpaper switching. It adds folder classification, AI rules, wallpaper sets, batch actions, playlist editing, and a bilingual interface.

[Download for Windows x64](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) · [简体中文](../README.md) · [AI classification guide](AI-Classification.md)

![WallArchivist wallpaper gallery with a sample library](screenshots/library.jpg)

## Get started

1. Install Steam and Wallpaper Engine. Wait for Steam to download your Workshop subscriptions.
2. Download the Windows x64 ZIP from [Releases](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest). Extract all files to one folder.
3. Open `WallArchivist.exe`. The app scans your Steam libraries for downloaded wallpapers. Use the tray menu to open the full window or sidebar.

The portable ZIP includes .NET and the Windows App SDK runtimes. [Supported Windows versions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)

## Features

### Browse and filter

Open **Folders** and choose a grouping for the current level. Open a folder and choose another grouping. For example, open a rain folder under **By Scenery**, then choose **By Wallpaper type** and open the video folder.

A wallpaper can appear in several folders when it has several tags. Choose any part of the folder path to go back. Select **All wallpapers** to include wallpapers from the current folder and its subfolders.

| Menu label | What it groups |
| --- | --- |
| **By Work** | A series, game, or other work. Rules match names and aliases in titles and display names. Imported rules can assign a work to a specific wallpaper. |
| **By Character** | Characters linked to their works. Inside a work folder, this view shows characters from that work. Rules can require a work match for shared names. |
| **By Workshop author** | The Steam Workshop uploader. Use **Rules & data → Fetch Workshop authors from Steam** to fill in public details. The app can show a Steam ID when a name is missing. |
| **By Wallpaper type** | The project type, such as scene, video, web, application, preset, or image. |
| **By Scenery** | Visual themes such as rain, snow, night, forest, or coast. Tags can come from title matches, imported rules, or manual edits. |
| **By Workshop tag** | Tags from the wallpaper project and Steam Workshop, such as `Anime` or `Landscape`. Use them to browse existing Workshop categories. |
| **By Favorites** | WallArchivist favorites, manual categories, and groups. This view also reads favorites, likes, and dislikes from Wallpaper Engine's local settings. |
| **By Title keyword** | Common terms from wallpaper titles. Enter a rare term in **Search current folder** to match it against titles and display names. |
| **By Custom tag** | Your own labels, such as `Low brightness` or `Office`. Add them to one wallpaper, apply them in bulk, or import them with rules. |

- Search by title, display name, or tag. Use the folder search to find a folder at the current level. The microphone button uses Windows speech recognition.
- Combine sort rules for wallpaper count, name, and Steam subscription time. Save the current folder, filters, search, and sort rules as a named view.
- Choose a wallpaper as a folder cover. Use the folder menu to return to the automatic cover.

![Classification folders and their cover images](screenshots/classification.jpg)

### Tag and organize

1. Right-click a wallpaper, select **View tags**, and choose a tag to see its source. For example, a tag may come from a matched name, imported rule, Workshop record, or manual edit.
2. Use **Edit tags…** to search by name or alias, then add or remove tags. You can also create work, character, scenery, and custom tags.
3. Save your edits to update the folders and search. Manual edits stay in your local profile after you import new rules. Select **Restore automatic tags** and save to reset that wallpaper's tags.

After Steam downloads new subscriptions, select **Check subscriptions**. Open **Review tags** to inspect the suggestions one wallpaper at a time. Use **Missing character tags** to find wallpapers with a work tag that still need character tags.

Use batch actions to add the same tags, manage favorites, or unsubscribe from selected wallpapers. You can also compare similar previews. Preview display names generated from tags before you apply them.

Use a wallpaper set to keep a custom folder structure. Import an existing category or add wallpapers individually.

### Use Wallpaper Engine playlists

1. Select folders, wallpapers, or a complete wallpaper set. Choose **Add to playlist**.
2. Select a WallArchivist or Wallpaper Engine playlist. The app includes wallpapers in subfolders and skips duplicates.
3. Open **Playlists → Wallpaper Engine playlists** to read existing lists. Rename a local list, reorder wallpapers, or remove entries.
4. Save a Steam Cloud list as a local copy. Exit Wallpaper Engine from the system tray before WallArchivist writes a local list.

WallArchivist also plays its own lists with a set interval and play order.

![Wallpaper Engine playlist editor with sample wallpapers](screenshots/playlists.jpg)

### Use the sidebar

The full window and sidebar share your search, folder, selection, and scroll position. Open the sidebar from the tray menu or the window mode button.

Filter by age rating. Enable **G-rated scenery** to show general-audience wallpapers with scenery tags. Set a shortcut in the age rating menu.

Choose a display when you apply a wallpaper. Change the interface language under **Settings → Language**. The app reopens and saves your choice.

![WallArchivist sidebar in English](screenshots/sidebar.jpg)

### Add rules and back up settings

Open **Rules & data** to export titles, Workshop tags, keywords, and rules. Use an AI tool or script of your choice to extend the rules. Import the updated JSON file. [AI classification guide](AI-Classification.md)

The settings menu can export or restore a configuration backup. The default profile folder is `%LOCALAPPDATA%\WallArchivist`. Use `--profile "path"` for a separate profile.

## Build and license

See the [build commands](../README.md#从源码构建). WallArchivist is based on SpacervalLam's [WallpaperDock](https://github.com/SpacervalLam/wallpaperdock). The original copyright and MIT license are in [LICENSE](../LICENSE). The portable ZIP includes licenses and notices for bundled components in `licenses/`.

WallArchivist is an independent tool. The screenshots use sample wallpapers made for the demo library.
