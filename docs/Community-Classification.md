# 社区分类库与投稿

[使用指南](User-Guide.md) · [AI 分类教程](AI-Classification-Tutorial.md) · [下载社区规则](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)

**只想用现成分类**，在「规则与数据 → 检查更新社区分类库…」查看版本。**想贡献分类**，请用「分享与贡献」里的社区贡献包。普通壁纸分享包、AI 输入文件、配置备份和社区贡献包用途不同。

## 1. 分类优先级

| 优先级 | 位置 | 更新影响 |
| --- | --- | --- |
| 手动标签 | `classification.manual.json` | 右键编辑的修正优先。要重新跟随自动匹配，选择「恢复自动标签」后保存。 |
| 个人规则 | `classification.rules.json` | 保存 AI 增量和个人分类。已指定作品或角色的条目优先。仅有私人标签的条目仍可使用社区作品和角色。 |
| 社区库 | `classification.community.json` | 还没下载过时使用随包的 `Assets/ClassificationRules.json`。整包更新替换社区层，保留前两层。 |

- 在客户端内合并 AI 补丁或重命名/合并分类时，若引用到仅存在于社区层的作品、角色或景色，程序会自动将对应词条快照进你的 `classification.rules.json`，防止未来社区调整词典导致本地校验报错。
- 在本地把某个社区分类合并到另一个分类后，重定向关系会保存在 `classification.community.meta.json`，后续社区包热更不会让旧分类重新复活。
- 在壁纸右键 **查看标签** 中，来自社区层的标签会明确标示来源为 `社区分类库`（英文界面显示 `Community catalog`）。

## 2. 使用与投稿

### 检查更新

启动时程序会检查更新清单，发现新版后可点「一键更新」。在「规则与数据 → 检查更新社区分类库…」也可选择以下操作。

- **在线检查更新** 依次尝试 jsDelivr 和 GitHub。下载后按清单核对 SHA-256。
- **从本地文件加载** 选择 `community-classification.json` 或压缩的 `.gz`，不要选择 `manifest.json`。离线包可从 [GitHub Release](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest) 获取。
- **从剪贴板识别短码 / 社区包** 支持原始 JSON、短码 `WALLARCHIVIST-DELTA:v1:…` 和链接。遇到外部链接先确认地址。导入前注意提示里的增量合入或整包替换。
- **停用与重置** 取消勾选可以停用社区匹配。需要回退时选「恢复为随包内置版本」。后续整包更新可能替换仅合入社区层的增量，个人修正请存到个人规则或手动标签。

### 导出贡献包

选「整个壁纸库」时，若有可用历史，默认勾选「包含已删除或退订的历史分类」。只想贡献仍在本机的壁纸就取消勾选。选择「当前筛选结果」时不加入历史。排除 R-18 时，无法确认分级的历史记录也会跳过。

勾选框显示候选数。预览显示剔除社区已有结果后实际纳入的历史数。工坊 ID 仍可用于查回已退订的作品，请在发送前核对。历史文件本身不会打包。

1. 在 **规则与数据 → 分享与贡献 → 导出社区分类贡献包…** 选范围。默认包含全部分级，可勾选排除 R-18。昵称和说明可留空。
2. 点「下一步：脱敏体检」。导出会剥离私人标签、显示名、壁纸标题、本地路径和识别依据。**工坊 ID、作品、角色、景色、填写的昵称和说明仍可见。** 工坊 ID 可以查回原页面，公开前请检查。
3. 选择一种方式自行发送。导出与复制不会自动发送邮件或发布 Issue。

| 方式 | 操作 |
| --- | --- |
| 邮箱 | 发到 `wallarchivist@163.com`。不超过 200 条且不超过 80 KiB 可复制 JSON 到正文，更大时保存为 .json 附件。 |
| Issue | 在 [投稿页面](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml) 提交。内容公开可见。 |
| PR | 将单个文件放进 `community/submissions/YYYY-MM-DD-昵称.json`，保留汇总文件和清单给维护者生成。GitHub Actions 会执行校验。 |

