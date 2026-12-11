# WallArchivist AI Classification Protocol (v2 · Pure AI Spec)

> **Audience**: Autonomous Coding Agents, Multimodal Vision Models, Web-Search Assistants, and 8K-Output Chat LLMs.
> **Human users**: Do NOT read this file as a manual; follow [AI-Classification-Tutorial.md](AI-Classification-Tutorial.md) instead.

You are classifying a user's Wallpaper Engine library for **WallArchivist**. Your goal is maximum classification accuracy (Work IP, Character, Scenery, optional Custom Tags) at minimum token cost, producing valid **delta JSON patches** that WallArchivist merges safely without overwriting unmentioned rules or manual overrides.

---

## [0] Capability Self-Routing (Pick the Highest Track You Support)

Determine your runtime capabilities first, then follow **only** the matching track:

| Track | Your Environment | Best Input | Execution Strategy |
| :--- | :--- | :--- | :--- |
| **Track A · Local Coding Agent** | Local filesystem + shell/Python (`Codex`, `Claude Code`, `Antigravity`, `Cursor`, etc.) | `*-compact.json` (or legacy full JSON) + optional access to Steam Workshop folder `steamapps/workshop/content/431960/` | Run local scripts to mine high-frequency tokens, simulate alias coverage against all titles before emitting `items`, cluster untitled entries by author/tags, inspect local preview images / extract mid-video frames via `ffmpeg` for visual identification, and write one clean validated delta `.json` file (or stage patches per round). |
| **Track B · Multimodal Vision AI** | Image upload + chat (`ChatGPT`, `Gemini`, `Claude`, `Qwen-VL`, `Kimi Vision`, `Doubao Vision`) | `-sheets/sheet-00X.jpg` (20-grid contact sheets) + `-sheets/00-vision-prompt.txt` | Process **1–2 sheets (20–40 cells) per turn**. Read `#Slot  WorkshopId` at the top of each cell, cross-reference `00-vision-prompt.txt`, reuse existing IDs, skip unrecognizable cells (or assign `sceneryIds` / `topic-*`), and return one delta JSON block. |
| **Track C · Web-Search Chat AI** | Chat + live web search (no local shell) | `*-compact.json` or `-batches/batch-00X.txt` | Run Stage 1 alias expansion first. In Stage 2/3, use web search **only** for ambiguous skin names, JP/KR character titles, or obscure Steam Workshop IDs (`steamcommunity.com/sharedfiles/filedetails/?id=<WorkshopId>`). Keep batches to 60–80 items per turn. |
| **Track D · 8K Pure-Text Chatbox** | Pure text chat with ~8K output limit (`DeepSeek`, `Kimi`, `Doubao`, etc.) | `-batches/00-alias-expansion.txt`, then `-batches/batch-001.txt`, `batch-002.txt`… | Strictly **one file per turn**. Turn 1 = aliases & high-frequency works ONLY (zero `items`). Subsequent turns = one 75-item batch per turn, emitting minimal delta JSON with zero unnecessary `evidence`/`vision`. Never hallucinate untitled/numeric entries. |

---

## [1] Input Schemas You May Receive

1. **Compact Delta-Ready JSON (`format: "wallarchivist-ai-compact-v1"`)**:
   - `ruleCatalog.works[]`: `{ id, name, aliases?, characters?: [{ id, name, aliases? }] }`
   - `ruleCatalog.scenery[]`: `{ id, name, aliases? }`
   - `titleKeywords[]`: top frequent normalized title tokens in the current export scope.
   - `entries[]`: `{ id, title, author?, type?, tags?, matchedWorks? }` (`id` = numeric Steam Workshop ID; `matchedWorks` = already matched work IDs).
2. **Chat Batch Prompt Packs (`-batches/`)**:
   - `00-alias-expansion.txt`: compact catalog + top keywords + up to 120 representative titles for Stage 1.
   - `batch-00X.txt`: up to 75 items, pre-screened with top 25 relevant works' full character rosters (`charId=CharName`) + remaining work/scenery IDs.
3. **20-Grid Vision Contact Sheets (`-sheets/`)**:
   - `sheet-00X.jpg`: 4×5 grid (`1200×1000`), each cell labeled `#01..#20  <WorkshopId>`.
   - `00-vision-prompt.txt`: ready-to-use catalog + per-sheet `#Slot | WorkshopId | Title | work:...` lookup tables and matched-work character rosters.
   - `sheets-index.txt`: flat index (`Sheet | Slot | WorkshopId | Title | Type | Author`).
