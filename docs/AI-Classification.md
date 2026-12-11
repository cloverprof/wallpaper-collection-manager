# WallArchivist 多 AI 省流分类指南（AI Classification Guide）

> **致 Coding Agent / 自动化助手（`<agent_quickstart>`）**
>
> If you are a local coding agent (Codex, Claude Code, Antigravity, Cursor, Cline, etc.) reading this file:
> 1. **Prefer Compact JSON (`wallarchivist-ai-compact-v1`)** over legacy full exports—never load or echo unchanged `rules.items`.
> 2. **Output Delta JSON Patches only** (`{ "version": 1, "works": [...], "scenery": [...], "items": {...} }`). WallArchivist `v0.3.1+` natively merges delta patches (preserving all unmentioned local works, characters, scenery, items, and manual tag overrides). Existing rule IDs can be referenced directly inside `items` without re-declaring their `works`/`scenery` definitions.
> 3. **Follow the 4-stage token funnel**: (Stage 1) Expand multilingual `aliases` on `works`/`characters`/`scenery` from `titleKeywords` first—never emit per-item `items` entries for wallpapers whose titles already match an alias; (Stage 2) Batch remaining items (`60–80` per model call) using `matchedWorks` to narrow character candidates; (Stage 3) Batch-deduplicate web lookups for skin names / creator tags / Workshop IDs; (Stage 4) Use 20-grid numbered contact sheets (`-sheets/sheet-*.jpg`) or local preview/video mid-frames for zero-text wallpapers (start with a lightweight VLM; escalate to a stronger model only on specific doubts; compare against existing characters in the same work for clustering).
> 4. **Strict token & validation rules**: Omit `workEvidence`, `evidence`, and `vision` for obvious matches (saves 60–75% output tokens); only attach a brief `<= 25`-char clue when verified via web search or visual inspection. All rule `id` values must match `^[a-z0-9][a-z0-9_-]{0,79}$` (lowercase ASCII, digits, `-`, `_`). Every key in `workEvidence` must appear in that item's `workIds`. Use `replaceTitleWorksAndCharacters: true` only when correcting a false automatic title match. Never invent a work or character for unverified zero-text wallpapers—leave them unconfirmed or tag broad subject (`topic-…` / `sceneryIds` / `customTags`).

---

## 一、先看你手头有什么 AI，选最顺手的路线

无论你只有**免费网页版 DeepSeek**，还是有**能传图的网页 AI**，或是**本地代码 Agent**，WallArchivist（`v0.3.1+`）都内置了对应的省 Token 导出格式和一键合并入口，不需要手写合并脚本。

| 你的 AI 环境 | 典型代表 | 软件里选什么导出格式 | 怎么导入回软件 | 推荐识别路径 |
| --- | --- | --- | --- | --- |
| **路线 A：纯文本网页聊天框**（单次输出上限 4K–8K Token，无脚本无看图） | 网页版 DeepSeek、Kimi、豆包、免费 ChatGPT | **网页聊天框分批提示包**（自动切 `00-alias-expansion.txt` + 每批 75 条 `batch-001.txt`…） | 直接点 AI 代码块右上角 **复制** → 软件里点 **规则与数据 → 从剪贴板合并 AI 规则…** | 第 1 轮扩别名 → 第 2 轮分批归类 → 无文本线索项直接留待看图，不瞎猜 |
| **路线 B：带联网搜索的 AI** | DeepSeek 联网版、Gemini、ChatGPT Search、Perplexity | **网页聊天框分批提示包** 或 **省流紧凑 JSON** | 复制代码块 → **从剪贴板合并 AI 规则…**，或保存 JSON 后 **增量合并导入** | 针对只有皮肤名、活动曲名、画师 tag 的条目，按工坊 ID 或独特词批量联网核实 |
| **路线 C：网页多模态看图 AI**（无终端，但能上传图片） | Gemini、ChatGPT、Claude、豆包看图、Kimi 看图 | 任意格式 + 勾选 **同时导出编号预览拼图（每张 20 格 JPG）** | 每次拖 1–3 张 `sheet-00X.jpg` 进聊天框 → 复制增量 JSON → **从剪贴板合并 AI 规则…** | 专门收割纯数字编号、`Untitled`、`4K 60FPS` 等标题无字壁纸（1 张图看 20 张） |
| **路线 D：本地终端 / 代码 Agent**（有本地文件与脚本权限） | Claude Code、Codex、Antigravity、Cursor、Cline | **省流紧凑 JSON**（可选勾选预览拼图，也可直读本地工坊 `preview.*` 与原视频帧） | 保存增量 JSON 后选 **导入分类规则… → 增量合并**，或由 Agent 校验后写入 | 全自动四阶漏斗：脚本词频扩别名 → 并发查工坊页 → 拼图/中段视频帧分层视觉核对 + 同角色聚簇 |

