# AI classification guide

## Export and import

1. Open **作品待确认** (Unconfirmed work) to find missing works. If you need to identify a character, start with one known work.
2. Open **规则与数据** (Rules and Data). Select **导出 AI 分类数据…** (Export AI classification data). If the dialog offers a scope, select **导出当前结果** (Export current results).
3. Give the JSON export and this guide to your AI or script. If a case needs a visual check, supply a preview or a clear video frame for its Workshop ID.
4. Ask for a complete, merged rules JSON file. Open **导入分类规则…** (Import classification rules) and check the rule counts before you apply it. Then check a few changed entries with **查看标签** (View tags).

The export contains `entries`, `titleKeywords`, and your current `rules`. Filtered exports limit `entries`. Keep the full rules object to preserve assignments outside the filter.

## Resolve missing labels

1. **Use local rules and title clues.** Read the JSON with a script if one is available. Keep confirmed labels and reuse existing IDs and aliases. Use `titleKeywords` to find repeated clues. Group titles by a distinctive term and work context. Use the same lookup for the group, then check which entries it supports. Keep each model request to the IDs, titles, and relevant clues.
2. **Look up the remaining text clues.** Use the Workshop ID or a distinctive title. Check the Workshop description, linked artwork, or creator credits. If a name is ambiguous, check a primary work or character source. Keep original names and translations on one rule. If a phrase appears in several wallpapers, check the creator or source before you group them as a series.
3. **Check images selectively.** Start with a clear preview or a video frame. If a video starts on a blank screen, use a later frame. If the work is known, limit the character candidates to that work. A small or local vision model can suggest candidates and visible clues. Use a second view, a stronger model, or reverse image search only to resolve a specific doubt. Check a visual candidate against the original image or a reliable character reference.
4. **Record the result at the level the evidence supports.** Keep several works or characters when the image shows a confirmed crossover. If the evidence supports only a subject, use a tag such as `题材 · 风景` or `题材 · 动漫人物`. To show subject groups under **作品** (Work), create a `topic-…` work and assign it by Workshop ID. Leave the exact source and character fields open until you have evidence.

For example, `Stella Sora` and `星塔旅人` refer to the same work. `GPT` and `Claude` need context and a visual clue for a personification label. Titles such as `Dream View` can help find a series when the source links the entries.

## Reuse and add keywords

In the portable package, `Assets/ClassificationRules.json` contains the starter work, character, and scenery rules. In source, the file is at `WallpaperDockWinUI/Assets/ClassificationRules.json`. If the user has a local rules file, the export carries those current rules.

- Use one stable ID for each work and character. Add spelling variants and translations to `aliases`.
- Set `requiresWork: true` when a character name needs an established work. Set `matchWholeWords: true` for a short name that needs word boundaries.
- Set `matchTitle: false` for a character whose aliases are useful for lookup and whose assignments need review. Assign that character through `items` when you have evidence.
- Use scene names and aliases for visible setting clues. Use `customTags` for subjects, style, or content such as `动漫人物`, `音频可视化`, and `桌面工具`.
- Keep resolution, animation, and common style words as search clues. Use a new automatic alias only if you can check an expected match and a near miss.

## Write a file that WallArchivist can import

1. Return only proposed changes from each model request. Use the Workshop ID to merge each change into `rules.items`.
2. Keep the current `version`, rule IDs, and assignments outside the changes. Add new rule definitions before you reference them.
3. For a reviewed work, write a short clue in `workEvidence` under its work ID. For a character, add `evidence` to the character reference. If you use a visual check, add `vision.source` and an optional `vision.clue`.
4. If a title causes a false work or character match, review all work and character labels for that item. Put the correct labels in `items` and set `replaceTitleWorksAndCharacters: true` on that item.
5. Save the full `rules` object at the root of the output file. Check that each work, character, and scenery reference resolves in that file.

## Importable example

The Workshop ID and names below are examples.

```json
{
  "version": 1,
  "works": [
    {
      "id": "example-series",
      "name": "Example Series",
      "aliases": ["示例作品"],
      "characters": [
        {
          "id": "example-character",
          "name": "Example Character",
          "aliases": ["示例角色"],
          "requiresWork": true
        }
      ]
    }
  ],
  "scenery": [
    { "id": "rain", "name": "雨景", "aliases": ["雨夜", "Rain"] }
  ],
  "items": {
    "123456789": {
      "workIds": ["example-series"],
      "workEvidence": { "example-series": "Workshop description names the series" },
      "characters": [
        {
          "workId": "example-series",
          "characterId": "example-character",
          "evidence": "The official reference shows the same hair ornament and uniform"
        }
      ],
      "sceneryIds": ["rain"],
      "customTags": ["动漫人物"],
      "vision": { "source": "Workshop preview", "clue": "Rain falls behind the character" }
    }
  }
}
```
