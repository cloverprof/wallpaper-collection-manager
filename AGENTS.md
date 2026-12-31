# WallArchivist

- **Before non-trivial work**: restate the user's goal and scope in 2-3 sentences before editing. Read `GLOSSARY.md` only when domain terminology is ambiguous. Historical UI/design docs are indexed in `.agent-handoff/DESIGN_AND_RESEARCH_INDEX.md` (**on-demand reference only — never bulk-read all research docs on session start**).
- **Verification**: run `powershell -ExecutionPolicy Bypass -File scripts/verify.ps1` (`-Fast` skips `win-x64` Release publish). Test live UI only with an isolated `--profile` (read-only copy real `D:\AAA_Ddesk\games\WallArchivist\Library\appearance.json` into the temp profile; never mutate `Library\`). Drive UI smoke checks through `--smoke-screenshot <png>` + `tests/WallArchivist.UiSmoke` (`FlaUI.UIA3` + `PrintWindow`), never `SendKeys`, `SendInput`, `SetForegroundWindow`, or global `Clipboard` setters.
- **Testing discipline (No Source-Grep Tests)**: test **behavior, invariants, and state machines** — **never add new `File.ReadAllText` / `ExtractMethodBody` / regex source-text snapshot tests** or artificial partial-file line-count fences.
- **Continuous loop (Opt-in only)**: `/goal` applies only when explicitly invoked by the user and only for software engineering with objective tests/builds.

## Real Technical Landmines
- **WinUI image URI cache**: never reload mutable same-path images (`WallpaperEngineOverride.jpg`) with `StartLoadFromUri`; read via stream and release on `LoadCompleted`.
- **WinUI GIF / redraw `0xc000027b` & `RO_E_CLOSED`**: keep preview/GIF decodes single-flight, copy to owned `WriteableBitmap.CopyToBuffer` before disposing `SoftwareBitmap`, and guard `WallpaperItem` updates when `!IsLoaded`.
- **LOH & static DO leaks**: never retain transient image byte arrays on long-lived UI state; zero static `SolidColorBrush` / `DependencyObject` / `InputCursor` fields.
- **Data precedence**: `Theme Override` > `Theme Cache` (never auto-evict overrides); `Manual Override` > `Local Index` > `Community Pack` > `Offline ONNX` (never overwrite manual ratings or scenery).
- **Privacy & repo hygiene**: `Classification History` stores only Workshop ID, facet keys, and `Effective Rating`. Never commit `COLLAB.local.md`, `*.local.json`, `WallArchivist.profile.txt`, or credentials.
- **Build & text parity**: `WallArchivist/Assets/UiText.json` must stay 100% EN/ZH paired (0 orphan keys); `win-x64` Release publish must pass `0 Error / 0 Warning` with `DirectML.dll` pruned.

## Secondary Window Liquid-Glass Checklist
Every standalone `Window` must follow:
1. **Chrome before material**: `SetPresenter` -> `WindowMaterialHelper.ApplySharedIcon` (never `AppWindow.SetIcon`) -> `ExtendsContentIntoTitleBar` / `SetTitleBar` -> `PositionSecondaryWindow` -> `ApplyThemeResources()` last. Never bind main workbenches (e.g. `BilibiliHarvestWindow`) to main window Owner via `SetWindowLongPtr(-8)`.
2. **Unified surface & glass sync**: use `WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this)`, `WindowMaterialHelper.Sync(...)`, `ComputeSurfacePalette(signature)` with owned `SolidColorBrush` in-place updates, and `ApplyTitleBarColors`. Never share `ThemeService.Active.Glass` or hardcode opaque `Color.FromArgb(230+, ...)`.
3. **Clean lifecycle & `0xc000027b` guard**: reset titlebar in `AppWindow.Closing` (`ClearTitleBarSafely`), never set `Content = null` or `ResetToDefault()` in `Closed`; call `WindowMaterialHelper.Detach(this, ref _backdrop)` on `Closed`/`HideWindow`/`Shutdown`, unsubscribe `ThemeChanged`, and guard all `DispatcherQueue.TryEnqueue` callbacks with `_isClosed`.

## Product & UI Hard Redlines
1. **Aspect ratios**: Bilibili video covers = `16:9` fill; Steam Workshop candidates = `1:1` large square cards (never letterbox 1:1 into 16:9).
2. **Polarity & `surface=0` glass**: dark mode = dark translucent + light ink, light mode = light fog + dark ink (never mix). Dark `liveGlass` must strictly honor `surface=0` with zero forced opacity floor.
3. **Copy & chrome hygiene**: no `CornerRadius=999` pills for pins/status/collapsed toolbars; no `Height<=30` CJK buttons with default WinUI padding (`GlassCompactButtonStyle` uses `H=32`, `Padding="12,0"`); no AI hype/translationese (“实时生效/同步”、`——`、or “擦边/性感/工作场所不宜”).
4. **Ratings**: support global WE native rating toggle (`大众级（G）`/`家长指导级（PG-13）`/`限制级/成人级（R-18）`) vs 4-tier local (`全年龄`/`轻度`/`大尺度`/`R-18`); Steam Workshop browser always uses WE native labels.
5. **Bilibili Harvest V3 & Config Window**: Harvest opens maximized with independent `AppUserModelID`, separates Bilibili vs Steam image channels (`Compare P0 > Visible P1 > Collapsed P2`), intercepts retry button `Tapped` bubbling; Config floating window never auto-collapses on pointer leave and uses `CapturePointer` + `AppWindow.Move` (never synchronous `WM_NCLBUTTONDOWN`).
6. **File manager**: never hardcode `explorer.exe`; respect the user's default shell file manager.
