# WallArchivist user guide

**Start in Folders, open a work and group by character.** Your Workshop files stay in place. Categories, display names and app themes are local to WallArchivist.

[简体中文](User-Guide.md) · [AI protocol](AI-Classification.md) · [Project](https://github.com/cloverprof/wallpaper-collection-manager)

## Start or upgrade

1. Install Wallpaper Engine through Steam. Wait for your subscriptions to finish downloading.
2. Download the `-win-x64.zip` asset from [Releases](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest). Extract the whole archive to a writable folder and run `WallArchivist.exe`. Both runtimes are included.
3. The app starts in the sidebar. Use the top-right window switch or launch with `--windowed`. Click the top-left menu for navigation in narrow windows.
4. The first-run tour opens once per profile. Use the chapter selector or skip it. Reopen it from **Settings → Beginner guide & feature tour…**. Choose **Settings → User guide…** for this file. Change language under **Settings → Language**.

![Quick start in the English sidebar](screenshots/v05-tour-en.png)

**Upgrading**　Exit from the tray. Back up the program and the entire profile. Extract the new ZIP to a fresh directory and keep your existing launch arguments. If present, copy `WallArchivist.profile.txt` and `WallArchivist.recovery.txt` beside the new executable. Check your collections and edits before retiring the old folder.

## Find and manage wallpapers

| Goal | Action |
| --- | --- |
| Search | Press Ctrl+F or Ctrl+K to search titles, tags, or paste a Steam Workshop ID/URL, or click `?` beside the search box to insert syntax chips (`type:video`, `-r18`, `is:unclassified`, `size:>100m`, `work:`). The active filter strip lets you clear individual filters or sorts in one click; press F1 or Ctrl+/ for the keyboard shortcuts cheat sheet, and Esc to dismiss drawers, clear selection, or exit special views. |
| Browse | Choose a grouping in Folders. Search current folder filters folder names. Alt+↑ or Backspace goes up, Alt+←/→ navigates history, and Enter opens or applies the focused item. Custom scenery shortcuts take precedence. |
| Narrow the list | Combine ratings in Filters, toggle Unclassified works or WE favorites directly, set ordering in Sort, then manage presets in Saved views (update, rename, or pin to sidebar for `Ctrl+1..9` switching). |
| Random & temporary slideshow | Click the toolbar Shuffle button or press Ctrl+Shift+R to apply a non-repeating random wallpaper from the current filter. Right-click it to start an in-memory temporary slideshow from the current filter (without touching saved playlists); click the sidebar playback status to skip or stop. |
| Organize & undo | Wallpaper sets support dedicated search (Ctrl+F/K), sorting, synced age-rating filtering, and direct random/slideshow playback; Playlists support targeting a specific monitor. Multi-select resolves selected wallpapers and folders for batch tag edits, resetting overrides, confirming pending reviews, R-18 toggles, groups, sets, and playlists. Press Ctrl+Z to undo recent tag, group, R-18, or hide edits. |
| Get new wallpapers | Use **Workshop → Search & subscribe** to paste Workshop links/collections, search by name, or switch to **Find from screenshot** (`Ctrl+V` to split wallpaper-share screenshots offline with Windows OCR and cover matching, without uploading images). Supports multi-select type filters, file-size caps (50–500 MB), animated GIF cover previews, and numbered AI collage export for unmatched cards. After Steam finishes downloading, choose **Check subscriptions** and **Review tags**. |

Changing the desktop, unsubscribing and deleting files affect Steam or the computer even in a test profile.

## Make the app your own

Open the palette or **Settings → Appearance & performance**. Save keeps your changes. Cancel discards the preview.

- **Theme**　Choose one of nine themes or right-click a wallpaper and select **Use as app theme…**. From library and Local image are also available. Drag and zoom Header and Sidebar independently. Use Another frame for a video. Rendering scene and web wallpapers briefly runs the selected content in Wallpaper Engine and may play audio. Choose trusted content. The app saves a static frame.
- **App icon**　Click the top-left portrait or choose Import icon. Use PNG, JPG, WebP or ICO. Adjust framing and preview small sizes before saving. The running window and tray icon update. Pinned shortcuts may keep their old icon.
- **Materials**　Choose solid, Mica, acrylic, blur or liquid glass. Adjust opacity, tint, frost and refraction. The bundled renderer adds saturation and Freeze when inactive. RustyFiles is not required. **Live desktop refraction is off by default.** Enabling it samples the screen locally. The app does not save or upload the frames. Some capture modes hide the window in screenshots or screen sharing. Switch off live refraction if this happens.
- **Performance**　Folder covers rotate every 12 seconds by default when eligible. Hover pauses a card. Inside a folder, right-click a wallpaper to set a fixed cover. Right-click the folder to restore automatic rotation. Mature and unrated rotation are separately opt-in. Use Filters to exclude these ratings from the whole library view, including static covers.
- **Low memory mode**　Keeps your colors, pauses artwork, glass capture, rotation and transitions, and reduces the thumbnail cache from 128 to 36 images. Minimizing or hiding to the tray also reclaims native bitmaps and compacts the large-object heap. Your settings return when disabled.

### Follow the desktop wallpaper

Enable **Override wallpaper image** in Wallpaper Engine (WE). In WallArchivist, **Appearance & performance → Themes → Follow desktop wallpaper** is on by default. Lock screen override and live refraction are optional.

When WE updates its static Windows background, the banner, sidebar and palette follow. The app reads only the exported `WallpaperEngineOverride.jpg`, including for playlists and multiple displays. Low memory mode uses just the colors. Folder rotation filters do not filter your current desktop.

If the option is off, save your work and click **Enable and restart WE** in the notice. This changes your Windows desktop background. The app backs up the WE configuration, enables only the current user's wallpaper override and attempts a normal restart if WE was running. If WE cannot exit, quit from its tray menu and retry, or enable the setting yourself. A failed read leaves your theme unchanged. Switch wallpapers once, wait a few seconds and choose **Check again**.

To keep a fixed theme, turn off following, right-click a wallpaper in the gallery, choose **Use as app theme…** and save. In windowed mode the title bar shares the header background. Drag the blank area to move the window, or double-click to maximize or restore it.

## After removing a wallpaper

Personal AI assignments stay in `classification.rules.json`. During scans, `classification.history.json` remembers personal dictionary matches and content ratings by Workshop ID, without titles, paths or media. Download the same ID into the same profile and refresh the library to recover missing tags. Manual changes and current matches take priority. A reupload with a different ID needs a new classification.

Copy the whole profile to migrate this history. A settings export omits the match history, and replacing personal rules resets those matches. Use incremental patches for routine edits.

Whole-library community contributions include available past classifications by default. Clear the checkbox to exclude them. Filtered exports omit past entries. Excluding R-18 also excludes unrated past entries. Check the IDs in the preview before sharing. Nothing is sent automatically.

## Tags, AI and backups

1. Right-click a wallpaper and choose **Edit tags…** for a correction. Manual edits take precedence over personal rules and the community catalog.
2. A community catalog ships with the app. Startup looks for a newer manifest. Use **Rules & data → Check community catalog updates…** to update, load a local file, disable community matching or restore the bundled version.
3. Choose **Rules & data → AI & rules → Export AI classification data…**. Only the current-results scope respects filters. Other scopes span ratings. Review exported metadata, tags and any contact sheets before sharing. Give the model [the protocol](AI-Classification.md) and a compact export. For text chat send one TXT at a time. For image classification send the sheet and matching ID table.
4. Preview the model's JSON with **Merge AI rules from clipboard…** or import a local rule/community pack: before applying, WallArchivist shows the exact impact on your installed wallpapers (gained, changed, or lost tags with sample items). Full replacement drops personal automatic rules absent from the file. A public community submission is a separate export under **Share & contribute**. It includes Workshop IDs. Check the scope and ratings before submitting.
5. Use **Rules & data → Backup & restore** to export/restore settings (with a pre-restore contents summary) or **Rollback snapshots…** to revert to the previous personal rules, manual tags, community pack, or automatic pre-restore backups. Use **Compare similar wallpapers** to review duplicates with resolution, aspect ratio, match type (full-frame vs. cropped), Set/Playlist reference warnings, persistent "Not similar" ignore, and per-monitor apply; use **Review tags** batch confirmation for visible pending items, and **Library health inspector…** to scan broken `project.json` folders, missing previews, orphaned local config records (with opt-in safe JSON cleanup that keeps `.previous` backups and never deletes wallpaper files), and top-20 disk usage. To migrate artwork and icons too, exit and back up the entire profile. Default location is `%LOCALAPPDATA%\WallArchivist`. The `--profile` argument overrides `WALLARCHIVIST_DATA_DIRECTORY` and installation path files. Steam downloads are separate. Third-party notices ship in `LICENSE` and `Attribution.md`.

If there is no associated app for Markdown, open the included `.md` files with a text editor.
