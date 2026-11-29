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

- Group the library by series, character, creator, media type, or scenery. Choose a grouping for each level. Open **All wallpapers** to include the current folder and its subfolders.
- Search by title, display name, or tag. Search the current level to find a specific folder. The microphone button uses Windows speech recognition.
- Combine sort rules for wallpaper count, name, and Steam subscription time. Save the current folder, filters, search, and sort rules as a named view.
- Choose a wallpaper as a folder cover. Use the folder menu to return to the automatic cover.

![Classification folders and their cover images](screenshots/classification.jpg)

### Tag and organize

- Open **View tags** to see classification sources. Use **Edit tags** to add, create, or remove series, character, scenery, and custom tags.
- After Steam downloads new wallpapers, select **Check subscriptions**. Review the suggested tags one wallpaper at a time.
- Use batch actions to add tags, edit favorites, or unsubscribe from selected items. Compare similar previews before you choose which wallpaper to keep.
- Preview display names generated from tags. Use a wallpaper set to keep a custom folder structure. Import an existing category or add wallpapers one by one.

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
