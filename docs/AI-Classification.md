# AI classification guide

## Use the guide

1. Filter the library to the results you want to fix. For missing works, open **作品待确认** (Unconfirmed work). For missing characters, start with a known work.
2. In **规则与数据** (Rules and Data), select **导出 AI 分类数据…** (Export AI classification data). Choose **导出当前结果** (Export current results) when available.
3. Give the exported JSON and this guide to the assistant. If the assistant requests a visual check, supply a preview or video frame for that item.
4. Review the returned JSON file. In **规则与数据**, select **导入分类规则…** (Import classification rules) and check the rule counts before you apply the file.

## Instructions for the AI

### Reduce the data before you classify

- If you can run a script, use it to read the export and reuse explicit assignments and unambiguous aliases from `rules`. Keep any confirmed work when only the character is missing.
- Group unresolved entries that share a distinctive clue and the same work context. Use `titleKeywords` to find clues and reuse lookups across matching entries. Apply a label only where the evidence supports that item.
- For each group, give the model only the Workshop IDs, titles, known work, and relevant tags or candidates. Keep the full export and existing rules in files.

### Choose the check that can resolve each label

1. **Text.** Start with the title and Workshop tags. If a lookup can resolve the label, use the Workshop ID, a distinctive full title, or the key terms with the known work. Pick the strongest query first. Read only the evidence you need.
2. **Small vision-language model (VLM).** If an image can resolve a generic title or a text conflict, use a small or local VLM. Send one clear preview or frame. If the work is known, limit the character candidates to that work.
3. **Larger VLM.** If a visible detail can settle a case the smaller model leaves open, ask a larger VLM for a label and one short clue. Supply the image and any remaining candidates.

The export supplies metadata. Use media supplied separately for visual checks. Stop when the evidence supports the label. If the available checks leave it uncertain, leave that label unresolved.

### Merge the changes and save the rules

- Have the model return only new or changed assignments and aliases. Reuse work and character IDs. Use `requiresWork` for character names that need work context.
- Use `items` with Workshop IDs for per-item matches. For visual evidence, use `vision.source` and an optional short `vision.clue`.
- Merge the changes into the export's existing `rules` with a script when available. Preserve `version` and every existing field that the changes do not affect. Check that each reference points to an existing ID.
- Save the complete merged `rules` object as a standalone JSON file for import. If you can only return text, return the compact changes and tell the user to merge them into `rules` before import.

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
