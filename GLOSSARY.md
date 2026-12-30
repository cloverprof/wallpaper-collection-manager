# WallArchivist

WallArchivist is a Windows desktop manager for organizing, classifying, configuring, and styling large Wallpaper Engine collections without mutating user media.

## Library & Identity

**Wallpaper**:
A locally installed Wallpaper Engine item from Steam Workshop or a local directory, identified by its **Wallpaper Key**.
_Avoid_: Item, asset, entry, card

**Wallpaper Key**:
The canonical identity of a **Wallpaper**, preferring its Steam Workshop ID and falling back to its normalized folder identity when no Workshop ID exists.
_Avoid_: Wallpaper ID, path key, item key

**Profile**:
An isolated data directory holding a user's **Personal Rules**, **Manual Overrides**, **Wallpaper Sets**, **Saved Views**, and appearance settings, separate from installed **Wallpaper** media.
_Avoid_: Config folder, workspace, library folder

**Effective Rating**:
The resolved content rating (`Everyone`, `Questionable`, `Mature`, or `Unknown`) of a **Wallpaper**, taking the stricter value between Workshop metadata and **Manual Overrides**.
_Avoid_: Age tag, maturity flag, raw rating

**Orphan Record**:
A stored **Manual Override**, favorite, **Playlist** entry, metadata row, or **Theme Override** whose target **Wallpaper** is no longer installed.
_Avoid_: Stale entry, broken item, dead link

## Classification & Discovery

**Facet**:
A structured taxonomy axis used to classify and group **Wallpapers**, covering Work, Character, Scenery, Author, Type, and Custom tags.
_Avoid_: Category, dimension, bucket

**Personal Rules**:
A user's own catalog of **Facet** definitions, keyword rules, and explicit **Wallpaper** assignments.
_Avoid_: Custom rules, local pack, rulebook

**Community Pack**:
A versioned shared catalog of **Facet** definitions and **Wallpaper** tags maintained by the community and layered beneath **Personal Rules**.
_Avoid_: Cloud tags, public rules, remote pack

**Manual Override**:
An explicit per-**Wallpaper** tag or rating edit made by the user that always takes precedence over the **Community Pack**, keyword rules, and **Visual Pre-Classification**.
_Avoid_: Manual tag, user patch, hard override

**Classification History**:
A privacy-safe ledger of past dictionary matches and last-known **Effective Rating** keyed solely by Workshop ID so re-subscribed **Wallpapers** recover prior tags without storing titles, paths, or media.
_Avoid_: Tag log, audit history, backup cache

**Review Queue**:
The set of newly observed or changed **Wallpapers** carrying proposed **Facet** labels that await user confirmation.
_Avoid_: Inbox, pending list, staging tags

**Visual Pre-Classification**:
Offline image-based Scenery suggestions proposed for unclassified **Wallpapers**, never overwriting **Manual Overrides** or existing Scenery tags.
_Avoid_: Auto-tagging, AI classification, vision override

**Share Pack**:
An exportable bundle of **Wallpaper** references and optional rules used to exchange collections between users.
_Avoid_: Export file, backup bundle, collection zip

## Organization & Playback

**Wallpaper Set**:
A user-curated nested folder hierarchy of **Wallpapers** maintained inside WallArchivist, independent of **Facet** trees and **Playlists**.
_Avoid_: Collection, folder group, album

**Saved View**:
A named snapshot of active gallery filters, **Facet** drill-down path, grouping levels, search query, sort order, and **Theme Cache** filter that can be pinned for instant recall.
_Avoid_: Filter preset, bookmark, smart folder

**Playlist**:
An ordered Wallpaper Engine rotation list synced with Wallpaper Engine and assignable to a monitor.
_Avoid_: Rotation, slideshow, wallpaper set

**Temporary Slideshow**:
An ephemeral in-memory rotation over the currently filtered **Wallpapers** or active **Wallpaper Set** that never modifies saved **Playlists**.
_Avoid_: Quick playlist, random mode, active playlist

## Appearance & Desktop Sync

**Theme Follow**:
The appearance mode in which WallArchivist automatically derives its palette and backdrop framing from the active desktop **Wallpaper**.
_Avoid_: Auto theme, wallpaper sync, dynamic theme

**Theme Override**:
A user-saved manual palette or framing choice pinned to a **Wallpaper Key** (Layer A); it takes precedence over **Theme Cache** and is never evicted automatically.
_Avoid_: Saved theme, pinned cache, custom skin

**Theme Cache**:
A bounded least-recently-used store of analyzed palettes, framing, and captured frames for non-static **Wallpapers** (Layer B) that accelerates **Theme Follow** without duplicating static images.
_Avoid_: Image cache, backdrop cache, theme history

**Face-Aware Framing**:
Automatic focal-point positioning during **Theme Follow** that keeps detected character or portrait faces clear of window chrome.
_Avoid_: Auto crop, smart zoom, face focus

**Low-Resource Mode**:
A power-saving visual mode that disables live glass refraction and heavy backdrop imagery while keeping lightweight palette styling.
_Avoid_: Performance mode, lite mode, minimal UI

## Wallpaper Engine Integration & Acquisition

**Wallpaper Config**:
The per-**Wallpaper** set of built-in and custom Wallpaper Engine properties, conditional visibility rules, and user presets edited natively inside WallArchivist.
_Avoid_: Wallpaper settings, shader options, engine prefs

**Screenshot Import**:
A local workflow that splits a screenshot into candidate wallpaper cards, extracts titles or Workshop IDs, ranks Steam Workshop matches visually, and deduplicates before subscription.
_Avoid_: Image search, OCR import, batch scraper
