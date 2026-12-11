using System.IO;
using System.Text;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.Classification;

public enum AiExportFormat
{
    CompactJson,
    ChatBatches,
    FullLegacyJson
}

internal static class ClassificationExchange
{
    private static readonly JsonSerializerOptions CompactJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static Task WriteAsync(Stream output, IEnumerable<ClassificationInput> inputs,
        IReadOnlyList<string> keywords, ClassificationRules rules)
    {
        var entries = inputs.Where(item => item.WorkshopId is not null)
            .Select(item => new
            {
                item.WorkshopId, item.Title, item.Type, item.WorkshopTags, item.AuthorId, item.AuthorName
            });
        return JsonSerializer.SerializeAsync(output, new
        {
            version = ClassificationRules.CurrentVersion, entries, titleKeywords = keywords, rules
        }, ClassificationRules.JsonOptions);
    }

    public static Task WriteCompactAsync(Stream output, IReadOnlyList<ClassificationInput> inputs,
        IReadOnlyList<string> keywords, ClassificationRules rules, ClassificationIndex? index = null)
    {
        var catalogWorks = (rules.Works ?? []).Select(work => new
        {
            id = work.Id,
            name = work.Name,
            aliases = work.Aliases is { Length: > 0 } ? work.Aliases : null,
            characters = work.Characters is { Length: > 0 }
                ? work.Characters.Select(ch => new
                {
                    id = ch.Id,
                    name = ch.Name,
                    aliases = ch.Aliases is { Length: > 0 } ? ch.Aliases : null
                }).ToArray()
                : null
        }).ToArray();

        var catalogScenery = (rules.Scenery ?? []).Select(s => new
        {
            id = s.Id,
            name = s.Name,
            aliases = s.Aliases is { Length: > 0 } ? s.Aliases : null
        }).ToArray();

        var entries = inputs.Where(item => item.WorkshopId is not null).Select(item =>
        {
            string[]? matchedWorks = ResolveMatchedWorkIds(item, index);
            return new
            {
                id = item.WorkshopId,
                title = item.Title,
                author = string.IsNullOrWhiteSpace(item.AuthorName) ? item.AuthorId : item.AuthorName,
                type = string.IsNullOrWhiteSpace(item.Type) ? null : item.Type,
                tags = item.WorkshopTags is { Count: > 0 } ? item.WorkshopTags : null,
                matchedWorks = matchedWorks is { Length: > 0 } ? matchedWorks : null
            };
        }).ToArray();

        var payload = new
        {
            version = ClassificationRules.CurrentVersion,
            format = "wallarchivist-ai-compact-v1",
            hint = "Return ONLY a delta JSON patch with new/updated works, scenery, or items. Existing rule IDs can be referenced directly without repeating them. Omit evidence/vision on obvious matches to save tokens.",
            ruleCatalog = new { works = catalogWorks, scenery = catalogScenery },
            titleKeywords = keywords.Take(160).ToArray(),
            entries
        };
        return JsonSerializer.SerializeAsync(output, payload, CompactJsonOptions);
    }