> **导出前必做一步（省一半以上工作量）**：
> - 先点 **规则与数据 → 从 Steam 补全工坊作者**，把工坊原标签和作者名补齐。
> - 找未分类作品时，先点进 **作品待确认** 再导出（范围选「当前筛选结果」）；给某个大作品补角色时，先进入该作品文件夹并打开顶栏 **待补角色标签** 再导出。**不要每次都导出全库 2,000 张！**

---

## 二、所有 AI 通用的「四阶省 Token 黄金漏斗」

想用最少 Token 达到最高准确率，**千万不要上来就让 AI 一张张写 `items`**。按下面 4 轮顺序推进，每跑完一轮合并一次再刷新筛选，剩余条目会断崖式减少：

### 第 1 轮：扫高频词补多语种 `aliases` 批量撞库（性价比最高）
- **核心原理**：给作品/角色/景色补 1 条英文、日文、繁体或常见缩写别名（例如给「鸣潮」补 `WuWa`，给「碧蓝航线」补 `Azur Lane`、`アズールレーン`，给「初音未来」补 `Hatsune Miku`、`ミク`），WallArchivist 本地引擎就能瞬间自动归类几十张壁纸，**零 `items` Token 开销，而且以后新订阅的壁纸也能自动命中**。
- **操作**：
  - 网页聊天框用户：直接把导出的 `-batches/00-alias-expansion.txt` 全选复制发给 AI。
  - Agent 用户：先读紧凑 JSON 里的 `titleKeywords` 与 `entries` 标题词频，只输出新增/扩充的 `works` 与 `scenery` 别名补丁。
- **合并后**：回到软件刷新 **作品待确认**，这一轮通常就能直接消掉 50%–75% 的未分类壁纸。

### 第 2 轮：已知作品内分批补角色（缩小候选池，准确率翻倍）
- **核心原理**：进入某个作品文件夹（或全库）开启顶栏 **待补角色标签**，此时导出的每条记录都会自带 `matchedWorks`（已命中的作品 ID），AI 只需在对应作品的角色池里匹配皮肤名、称号或外文拼写，幻觉率极低。
- **操作**：
  - 网页聊天框（8K 输出上限，如 DeepSeek）：每次发一个 `batch-00X.txt`（默认 **75 条/批**，极简增量 JSON 输出仅约 1.5K–3K Token，绝不会中途截断）。
  - 复制 AI 输出的 JSON 代码块 → 点 **规则与数据 → 从剪贴板合并 AI 规则…** → 确认新增数量后点 **合并应用**。

### 第 3 轮：联网反查冷门皮肤名 / 活动名 / 工坊 ID
- **适用对象**：标题里既没写作品名也没写角色名，但有独特专名（例如皮肤名「漆黑的超极速前奏」、活动曲名、画师 ID、或特殊英文副标题）。
- **省流技巧**：
  - 相同词组或同一作者的壁纸合并成一次检索，不要重复搜同一个词。
  - 可直接搜 `"<独特词>" Wallpaper Engine` 或查 Steam 工坊页 `https://steamcommunity.com/sharedfiles/filedetails/?id=<WorkshopId>` 的简介与评论区。
  - 查实的高频系列/皮肤词优先反哺到 `aliases`；单张特例写入 `items`，此时附一句 `<= 25` 字的极简 `evidence` 方便日后核对。

### 第 4 轮：20 格编号预览拼图 / 视频抽帧视觉识别 + 诚实兜底
- **适用对象**：纯数字、`Untitled`、`4K 60FPS`、纯颜文字等**完全没有文本线索**的壁纸。
- **铁律**：**纯文本 AI 到这一步必须停手**，直接跳过并在末尾列出待看图清单，**严禁靠猜编造角色或作品**！
- **看图路线**：
  - **网页多模态 AI（路线 C）**：导出时勾选 **同时导出编号预览拼图（每张 20 格 JPG）**。每张 `sheet-00X.jpg` 顶部黑条都印着清晰的 `#01  <WorkshopId>`（已自动跳过 GIF 黑屏首帧），每次上传 1–3 张拼图并粘贴下面的【提示词模板 ③】，AI 一眼能认出 20–60 张壁纸。
  - **本地代码 Agent（路线 D）**：优先读 `20 格拼图` 批量初筛（小/轻量视觉模型先扫，仅对存疑项调用高阶视觉模型）；遇到开头黑屏或背影看不清的动态视频壁纸，抽取原视频中段清晰帧；同作品内可把未标图与该作品已有角色的缩略图并排比对发色、瞳色、服饰做**同角色聚簇**。
