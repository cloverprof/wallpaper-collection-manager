# 社区分类库与投稿

[使用指南](User-Guide.md) · [AI 分类教程](AI-Classification-Tutorial.md) · [AI 执行协议](AI-Classification.md) · [AI 理解架构与二次开发](AI-Developer-Guide.md) · [下载社区规则](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)

只想用现成分类，在“规则与数据 → 检查更新社区分类库…”查看版本。想贡献标签，请用“分享与贡献 → 导出社区分类贡献包…”。普通壁纸分享包、AI 输入文件、配置备份和社区贡献包用途各不相同。

当前仓库内嵌版本：`v2026.12.24.4`（`community/manifest.json`）：

| 作品（含 `topic-*` 泛题材） | 角色 | 景色主题 | 已归类工坊 ID |
| :---: | :---: | :---: | :---: |
| **178**（含 7 个 `topic-*`） | **978** | **21** | **1,638** |

## 1. 分类优先级与本机安全读写

本机数据目录遵循 `WallArchivist/Services/LocalDataPaths.cs`（默认安装版 `%LOCALAPPDATA%\WallArchivist`，便携版优先读取 `--profile`、环境变量 `WALLARCHIVIST_DATA_DIRECTORY` 或程序旁的 `WallArchivist.profile.txt`）：

| 优先级 | 文件 | 说明与更新影响 |
| --- | --- | --- |
| 手动标签 | `classification.manual.json` | 右键编辑的修正永远优先。想重新跟随自动匹配时选“恢复自动标签” |
| 个人规则 | `classification.rules.json` | 保存 AI 增量和个人分类。已有作品或角色的条目优先；仅有私人标签时仍可继承社区作品与角色 |
| 社区库 | `classification.community.json` | 未下载过时回退到随包的 `Assets/ClassificationRules.json`。整包更新只替换社区层，保留前两层 |

- 在客户端内合并 AI 补丁或重命名/合并分类时，若引用到仅存在于社区层的词条，程序会自动把词条快照进 `classification.rules.json`，防止未来社区调整词典导致校验失败。
- 本地把某社区分类合并到另一个分类后，重定向关系写入 `classification.community.meta.json`，后续热更不会让旧分类重新出现。
- 视觉分类 V2（`visual-style-index.json`，已移除“按情绪氛围”，保留视觉色调含多彩/未分类、明暗度、画面繁简、场面与画风含未分类兜底）与语义分类完全隔离，不进社区包。
- “按作品”视图默认把 7 个 `topic-*` 泛题材夹排在真实作品 IP 之后；可通过分类栏“在「按作品」中显示泛题材文件夹”（`ShowTopicWorksInWorkView`）切换显示，不影响社区规则和搜索。
- 脚本或 AI 助手如在本机读取这些文件，严禁触碰 Steam 工坊或 `Library` 原始壁纸文件，写盘必须先备份并采用临时文件原子替换。

## 2. 使用与投稿

### 检查更新

启动时程序会检查更新清单（按点分数字严格只升不降），发现新版后可点“一键更新”。在“规则与数据 → 检查更新社区分类库…”也可选择：