    public static async Task<(string BatchDirectory, int BatchCount)> WriteChatBatchesAsync(
        string jsonPath,
        IReadOnlyList<ClassificationInput> inputs,
        IReadOnlyList<string> keywords,
        ClassificationRules rules,
        ClassificationIndex? index = null,
        int batchSize = 75)
    {
        await using (var fs = File.Create(jsonPath))
            await WriteCompactAsync(fs, inputs, keywords, rules, index);

        string parentDir = Path.GetDirectoryName(jsonPath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(jsonPath);
        string batchDir = Path.Combine(parentDir, $"{stem}-batches");
        Directory.CreateDirectory(batchDir);

        var utf8NoBom = new UTF8Encoding(false);
        var validInputs = inputs.Where(item => item.WorkshopId is not null).ToArray();

        // File 00: Round 1 Alias Expansion Prompt Pack
        var round1 = new StringBuilder();
        round1.AppendLine("# 第 1 轮：扩充多语种别名（最省 Token，先跑这一轮！）");
        round1.AppendLine();
        round1.AppendLine("把本文件全部内容粘贴给 DeepSeek / Kimi / 豆包 / ChatGPT 等任意聊天框 AI。");
        round1.AppendLine("收到 AI 回复的 JSON 代码块后，点击代码块右上角【复制】，回到 WallArchivist 点【规则与数据 → 从剪贴板合并 AI 规则…】即可。");
        round1.AppendLine();
        round1.AppendLine("```text");
        round1.AppendLine("你是 WallArchivist 的壁纸分类整理助手。现在是【第 1 轮：扩充多语种别名与高频新作品】阶段。");
        round1.AppendLine("目标：根据下方高频标题词与样本标题，优先给已有作品/角色/景色补充常见英文、日文、缩写或别名（写 1 条别名可让软件本地自动吃掉几十张图，极大节省 Token），并补充明显高频的新作品规则。");
        round1.AppendLine();
        round1.AppendLine("硬性要求：");
        round1.AppendLine("1. 只输出一个纯 JSON 增量补丁（放在 ```json 代码块里），只包含本轮新增或扩充的 works / scenery，绝对不要复读未修改的旧规则，本轮不要输出 items。");
        round1.AppendLine("2. 所有 id 只能用小写英文字母、数字、连字符 - 或下划线 _（正则 ^[a-z0-9][a-z0-9_-]{0,79}$）；已有作品必须沿用下方目录里的原 id。");
        round1.AppendLine("3. 常见泛词（4K/60FPS/Live2D/Anime/Wallpaper/动态/高清）不要作为别名；容易重名的短角色名加 \"requiresWork\": true，短英文名加 \"matchWholeWords\": true。");
        round1.AppendLine("4. 输出格式示例：{\"version\":1,\"works\":[{\"id\":\"wuthering-waves\",\"name\":\"鸣潮\",\"aliases\":[\"WuWa\",\"鳴潮\"],\"characters\":[{\"id\":\"jinhsi\",\"name\":\"今汐\",\"aliases\":[\"Jinhsi\",\"今汐\"]}]}]}");
        round1.AppendLine();
        round1.AppendLine("【现有作品与角色 ID 简目】");
        AppendCompactCatalog(round1, rules, includeCharacters: false);
        round1.AppendLine();
        round1.AppendLine("【现有景色 ID 简目】");
        round1.AppendLine(string.Join(" | ", (rules.Scenery ?? []).Select(s => $"{s.Id}={s.Name}")));
        round1.AppendLine();
        round1.AppendLine("【本批高频标题词】");
        round1.AppendLine(string.Join(", ", keywords.Take(120)));
        round1.AppendLine();
        round1.AppendLine("【本批代表性标题样本（最多 120 条）】");
        foreach (var sample in validInputs.Select(i => i.Title).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().Take(120))
            round1.AppendLine("- " + SanitizeLine(sample));
        round1.AppendLine("```");
        await File.WriteAllTextAsync(Path.Combine(batchDir, "00-alias-expansion.txt"), round1.ToString(), utf8NoBom);

        // Numbered batches (75 entries per file, safe for 8K output models)
        int batchCount = 0;
        int totalBatches = Math.Max(1, (validInputs.Length + batchSize - 1) / batchSize);
        for (int offset = 0; offset < validInputs.Length; offset += batchSize)
        {
            batchCount++;
            var slice = validInputs.Skip(offset).Take(batchSize).ToArray();
            var sb = new StringBuilder();
            sb.AppendLine($"# 第 2 轮分批提示包（第 {batchCount} / {totalBatches} 批，共 {slice.Length} 条）");
            sb.AppendLine("# 使用方法：全选复制下方内容发给 AI → 复制 AI 输出的 JSON 代码块 → 在 WallArchivist 点【规则与数据 → 从剪贴板合并 AI 规则…】");
            sb.AppendLine();
            sb.AppendLine("你是 WallArchivist 壁纸分类助手。请对下方每条壁纸输出【极简增量 JSON 补丁】（只放一个 ```json 代码块）：");
            sb.AppendLine("规则与省流要求：");
            sb.AppendLine("1. 若标题明显含某作品/角色的外文名或缩写，优先写进 works/characters 的 aliases，无需再重复写 items；仅对标题不含专名或需精确定位的条目写 items。");
            sb.AppendLine("2. 引用下方已存在的 work/character/scenery ID 时，无需在 works 中重复抄写旧定义；只把【新增的作品/角色/别名】放进 works。");
            sb.AppendLine("3. 所有 id 仅限小写字母、数字、连字符 - 或下划线 _；items 的键必须是纯数字工坊 ID。");
            sb.AppendLine("4. 一眼能从标题认出的条目一律省略 workEvidence、evidence、vision（省 70% Token）；仅在联网查证冷门皮肤名时附 <=20 字极简 evidence。");
            sb.AppendLine("5. 对纯数字/Untitled/4K 等完全无文本线索的条目【禁止瞎猜】，直接跳过并在 JSON 外部列一句待看图清单。");
            sb.AppendLine("6. 格式：{\"version\":1,\"works\":[...],\"items\":{\"工坊ID\":{\"workIds\":[\"work-id\"],\"characters\":[{\"workId\":\"work-id\",\"characterId\":\"char-id\"}],\"sceneryIds\":[\"rain\"]}}}");
            sb.AppendLine();

            var relevantWorks = slice
                .SelectMany(item => ResolveMatchedWorkIds(item, index) ?? [])
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);
            if (relevantWorks.Count > 0)
            {
                sb.AppendLine("【本批已命中作品的现有角色 ID（优先复用）】");
                foreach (var w in (rules.Works ?? []).Where(w => relevantWorks.Contains(w.Id)))
                {
                    string chars = w.Characters is { Length: > 0 }
                        ? string.Join(", ", w.Characters.Select(c => $"{c.Id}={c.Name}"))
                        : "(暂无角色规则)";
                    sb.AppendLine($"- {w.Id} ({w.Name}): {chars}");
                }
                sb.AppendLine();
            }

            sb.AppendLine("【已有作品 ID 参考】");
            AppendCompactCatalog(sb, rules, includeCharacters: false);
            sb.AppendLine();
            sb.AppendLine("【已有景色 ID 参考】");
            sb.AppendLine(string.Join(" | ", (rules.Scenery ?? []).Select(s => $"{s.Id}={s.Name}")));
            sb.AppendLine();
            sb.AppendLine("【待分类壁纸（格式：工坊ID | 标题 | 作者 | 原标签 | 已命中作品）】");
            foreach (var item in slice)
            {
                string author = string.IsNullOrWhiteSpace(item.AuthorName) ? (item.AuthorId ?? "") : item.AuthorName;
                string tags = item.WorkshopTags is { Count: > 0 } ? string.Join(",", item.WorkshopTags.Take(5)) : "";
                string matched = string.Join(",", ResolveMatchedWorkIds(item, index) ?? []);
                sb.Append(item.WorkshopId).Append(" | ").Append(SanitizeLine(item.Title));
                if (!string.IsNullOrEmpty(author)) sb.Append(" | author:").Append(SanitizeLine(author));
                if (!string.IsNullOrEmpty(tags)) sb.Append(" | tags:").Append(SanitizeLine(tags));
                if (!string.IsNullOrEmpty(matched)) sb.Append(" | work:").Append(matched);
                sb.AppendLine();
            }

            await File.WriteAllTextAsync(Path.Combine(batchDir, $"batch-{batchCount:D3}.txt"), sb.ToString(), utf8NoBom);
        }

        return (batchDir, batchCount);
    }

    private static string[]? ResolveMatchedWorkIds(ClassificationInput item, ClassificationIndex? index)
    {
        if (index is null) return null;
        var ids = index.GetTags(item.Key)
            .Where(t => t.Key.Kind == FacetKind.Work && t.Key.Id.Length > 0)
            .Select(t => t.Key.Id)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return ids.Length > 0 ? ids : null;
    }

    private static void AppendCompactCatalog(StringBuilder sb, ClassificationRules rules, bool includeCharacters)
    {
        var works = rules.Works ?? [];
        if (works.Length == 0)
        {
            sb.AppendLine("(空)");
            return;
        }
        var chunks = new List<string>(works.Length);
        foreach (var w in works)
        {
            if (includeCharacters && w.Characters is { Length: > 0 })
            {
                string cList = string.Join(",", w.Characters.Select(c => $"{c.Id}={c.Name}"));
                chunks.Add($"{w.Id}={w.Name}[{cList}]");
            }
            else
            {
                chunks.Add($"{w.Id}={w.Name}");
            }
        }
        sb.AppendLine(string.Join(" | ", chunks));
    }

    private static string SanitizeLine(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : value.Replace('\r', ' ').Replace('\n', ' ').Trim();
}
