using System.Text.Json;
using WallArchivist.Classification;

internal static class AiClassificationWorkflowChecks
{
    public static void Run(Action<bool, string> check)
    {
        var baseRules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "aliases": ["Azur Lane"],
              "characters": [
                { "id": "new-jersey", "name": "新泽西", "aliases": ["New Jersey"] }
              ]
            }
          ],
          "scenery": [
            { "id": "rain", "name": "雨景", "aliases": ["Rain"] }
          ],
          "items": {
            "10001": {
              "workIds": ["azur-lane"],
              "sceneryIds": ["rain"]
            }
          }
        }
        """);

        // 1. Delta patch wrapped in Markdown fence + prose + missing version + uppercase/spaced IDs + Chinese work name + auto workEvidence -> workIds sync
        string messyDeepSeekReply = """
        这是本批次整理结果：
        ```json
        {
          "works": [
            {
              "id": "Azur_Lane",
              "name": "碧蓝航线",
              "aliases": ["アズールレーン", "AL"],
              "characters": [
                { "id": "azur-lane/St Louis", "name": "圣路易斯", "aliases": ["St. Louis"] }
              ]
            },
            {
              "id": "Blue Archive",
              "name": "蔚蓝档案",
              "aliases": ["BA"],
              "characters": [
                { "id": "Hina", "name": "空崎日奈", "aliases": ["Sorasaki Hina"] }
              ]
            }
          ],
          "scenery": [
            { "id": "Rain", "name": "雨景", "aliases": ["雨夜"] },
            { "id": "Night Sky", "name": "星空", "aliases": ["Starry Sky"] }
          ],
          "items": {
            "workshop:20002": {
              "workIds": ["碧蓝航线"],
              "characters": [{ "workId": "Azur_Lane", "characterId": "St Louis" }],
              "sceneryIds": ["Night Sky"]
            },
            "30003": {
              "workEvidence": { "Blue Archive": "工坊说明确认" },
              "characters": [{ "workId": "Blue Archive", "characterId": "Hina" }]
            }
          }
        }
        ```
        本批完成 2 条。
        """;

        var (merged, summary) = baseRules.MergeWithPatch(messyDeepSeekReply);
        check(summary.AddedWorks == 1 && summary.UpdatedWorks == 1 && summary.AddedCharacters == 2
            && summary.AddedScenery == 1 && summary.UpsertedItems == 2,
            "MergeWithPatch summarizes added/updated works, characters, scenery, and items accurately");

        var azur = merged.Works!.Single(w => w.Id == "azur-lane");
        check(azur.Aliases!.Contains("アズールレーン") && azur.Aliases.Contains("Azur Lane")
            && azur.Characters!.Any(c => c.Id == "new-jersey")
            && azur.Characters!.Any(c => c.Id == "st-louis"),
            "MergeWithPatch merges aliases and appends new characters without dropping existing characters");

        var ba = merged.Works!.Single(w => w.Id == "blue-archive");
        check(ba.Characters!.Single().Id == "hina", "MergeWithPatch normalizes uppercase/spaced work and character IDs");
        check(merged.Items!.ContainsKey("10001"), "MergeWithPatch preserves untouched historical items");
        check(merged.Items["20002"].WorkIds!.Contains("azur-lane")
            && merged.Items["20002"].Characters!.Single().CharacterId == "st-louis"
            && merged.Items["20002"].SceneryIds!.Single() == "night-sky",
            "MergeWithPatch resolves Chinese work names, workshop: prefix, and remapped slugs in items");
        check(merged.Items["30003"].WorkIds!.Contains("blue-archive")
            && merged.Items["30003"].WorkEvidence!["blue-archive"] == "工坊说明确认",
            "MergeWithPatch auto-syncs workEvidence keys into workIds so validation never fails");

        // 2. Unwrap { "rules": { ... } } wrapper and preserve existing item tags when merging same item ID
        string wrappedPatch = """
        {
          "rules": {
            "version": 1,
            "items": {
              "10001": {
                "characters": [{ "workId": "azur-lane", "characterId": "new-jersey" }],
                "customTags": ["动态车库"]
              }
            }
          }
        }
        """;
        var (merged2, _) = merged.MergeWithPatch(wrappedPatch);
        check(merged2.Items!["10001"].SceneryIds!.Contains("rain")
            && merged2.Items["10001"].Characters!.Single().CharacterId == "new-jersey"
            && merged2.Items["10001"].CustomTags!.Contains("动态车库"),
            "MergeWithPatch unwraps rules wrapper and merges fields onto existing item IDs");

        // 3. Compact JSON and Chat Batch export verification
        var inputs = new[]
        {
            new ClassificationInput("k1", "10001", "Azur Lane 碧蓝航线 测试", null, "Video", ["Anime"], [], "a1", "AuthorA"),
            new ClassificationInput("k2", "20002", "Untitled 4K", null, "Scene", [], [], "a2", "AuthorB")
        };
        var idx = new ClassificationIndex(inputs, merged2);

        using var ms = new MemoryStream();
        ClassificationExchange.WriteCompactAsync(ms, inputs, ["azur", "lane"], merged2, idx).GetAwaiter().GetResult();
        ms.Position = 0;
        using var compactDoc = JsonDocument.Parse(ms);
        check(compactDoc.RootElement.GetProperty("format").GetString() == "wallarchivist-ai-compact-v1"
            && !compactDoc.RootElement.TryGetProperty("rules", out _)
            && compactDoc.RootElement.TryGetProperty("ruleCatalog", out _)
            && compactDoc.RootElement.GetProperty("entries")[0].GetProperty("matchedWorks")[0].GetString() == "azur-lane",
            "Compact export omits historical rules.items and includes ruleCatalog + matchedWorks");

        string tmpDir = Path.Combine(Path.GetTempPath(), "wallarchivist-batch-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpDir);
            string baseJson = Path.Combine(tmpDir, "export.json");
            var (batchDir, batchCount) = ClassificationExchange.WriteChatBatchesAsync(baseJson, inputs, ["azur"], merged2, idx, batchSize: 1).GetAwaiter().GetResult();
            check(batchCount == 2
                && File.Exists(baseJson)
                && File.Exists(Path.Combine(batchDir, "00-alias-expansion.txt"))
                && File.Exists(Path.Combine(batchDir, "batch-001.txt"))
                && File.Exists(Path.Combine(batchDir, "batch-002.txt")),
                "Chat batch exporter generates Round-1 alias pack and chunked batch files");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
