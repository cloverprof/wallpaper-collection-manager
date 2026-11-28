# AI classification guide

Give this Markdown file and an export from Wallpaper Collection to your AI assistant. The assistant can use the instructions below to prepare a rules file.

## Use the guide

1. Open **规则与数据** (Rules and Data).
2. Select **导出 AI 分类数据…** (Export AI classification data). Export the full library or the current filtered results.
3. Give the exported JSON and this guide to your AI assistant. Review the rules that the assistant returns.
4. Select **导入分类规则…** (Import classification rules). Check the rule counts in the preview, then apply the file.

## Instructions for the AI

### Identify the work and character

1. Read the export's `entries` and `titleKeywords`. Use titles, alternate names, and Workshop tags as clues. Check each wallpaper individually.
2. If a title is ambiguous and you can browse, look up its Workshop ID or check a reliable source for the work. Check that the character belongs to that work.
3. If the user supplies a preview or a frame, use visible details to check uncertain matches. Leave entries unresolved when the evidence is too weak.

### Prepare the rules file

- Start with the export's existing `rules` object and keep its `version`. Preserve existing rules and assignments unless the evidence supports a correction.
- Reuse work and character IDs. Add translated names and alternate spellings to `aliases`. Use `requiresWork` when a character alias needs context from its work.
- Use `items` for confirmed matches on individual wallpapers. Use the Workshop ID as the key and refer to existing IDs in `workIds`, `characters`, and `sceneryIds`.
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
