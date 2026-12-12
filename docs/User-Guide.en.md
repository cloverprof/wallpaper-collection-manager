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
| Search | Press Ctrl+F to search titles or tags. Hover for the full name. Use All wallpapers for a flat grid. |
| Browse | Choose a grouping in Folders. Search current folder filters folder names. Alt+↑ goes up. Custom scenery shortcuts take precedence. |
| Narrow the list | Combine ratings in Filters, set ordering in Sort, then keep the path, filters and ordering in Saved views. |
| Organize | Use Wallpaper sets for collections and Playlists for playback. Choose Multi-select for bulk actions. |
| Get new wallpapers | Use Search & subscribe. After Steam finishes downloading, choose Check subscriptions and Review tags. |

Changing the desktop, unsubscribing and deleting files affect Steam or the computer even in a test profile.

## Make the app your own

Open the palette or **Settings → Appearance & performance**. Save keeps your changes. Cancel discards the preview.

- **Theme**　Choose one of nine themes or right-click a wallpaper and select **Use as app theme…**. From library and Local image are also available. Drag and zoom Header and Sidebar independently. Use Another frame for a video. Rendering scene and web wallpapers briefly runs the selected content in Wallpaper Engine and may play audio. Choose trusted content. The app saves a static frame.
- **App icon**　Click the top-left portrait or choose Import icon. Use PNG, JPG, WebP or ICO. Adjust framing and preview small sizes before saving. The running window and tray icon update. Pinned shortcuts may keep their old icon.
- **Materials**　Choose solid, Mica, acrylic, blur or liquid glass. Adjust opacity, tint, frost and refraction. The bundled renderer adds saturation and Freeze when inactive. RustyFiles is not required. **Live desktop refraction is off by default.** Enabling it samples the screen locally. The app does not save or upload the frames. Some capture modes hide the window in screenshots or screen sharing. Switch off live refraction if this happens.
- **Performance**　Folder covers rotate every 12 seconds by default when eligible. Hover pauses a card. Inside a folder, right-click a wallpaper to set a fixed cover. Right-click the folder to restore automatic rotation. Mature and unrated rotation are separately opt-in. Use Filters to exclude these ratings from the whole library view, including static covers.
- **Low memory mode**　Keeps your colors, pauses artwork, glass capture, rotation and transitions, and reduces the thumbnail cache from 240 to 48 images. Your settings return when disabled.

## After removing a wallpaper

Personal AI assignments stay in `classification.rules.json`. During scans, `classification.history.json` remembers personal dictionary matches and content ratings by Workshop ID, without titles, paths or media. Download the same ID into the same profile and refresh the library to recover missing tags. Manual changes and current matches take priority. A reupload with a different ID needs a new classification.

Copy the whole profile to migrate this history. A settings export omits the match history, and replacing personal rules resets those matches. Use incremental patches for routine edits.

Whole-library community contributions include available past classifications by default. Clear the checkbox to exclude them. Filtered exports omit past entries. Excluding R-18 also excludes unrated past entries. Check the IDs in the preview before sharing. Nothing is sent automatically.

## Tags, AI and backups

1. Right-click a wallpaper and choose **Edit tags…** for a correction. Manual edits take precedence over personal rules and the community catalog.
2. A community catalog ships with the app. Startup looks for a newer manifest. Use **Rules & data → Check community catalog updates…** to update, load a local file, disable community matching or restore the bundled version.
3. Choose **Rules & data → AI & rules → Export AI classification data…**. Only the current-results scope respects filters. Other scopes span ratings. Review exported metadata, tags and any contact sheets before sharing. Give the model [the protocol](AI-Classification.md) and a compact export. For text chat send one TXT at a time. For image classification send the sheet and matching ID table.
4. Preview the model's JSON with **Merge AI rules from clipboard…**. For files choose import and incremental merge. Full replacement drops personal automatic rules absent from the file. A public community submission is a separate export under **Share & contribute**. It includes Workshop IDs. Check the scope and ratings before submitting.
5. Use **Rules & data → Backup & restore** for configuration. To migrate artwork and icons too, exit and back up the entire profile. Default location is `%LOCALAPPDATA%\WallArchivist`. The `--profile` argument overrides `WALLARCHIVIST_DATA_DIRECTORY` and installation path files. Steam downloads are separate.

If there is no associated app for Markdown, open the included `.md` files with a text editor.