## 3. 给维护者的每周收稿与合库流程

邮件投稿默认匿名。收稿脚本用邮件摘要区分文件，署名统一写成 Anonymous，备注只记录投稿来自正文或附件。重复收取同一封邮件不会重复计票。校验失败的邮件保留未读，脚本会暂停本次自动合库。脚本内置安全护栏：单封邮件上限 12 MB、附件与 GZip 解压上限 8 MB、单封邮件 MIME 分段上限 200、外部校验子进程超时 120 秒，并过滤 IMAP 头部控制字符。

1. **自动收 163 投稿邮件并合库**（依赖本机 `.gitignore` 忽略的 `community/.mail-inbox.local.json` 或环境变量 `WALLARCHIVIST_IMAP_EMAIL` / `WALLARCHIVIST_IMAP_AUTH_CODE`，绝不接触私人主邮箱，也不入库）：

```powershell
# 预演只读查看未读投稿（不写文件、不标已读）
python scripts/fetch-community-mail.py --dry-run

# 正式拉取 163 邮箱未读投稿（正文与 .json/.gz 附件均自动识别清洗）+ 一键合库 + 同步内置底包
python scripts/fetch-community-mail.py --build --sync-assets --version 2026.12.19.1
```

2. **手动合库或生成评论区压缩短码**：

```powershell
# 自动校验全部投稿、按投票规则合库并生成最新 community-classification.json 与 manifest.json
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --build-community community --version 2026.12.19.1

# 可选：把本周小增量压成一条评论区短码（WALLARCHIVIST-DELTA:v1:...）发到 B站 / 贴吧 / 小黑盒
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --encode-code community/submissions/2026-12-19-weekly.json --community community

# 核验总库完整性与全量回归测试
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release
```

**多份投稿同 ID 冲突解决规则**：
1. 若仓库存在 `community/overrides.json`（维护者权威裁决文件），其中条目拥有最高优先级且不报冲突。
2. **具体作品 IP 优先于泛题材占位**：若某投稿只标了 `topic-*`（如 `topic-anime-characters`），另一投稿标出了真实作品 IP（如 `wuthering-waves`），自动采用真实作品 IP，不视为冲突。
3. **真实 IP 间冲突**：按多数投票决胜（票数相同时取文件名字典序靠后的较新投稿），并输出 `[WARNING] WARN_ITEM_CONFLICT` 明确列出工坊 ID 与竞争票数，方便维护者抽查或写入 `community/overrides.json`。

## 4. 给 AI / Coding Agent 的执行协议（Machine Spec）

### 4.1 支持的容错输入格式
校验引擎 `CommunityClassification.SanitizeAndValidate` 自动兼容以下 4 类输入（自动去除 UTF-8 BOM、Markdown 代码围栏、注释与尾随逗号）：
1. **标准社区贡献包（推荐）**：`{ "format": "wallarchivist-community-submission-v1", "contributor"?: "...", "note"?: "...", "rules": { "version": 1, "works": [...], "scenery": [...], "items": {...} } }`
2. **完整或增量分类规则 JSON**：`{ "version"?: 1, "works"?: [...], "scenery"?: [...], "items"?: {...} }`（与 `docs/AI-Classification.md` 的增量补丁兼容）。
3. **壁纸分享包自动降级提取**：若误传 `wallarchivist-share-pack-v1`，自动仅提取 `rules` 与 `items` 中的客观 `workIds`/`characters`/`sceneryIds`/`replaceTitleMatches`，丢弃标题、体积、自定义名与壁纸集，并给出 `INFO_EXTRACTED_FROM_SHARE_PACK`。
4. **误传待分类输入文件拦截**：检测到 `wallarchivist-ai-compact-v1` 时立即返回阻断错误 `ERR_INPUT_NOT_RESULT`，防止脏数据入库。