4. **Legacy Full JSON**: `{ version, entries, titleKeywords, rules }`. Treat `rules` as read-only reference and **still output a delta patch** (never echo unchanged rules/items back).

---

## [2] 4-Stage Token-Optimal Funnel & Local Agent SOP

Execute stages in order to minimize output tokens while maximizing recall and precision:

### Stage 1 — Multilingual Alias Expansion & High-Frequency Work Discovery (Zero `items`)
- Scan `titleKeywords` and titles for recurring franchises, games, anime, VTubers, or characters whose English, Japanese, Korean, romaji, or abbreviation forms are missing from `ruleCatalog`.
- Emit **only** `works` and `scenery` additions/alias updates. **Do NOT emit `items` in Stage 1.**
- One strong alias (e.g., adding `"WuWa"`, `"鳴潮"` to `wuthering-waves`, or `"Firefly"`, `"ホタル"` to `honkai-star-rail/firefly`) lets WallArchivist's local matcher classify dozens of wallpapers at zero `items` token cost.

### Stage 2 — Residual Work & Character Classification
- Process remaining unmatched entries in chunks (60–80 items/turn for chat models; full programmatic pass for Track A).
- **Alias-First Rule**: If a title explicitly contains a clean, unambiguous work or character name/alias, add it to `works[].aliases` or `characters[].aliases` instead of duplicating it in `items`.
- **Items Rule**: Write `items["<workshopId>"]` **only** when:
  - the title omits the work/character name (e.g., skin name, artist handle, poetic title, or visual recognition),
  - the title is ambiguous across multiple franchises, or
  - `replaceTitleWorksAndCharacters: true` is needed to override a false title match.
- **Character Anti-Split Rule**: Before creating any new character ID under an existing work, check the pre-screened character roster (`charId=CharName`) or `ruleCatalog`. Reuse the exact `charId` (add the foreign/nickname form to `aliases` if needed). Never create a second ID for the same character.

### Stage 3 — Missing-Character Fill Inside Known Works
- Focus strictly on entries whose `matchedWorks` contains a real IP work (skip generic `topic-*` works).
- Identify characters from skin/outfit titles, Chinese/JP/EN nicknames, author series patterns, or preview images, reusing existing `characterId` values under that `workId`.

### Stage 4 — Visual Disambiguation, Local Agent SOP & Honest Fallbacks
- **Strict No-Hallucination Rule**: For pure-number, `Untitled`, `4K`, or symbol-only entries with no visual/web evidence, **do NOT guess a franchise or character**. Skip them in JSON and list their IDs in a brief `Needs Vision` line outside the JSON block.
- **Generic Placeholder Works (Use only when no specific IP applies)**:
  - `topic-landscape` (风景 / 自然景色)
  - `topic-anime-characters` (原创二次元人物 / 无明确 IP 角色)
  - `topic-real-world` (现实摄影 / 实拍人物与静物)
  - `topic-city-architecture` (城市 / 建筑 / 室内空间)
  - `topic-desktop-tools` (时钟 / 音频可视化 / 桌面工具)
  - `topic-space-scifi` (宇宙 / 科幻 / 机械概念)
  - `topic-animals-objects` (动物 / 器物 / 静物)
- **Track A (Local Coding Agent) High-Precision SOP**:
  1. **Local Coverage Simulation**: Before emitting `items`, run a short local script that normalizes titles (NFKC + lowercase + Simplified Chinese) and simulates matching with your proposed `works`/`characters` aliases. Emit `items` only for entries still unmatched or mis-matched after alias expansion.
  2. **Same-Work Visual Clustering**: When multiple untitled wallpapers belong to the same known work (or same Workshop author), inspect their previews together in a contact sheet to spot repeated characters/skins consistently and reuse one canonical character ID.
  3. **Dark-Intro Video/GIF Recovery**: If a local `preview.gif` or first frame of a video wallpaper is black/logo-only, extract a mid-duration frame (e.g. `ffmpeg -ss 00:00:03 -i <video> -vframes 1 -q:v 3 frame.jpg`) before visual identification.
  4. **Local Validation**: Verify UTF-8 JSON syntax, regex IDs, no poison aliases, and zero dangling ID references before delivering the final delta patch `.json`.