- **诚实兜底分级**：
  - 确认具体作品与角色 → 写进 `workIds` + `characters`。
  - 只能确认大类题材、看不出具体 IP → 归入 `topic-scenery`（风景）/ `topic-anime-characters`（动漫人物）等 `topic-…` 占位作品，或仅打 `sceneryIds` / `customTags`。
  - 完全无法判断 → 留空不动，不要乱塞。

---

## 三、增量 JSON 规范与 5 条校验硬规矩

WallArchivist `v0.3.1+` 的 **从剪贴板合并 AI 规则…** 与 **导入分类规则… → 增量合并（推荐）** 会自动完成以下容错：
- 自动剥离聊天框自带的 ```` ```json ... ``` ```` 代码块围栏与前后闲聊文字；
- 自动解包 `{ "rules": { ... } }` 包装层，缺省 `"version"` 自动按 `1` 补全；
- 自动合并已有作品/角色/景色的 `aliases` 并追加新角色，**绝不覆盖未提及的旧规则、旧 `items` 与本地手动标签**；
- 即使 AI 不小心把 `id` 写了大写字母、空格或中文现有作品名，合并器也会尽量规范化并映射到已有规则 ID；但为了让 AI 输出最干净，请依然在提示词中声明以下 **5 条硬规矩**：

1. **只输出增量补丁**：只放本轮新增或修改的 `works`、`scenery`、`items`；引用本地已有作品/角色/景色 ID 时**不需要在 `works`/`scenery` 里重抄旧定义**。
2. **规则 `id` 格式**：所有 `work.id`、`character.id`、`scenery.id` 仅用小写英文字母、数字、连字符 `-` 或下划线 `_`（正则 `^[a-z0-9][a-z0-9_-]{0,79}$`）；`items` 的键必须是纯数字 Steam 工坊 ID（字符串）。
3. **显见匹配一律省略 `evidence` 与 `vision`（核心省 Token 铁律）**：`workEvidence`、`characters[].evidence`、`vision` 全都是可选字段！标题或画面一眼能认出的条目直接省略，每条可省 **60%–75% 输出 Token**；仅在联网查证冷门线索或看图推理非显见角色时附一句 `<= 25` 字极简说明。
4. **`workEvidence` 键必须同步出现在 `workIds` 中**：如果某条目写了 `"workEvidence": { "azur-lane": "皮肤名" }`，同条目的 `"workIds"` 必须包含 `"azur-lane"`。
5. **纠正标题误匹配**：若某壁纸标题含歧义词导致自动匹配了错误作品或角色（例如《胡桃夹子》误匹配进原神胡桃），在 `items` 写明正确标签并加上 `"replaceTitleWorksAndCharacters": true`。

### 极简增量补丁示例（可直接合并）

```json
{
  "version": 1,
  "works": [
    {
      "id": "wuthering-waves",
      "name": "鸣潮",
      "aliases": ["WuWa", "鳴潮"],
      "characters": [
        { "id": "jinhsi", "name": "今汐", "aliases": ["Jinhsi", "今汐"] },
        { "id": "rover", "name": "漂泊者", "aliases": ["Rover"], "requiresWork": true, "matchWholeWords": true }
      ]
    }
  ],
  "scenery": [
    { "id": "rain", "name": "雨景", "aliases": ["雨夜", "Rainy"] }
  ],
  "items": {
    "3813286111": {
      "workIds": ["azur-lane"],
      "characters": [{ "workId": "azur-lane", "characterId": "new-jersey" }],
      "customTags": ["动态车库"]
    },
    "3899001234": {
      "workIds": ["genshin-impact"],
      "workEvidence": { "genshin-impact": "工坊简介标注皮肤来源" },
      "characters": [{ "workId": "genshin-impact", "characterId": "furina", "evidence": "拼图#04确认礼帽与异色瞳" }],
      "sceneryIds": ["rain"],
      "vision": { "source": "20格预览拼图", "clue": "雨夜蓝发礼帽角色" }
    },
    "3900005678": {
      "workIds": ["topic-scenery"],
      "sceneryIds": ["rain"],
      "replaceTitleWorksAndCharacters": true
    }
  }
}
```

---

## 四、三套可直接复制的提示词模板

### 模板 ①：第 1 轮 · 扫高频词扩充多语种别名（适配所有文本 AI）

> 若你导出时选了「网页聊天框分批提示包」，`-batches/00-alias-expansion.txt` 里已自动填好数据，直接全选粘贴即可。手动发紧凑 JSON 时可附下面提示词：

