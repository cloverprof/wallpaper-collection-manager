# AI classification guide

Give this Markdown file and an export from Wallpaper Collection to your AI assistant. The assistant can use the instructions below to prepare a rules file.

## Use the guide

1. Open **规则与数据** (Rules and Data).
2. Select **导出 AI 分类数据…** (Export AI classification data). Export the full library or the current filtered results.
3. Give the exported JSON and this guide to your AI assistant. Review the rules that the assistant returns.
4. Select **导入分类规则…** (Import classification rules). Check the rule counts in the preview, then apply the file.

## Instructions for the AI

### Identify works and characters in five passes

Read the export's `entries`, `titleKeywords`, and `rules`. Keep confirmed labels and carry unresolved or conflicting labels to the next pass. A wallpaper can have a confirmed work and an unknown character.

1. **Keyword classification.** Apply the existing rules to each wallpaper title. Use known work context when a character alias requires it.
2. **Keyword search.** Search distinctive terms from unresolved titles and `titleKeywords`. Add the known work, when available, to narrow the search. Verify alternate names before you add them to the rules.
3. **Title search.** Search the full title and look up its Workshop ID. Compare the Workshop page and relevant work or character sources. Use a per-item assignment when the result applies to just one wallpaper.
4. **Small VLM.** If you have a small vision-language model (VLM) and a preview or video frame, use them to check remaining matches. If the work is known, check characters from that work. Record the visible clues.
5. **Large VLM.** If you have a larger VLM, use it for cases that still have weak or conflicting evidence. Provide the image, title, and plausible candidates. Ask which visible details support each proposed label.

The JSON export provides metadata. Supply previews or video frames separately for the visual passes. If a pass needs a tool or input you lack, continue with the passes you can run. Leave a label unresolved if the evidence is still too weak.

### Prepare the rules file

- Start with the export's existing `rules` object and keep its `version`. Preserve existing rules and assignments unless the evidence supports a correction.
- Reuse work and character IDs. Add translated names and alternate spellings to `aliases`. Use `requiresWork` when a character alias needs context from its work.
- Use `items` for confirmed matches on individual wallpapers. Use the Workshop ID as the key and refer to existing IDs in `workIds`, `characters`, and `sceneryIds`.
- For visual matches, put the evidence source in `vision.source` and a short visible clue in `vision.clue`.
- Use the complete updated `rules` object as the root of the JSON file. Include `version`, `works`, `scenery`, and `items`.

## Example rules file

This example uses a sample Workshop ID and fictional names.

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
  "scenery": [],
  "items": {
    "123456789": {
      "workIds": ["example-series"],
      "characters": [
        { "workId": "example-series", "characterId": "example-character" }
      ]
    }
  }
}
```