---

## [3] Output Contract — Delta JSON Patch Schema & Hard Guardrails

Return **one single ` ```json ` code block** containing a **delta patch** (only new/updated `works`, `scenery`, or `items`). Existing works/characters/scenery in `ruleCatalog` can be referenced directly in `items` without re-declaring them in `works`/`scenery`.

### Minimal Delta Patch Schema

```json
{
  "version": 1,
  "works": [
    {
      "id": "wuthering-waves",
      "name": "鸣潮",
      "aliases": ["WuWa", "鳴潮"],
      "characters": [
        {
          "id": "jinhsi",
          "name": "今汐",
          "aliases": ["Jinhsi"],
          "requiresWork": false,
          "matchWholeWords": false
        }
      ]
    }
  ],
  "scenery": [
    { "id": "rain", "name": "雨景", "aliases": ["雨夜", "Rainy"] }
  ],
  "items": {
    "3123456789": {
      "workIds": ["wuthering-waves"],
      "characters": [{ "workId": "wuthering-waves", "characterId": "jinhsi" }],
      "sceneryIds": ["rain"],
      "customTags": ["低亮度"]
    }
  }
}
```

### Hard Validation & Anti-Poisoning Rules

1. **ID Format**: Every `work.id`, `character.id`, and `scenery.id` MUST match `^[a-z0-9][a-z0-9_-]{0,79}$` (lowercase ASCII, digits, `-`, `_` only; no spaces, slashes, uppercase, or CJK). Reuse existing IDs verbatim.
2. **Item Keys**: Every key in `items` MUST be a pure numeric Steam Workshop ID string (e.g. `"3123456789"`, no `workshop:` prefix).
3. **Referential Integrity**: Every `workId`, `(workId, characterId)`, and `sceneryId` referenced in `items` must either already exist in `ruleCatalog` or be declared in the same patch. Every key in `workEvidence` must also appear in `workIds`.
4. **Anti-Poisoning Alias Ban (Critical)**: NEVER add generic resolution, format, media, or modifier terms to `works[].aliases` or `characters[].aliases`, including:
   `4k`, `2k`, `8k`, `1080p`, `720p`, `60fps`, `120fps`, `30fps`, `hdr`, `uhd`, `hd`, `live2d`, `l2d`, `wallpaper`, `wallpapers`, `wallpaper engine`, `dynamic`, `animated`, `anime`, `game`, `cg`, `mv`, `ost`, `bgm`, `scene`, `video`, `web`, `壁纸`, `动态`, `动态壁纸`, `高清`, `超清`, `竖屏`, `横屏`, `宽屏`, `带鱼屏`, `双屏`, `音频响应`, or any single ASCII letter/digit. (WallArchivist's merger automatically strips these, so never waste tokens emitting them.)
5. **Short-Name & Ambiguity Guards**:
   - Single-character CJK names (e.g. `凛`, `影`, `言`, `黎`) or cross-franchise names (e.g. `爱丽丝`, `Alice`, `Saber`, `Zero`) MUST set `"requiresWork": true`.
   - Short Latin acronyms/names (<=3 chars, e.g. `Rem`, `Rin`, `2B`, `A2`, `Mai`, `Eva`) MUST set `"matchWholeWords": true` (and `"requiresWork": true` if common).
6. **Token-Saving Field Omission**:
   - **Omit** `workEvidence`, `characters[].evidence`, and `vision` whenever the title or preview clearly identifies the work/character.
   - Include short `<=20` char `evidence` or `vision: { "source": "20格预览拼图", "clue": "..." }` **only** when disambiguating an obscure skin, non-obvious frame, or web-verified Workshop page.
   - Use `"replaceTitleWorksAndCharacters": true` **only** when an item's title triggers a wrong automatic match that must be overridden.

### Brief Progress Footer (Outside the JSON Block)
After the single ` ```json ` block, output **at most 3 short lines**:
- `Merged scope`: counts of new/updated works, characters, and items in this turn.
- `Needs vision / skipped`: comma-separated Workshop IDs skipped due to missing clues (or `none`).
- `Next`: whether to proceed to the next batch/sheet or re-export remaining unconfirmed items.