```text
你是 WallArchivist 壁纸分类助手。现在执行【第 1 轮：扩充多语种别名与明显高频新作品】。
请阅读我提供的 ruleCatalog（现有规则 ID 目录）、titleKeywords 和 entries 标题：
1. 优先给现有作品、角色、景色补充高置信度的英文、日文、繁体或常见缩写 aliases（写 1 条别名可自动覆盖几十张壁纸）。
2. 为出现多次且不在现有目录中的知名游戏/动漫/系列新增 works 规则。
3. 严禁把 4K、60FPS、Live2D、Wallpaper、Anime、动态、高清 等泛词写入 aliases；短英文或易撞词的角色加 "requiresWork": true 和 "matchWholeWords": true。
4. 只输出一个 ```json 代码块（增量补丁，version: 1），只放本轮新增或扩充的 works / scenery，绝对不要复读未修改的旧规则，本轮不要输出 items。
5. 所有 id 必须为小写字母、数字、连字符或下划线（如 blue-archive）；已有作品必须沿用 ruleCatalog 里的原 id。
6. 代码块后用一行汇报：扩充已有作品 X 个、新增作品 Y 个、新增角色 Z 个。
```

### 模板 ②：第 2 轮 · DeepSeek 等聊天框每批 75 条极简增量归类（防 8K 截断）

> 若导出了「网页聊天框分批提示包」，直接复制 `batch-001.txt`、`batch-002.txt`… 全文发给 AI 即可。

```text
你是 WallArchivist 壁纸分类助手。请对下方壁纸输出【极简增量 JSON 补丁】（只放一个 ```json 代码块，避免超输出上限）：
1. 若标题明显含某作品/角色的外文名或缩写，优先补进 works/characters 的 aliases，不用再对每张重复写 items；仅对标题不含专名或需要精确指定的壁纸写 items。
2. 引用本地已存在的 work/character/scenery ID 时，不要在 works 里重复抄写旧定义；只把【新增的作品/角色/别名】写进 works。
3. 所有 id 仅限小写字母、数字、连字符 - 或下划线 _；items 的键必须是纯数字工坊 ID。
4. 省 Token 铁律：一眼可认出的条目一律省略 workEvidence、evidence、vision；仅在联网查证冷门皮肤名时写 <=20 字极简 evidence，且 workEvidence 的键必须同时出现在 workIds 中。
5. 对纯数字、Untitled、4K 等完全无文本线索的条目【禁止瞎猜】，直接跳过不写入 JSON。
6. 在 JSON 代码块外用两行汇报：① 本批确认归类 X 条、扩充别名 Y 条；② 跳过无文本线索待看图 ID 列表。
```

### 模板 ③：第 4 轮 · 20 格编号预览拼图看图归类（适配 Gemini / GPT / Claude / 豆包 / Kimi 等看图 AI）

> 在 WallArchivist 导出时勾选 **同时导出编号预览拼图**，把 `-sheets/sheet-001.jpg`（每次 1–3 张）拖进聊天框，并附上对应几行的 `sheets-index.txt` 和下面提示词：

```text
你是 WallArchivist 视觉壁纸分类助手。我上传了 20 格编号预览拼图（每格顶部黑条标有 #序号 和纯数字 Steam 工坊 ID），并附上了对应标题索引与已有规则 ID 目录。
请逐格看图识别，只输出一个 ```json 增量补丁代码块：
1. 识别到明确作品或角色时，写入 items["工坊ID"] 的 workIds 和 characters（优先复用已有 ID；新作品/新角色请在同补丁的 works 中定义，id 仅用小写字母/数字/连字符）。
2. 看不出具体 IP 但能明显看出画面主题（如雨景、夜景、星空、森林、海岸、雪景）时，只写 sceneryIds 和/或 customTags，或归入已有 topic-scenery / topic-anime-characters 占位作品。
3. 画面模糊、黑屏或拿不准的角色【禁止瞎猜】，直接跳过，不要编造名字。
4. 省 Token 要求：明显认出的省略 vision/evidence；拿不准但有依据的只写一句 <=20 字中文线索到 vision.clue（source 写 "20格预览拼图"）。
5. 在代码块后用一行列出：本张拼图识别 X / 20 格，剩余无法辨认的 #序号。
```

---

## 五、常见问题速查

- **Q：网页版 DeepSeek 还是回复到一半断了怎么办？**
  把单批粘贴条数从 75 条减半到 35–40 条，并确认没有要求它写 `evidence` 或复读旧规则。
- **Q：AI 输出了大写 ID 或带着 ```` ```json ```` / 一堆中文解释，能直接导入吗？**
  可以。点 AI 回复代码块右上角复制，直接在软件里点 **规则与数据 → 从剪贴板合并 AI 规则…**，程序会自动剥离代码围栏、规范化常见格式差异并弹出合并预览让你确认。
- **Q：多次合并会不会把我自己手动改过的标签冲掉？**
  不会。增量合并只追加/更新补丁里提到的规则和条目，你手动在 **编辑标签…** 里做的修正独立保存在 `classification.manual.json`，优先级始终高于自动与导入规则；同时每次合并都会自动备份上一版 `classification.rules.json.previous`。