### 4.2 硬性脱敏与防污染规则
- **仅保留客观维度**：`works`、`scenery` 与 `items` 中的 `workIds`、`characters`（不含 `evidence`）、`sceneryIds`、`replaceTitleWorksAndCharacters`。
- **强制剥离字段**：所有 `customTags`、`vision`、`workEvidence`、`characters[].evidence` 会被自动剥离；剥离后不含任何客观字段的空条目会被自动丢弃（`INFO_DROPPED_EMPTY_ITEMS`）。
- **ID 与词典护栏**：
  - `work.id` / `character.id` / `scenery.id` 必须匹配 `^[a-z0-9][a-z0-9_-]{0,79}$`，尽量复用 `community/community-classification.json` 中已有规范 ID。
  - `items` 键必须是纯数字 Steam 工坊 ID（若带 `workshop:` 前缀会自动剥离）。
  - 泛词黑名单（`4k`、`live2d`、`wallpaper`、`壁纸`、`动态` 等）与单字符 ASCII 别名会被自动过滤（`INFO_FILTERED_POISON_ALIASES`）。
  - 单字中文角色名自动强制 `requiresWork: true`；新增含 2–3 位短英文名的角色若未设 `requiresWork` / `matchWholeWords` / `matchTitle: false`，自动补齐 `matchWholeWords: true` 并输出 `WARN_SHORT_CHAR_ALIAS_GUARDED`。
  - 新增作品若包含极短匹配词（1 字中文或 2 位纯 ASCII 缩写），输出 `WARN_SHORT_WORK_ALIAS` 供人工/Agent 复核。
  - 默认包含全年龄分级壁纸与词条；若需过滤显式成人级 DLsite `rj*` 及露骨词条，可在导出界面勾选排除或在 CLI 传入 `--exclude-adult`（触发 `WARN_FILTERED_EXPLICIT_WORK`）。

### 4.3 Agent 本地自检与合库 CLI 契约
```powershell
# 清洗并生成标准单文件投稿（可直接对本地规则或 AI 输出运行）
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --sanitize-submission <input.json> community/submissions/<YYYY-MM-DD-name>.json --baseline community/community-classification.json --contributor "<handle>" --note "<summary>"

# 仅校验单份投稿（返回码 0 = 通过，1 = 存在 ERR_* 阻断项）
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-submission community/submissions/<YYYY-MM-DD-name>.json --community community

# 全仓 PR 校验（检查所有 submissions/*.json、模拟合并、校验 manifest.json SHA-256）
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community
```

### 4.4 分级诊断码速查
- **`[INFO]`（自动容错完成，不阻断）**：`INFO_DECODED_COMPACT_CODE`、`INFO_EXTRACTED_FROM_SHARE_PACK`、`INFO_FILTERED_POISON_ALIASES`、`INFO_STRIPPED_PRIVATE_FIELDS`、`INFO_DROPPED_EMPTY_ITEMS`、`INFO_PENDING_REBUILD`
- **`[WARN]`（自动加锁或需复核，不阻断）**：`WARN_SHORT_CHAR_ALIAS_GUARDED`、`WARN_SHORT_WORK_ALIAS`、`WARN_FILTERED_EXPLICIT_WORK`、`WARN_ITEM_CONFLICT`
- **`[ERROR]`（阻断合并，必须修复）**：`ERR_EMPTY_OR_INVALID_JSON`、`ERR_ROOT_NOT_OBJECT`、`ERR_INPUT_NOT_RESULT`、`ERR_MISSING_RULES`、`ERR_JSON_SYNTAX`、`ERR_VALIDATION`、`ERR_FINAL_VALIDATION`、`ERR_MANIFEST_PAIR_INCOMPLETE`、`ERR_INVALID_MANIFEST`、`ERR_MANIFEST_SHA_MISMATCH`