- **在线检查更新**：依次尝试 jsDelivr 与 GitHub，下载后按清单校验 SHA-256。
- **从本地文件加载**：选择 `community-classification.json` 或压缩的 `.gz`，不要选 `manifest.json`。离线包见 [GitHub Release](https://github.com/cloverprof/wallpaper-collection-manager/releases/latest)。
- **从剪贴板识别短码 / 社区包**：支持原始 JSON、短码 `WALLARCHIVIST-DELTA:v1:...` 和直链，导入前显示差异预览。
- **停用与重置**：取消勾选可停用社区层，回退时选“恢复为随包内置版本”。

### 导出贡献包

选“整个壁纸库”且存在可用历史时，默认勾选“包含已删除或退订的历史分类”。只想贡献本机现存壁纸可取消勾选；选“当前筛选结果”不纳入历史；排除 R-18 时也会跳过分级未知的历史条目。

1. 进入“规则与数据 → 分享与贡献 → 导出社区分类贡献包…”，选择范围与是否排除 R-18，昵称和说明可留空。
2. 点“下一步：脱敏体检”。导出会剥离私人标签、显示名、壁纸标题、本地路径和识别依据。**工坊 ID、作品、角色、景色、填写的昵称和说明仍可见**，公开前请自行检查。
3. 导出不会自动发送，请按需要选一种方式提交：

| 方式 | 操作 |
| --- | --- |
| 邮箱 | 发至 `wallarchivist@163.com`。不超过 200 条且不超过 80 KiB 可贴正文，更大请用 `.json` 附件 |
| Issue | 在 [投稿页面](https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml) 提交（公开可见） |
| PR | 将单个文件放进 `community/submissions/YYYY-MM-DD-昵称.json`，总库和清单由维护者脚本生成 |

如果你用多模态 AI Harness 整理一批未归类的 2025–2026 新角色/新作品后再投稿，请参考 [AI-Classification-Tutorial.md](AI-Classification-Tutorial.md)（若接 DeepSeek API，务必使用支持原生识图的 `deepseek-flash` / DeepSeek-V4.1-Flash，勿用纯文本 `deepseek-chat` 或 `deepseek-reasoner`）。

## 3. 维护者收稿与合库流程

邮件投稿默认匿名，重复收取同一封邮件不会重复计票；校验失败的邮件保持未读并暂停本次自动合库。收稿脚本内置安全限额（单封邮件 12 MB、附件与 GZip 解压 8 MB、MIME 分段 200、外部校验子进程超时 120 秒）。

```powershell
# 预演只读查看未读投稿（依赖本机忽略的 community/.mail-inbox.local.json 或环境变量）
python scripts/fetch-community-mail.py --dry-run

# 正式拉取未读投稿 + 自动合库 + 同步内置底包
python scripts/fetch-community-mail.py --build --sync-assets --version 2026.12.24.4
```

手动合库、生成短码与校验命令：

```powershell
# 校验全部投稿并生成 community-classification.json 与 manifest.json
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --build-community community --version 2026.12.24.4

# 把小增量压成评论区短码（WALLARCHIVIST-DELTA:v1:...）
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --encode-code community/submissions/2026-12-24-weekly.json --community community

# 校验总库完整性、SHA-256 与全量回归测试
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release
```

**同 ID 冲突处理顺序**：
1. `community/overrides.json`（若存在）优先级最高，不报冲突。
2. 具体作品 IP 优先于 `topic-*` 泛题材占位。
3. 真实 IP 间按多数投票决胜（同票取文件名字典序靠后者），并输出 `WARN_ITEM_CONFLICT` 供维护者复核。

## 4. 校验引擎与 CLI 契约（供 AI / 脚本使用）

### 4.1 容错输入格式
`CommunityClassification.SanitizeAndValidate` 自动去除 UTF-8 BOM、Markdown 代码围栏、注释和尾随逗号，兼容 4 类输入：
1. 标准社区贡献包：`wallarchivist-community-submission-v1`
2. 完整或增量分类规则 JSON：`{ "version": 1, "works": [...], "scenery": [...], "items": {...} }`
3. 壁纸分享包自动降级提取：`wallarchivist-share-pack-v1`（仅取客观标签字段，触发 `INFO_EXTRACTED_FROM_SHARE_PACK`）
4. 待分类输入拦截：检测到 `wallarchivist-ai-compact-v1` 时返回 `ERR_INPUT_NOT_RESULT`

### 4.2 脱敏与防污染规则
- 仅保留客观字段：`works`、`scenery` 与 `items` 中的 `workIds`、`characters`（剥离 `evidence`）、`sceneryIds`、`replaceTitleWorksAndCharacters`。
- 强制剥离 `customTags`、`vision`、`workEvidence` 与 `characters[].evidence`；空条目自动丢弃（`INFO_DROPPED_EMPTY_ITEMS`）。
- ID 必须匹配 `^[a-z0-9][a-z0-9_-]{0,79}$`；`items` 键必须是十进制工坊 ID（会自动去掉 `workshop:` 前缀）。
- 自动过滤泛词黑名单（`4k`、`live2d`、`wallpaper`、`壁纸`、`动态` 等）和单字符 ASCII 别名。
- 单字中文角色强制 `requiresWork: true`；2–3 位短英文角色别名自动补 `matchWholeWords: true`（`WARN_SHORT_CHAR_ALIAS_GUARDED`）；极短作品别名触发 `WARN_SHORT_WORK_ALIAS`。
- 传入 `--exclude-adult` 可过滤显式成人级 DLsite `rj*` 与露骨词条（`WARN_FILTERED_EXPLICIT_WORK`）。

### 4.3 单文件自检与清洗 CLI
```powershell
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --sanitize-submission <input.json> community/submissions/<YYYY-MM-DD-name>.json --baseline community/community-classification.json --contributor "<handle>" --note "<summary>"
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-submission community/submissions/<YYYY-MM-DD-name>.json --community community
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community
```

### 4.4 诊断码速查
- `[INFO]`：`INFO_DECODED_COMPACT_CODE`、`INFO_EXTRACTED_FROM_SHARE_PACK`、`INFO_FILTERED_POISON_ALIASES`、`INFO_STRIPPED_PRIVATE_FIELDS`、`INFO_DROPPED_EMPTY_ITEMS`、`INFO_PENDING_REBUILD`
- `[WARN]`：`WARN_SHORT_CHAR_ALIAS_GUARDED`、`WARN_SHORT_WORK_ALIAS`、`WARN_FILTERED_EXPLICIT_WORK`、`WARN_ITEM_CONFLICT`
- `[ERROR]`：`ERR_EMPTY_OR_INVALID_JSON`、`ERR_ROOT_NOT_OBJECT`、`ERR_INPUT_NOT_RESULT`、`ERR_MISSING_RULES`、`ERR_JSON_SYNTAX`、`ERR_VALIDATION`、`ERR_FINAL_VALIDATION`、`ERR_MANIFEST_PAIR_INCOMPLETE`、`ERR_INVALID_MANIFEST`、`ERR_MANIFEST_SHA_MISMATCH`
