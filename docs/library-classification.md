# 壁纸分类与检索规则

侧栏和主窗口共用分类目录与当前选择，点右上角窗口按钮即可切换。关闭窗口隐藏到托盘，右键托盘可打开、停靠或退出。侧栏自动收起后悬停屏幕右边缘唤回，全屏应用在前台时会自动收起并释放预览缓存。

[使用指南](User-Guide.md) · [AI 分类教程](AI-Classification-Tutorial.md) · [AI 执行协议](AI-Classification.md) · [社区分类库](Community-Classification.md) · [AI 理解架构与二次开发](AI-Developer-Guide.md)

## 1. 13 个动态分类维度与视觉分类 V2

分类栏的分组下拉框已改为**双栏无滚动条选单**（左栏“常规维度”，右栏“视觉维度”），同一条路径里每种维度只能出现一次，返回上级后会重新放开。进入作品后默认按该作品的角色分组；单子节点或完全重复的子目录会自动省略。

### 常规维度（9 项）
作品（`Work`）、角色（`Character`）、工坊作者（`Author`）、壁纸类型（`Type`）、景色主题（`Scenery`）、工坊原标签（`WorkshopTag`）、原有喜好（`Preference`）、标题关键词（`TitleKeyword`）、自定义标签（`Custom`）。

### 视觉维度 V2（4 项，离线计算）
视觉分类 V2 已**移除“按情绪氛围”（`Mood`）**（枚举值保留作历史反序列化兼容，但菜单、索引与搜索筛选均已下线），全部结果写入独立的 `visual-style-index.json`（`version: 2`，`analyzerVersion: 2`），不会污染个人规则或手动标签：

| 维度 | 分类数量与内容 |
| --- | --- |
| 视觉色调（`ColorTone`） | 12 项：蓝调、青蓝、红调、粉调、暖橙、金黄、绿调、紫调、黑白、素白，外加**多彩**（`multicolor`）和**未分类**（`unclassified`） |
| 明暗度（`Brightness`） | 3 项：暗色、中性、明亮 |
| 画面繁简（`Complexity`） | 3 项：简洁、适中、丰富 |
| 场面与画风（界面简写“画风”，`StyleScale`） | 14 类 + **未分类**兜底（大场面、人物特写、双人与群像、厚涂插画、二次元插画、科幻机甲、古风、奇幻、写实摄影、极简、像素风、暗黑、城市街景、自然风景、未分类） |

色调与画风都收紧了判定门槛：色域不足或没有明确主色的低对比图片不再硬塞进某一种颜色，会分别落入“多彩”或“未分类”；画风分类（`VisualVibeClassifier`）同时校验原始余弦、先验修正分、Top-1/Top-2 差值和概率下限，低于门槛一律留作“未分类”。

### 泛题材文件夹开关
随包内置社区分类库 `v2026.12.24.4` 包含 **178 部作品**（其中 **7 个** `topic-*` 泛题材文件夹，如“题材 · 风景”）、**978 个角色**、**21 类景色主题**与 **1,638 条已归类工坊 ID**。在“按作品”视图中，`topic-*` 文件夹会稳定排在真实作品 IP 之后。如果不希望它们出现在作品列表里，可在分类栏切换“在「按作品」中显示泛题材文件夹”（`classification.directory.json` 中的 `ShowTopicWorksInWorkView`，默认开启），关闭后不影响搜索、标签和其它维度。

## 2. 封面、卡片与多级排序

- **封面与轮换**：自动封面优先挑有缩略图的全年龄壁纸，其次轻度擦边、未分级、工作场所不宜 / R-18。手动封面按文件夹路径保存，右键可恢复自动封面；批量多选时只要选中了带自定义封面的文件夹，“更多”菜单会自动出现“恢复自动封面（N 个文件夹）”。封面轮换支持 6 种阵列方式（随机、按行波浪、按列波浪、对角线波浪、逐个依次、棋盘交错）和 5 档过渡时长（`0.3 秒（利落）` / `0.5 秒` / `0.8 秒` / `1.0 秒` / `1.5 秒（舒缓）`），在低占用模式或关闭动画时暂停。
- **卡片排布**：默认 `1:1` 完整封面与“题注”布局，另有“磨砂叠加”、“极净叠加”和“纯图”。其中“极净叠加”使用统一的纯白文字加 5 层 GPU 字形轮廓阴影（无遮罩底框、不切黑字）；“磨砂叠加”与“纯图”悬停栏跟随全局浅色/深色极性锁，使用 48px 缩略图裁剪出的轻薄磨砂底条配单层字形阴影。
- **右键管理分类**：作品、角色与景色夹支持直接右键“重命名此分类…”或“合并到其他分类…”，原子写回 `classification.rules.json` 并同步单张归类与目录封面。
- **11 维多级组合排序**：文件夹壁纸数、占用大小、字母/拼音、订阅时间、创建时间、修改时间、工坊订阅量、工坊收藏量、工坊好评评分、绿色奖杯（`project.json` 中的 `approved`）与随机排序。工坊时间与热度缓存在 `workshop.stats-cache.json`。
- **智能显示前缀与批量改名**：默认根层显示 `作品 · 角色 · 原名`，作品夹内显示 `角色 · 原名`，角色夹内隐藏前缀，内置五重防重复去重，也支持保存命名模板预设。
- **相似壁纸对比与工坊订阅**：在“规则与数据 → 相似壁纸对比”中可并排比较相似图（32×32 亮度/色度结构与多尺度裁切）并支持 `← / →` 翻组与一键退订；创意工坊浏览器和截图找图支持在线搜图、合集展开与 `Ctrl+V` 本地 OCR 找图。
- **壁纸分享包**：从“规则与数据 → 分享与贡献 → 导出壁纸分享包…”可打包工坊 ID 清单、生效规则与壁纸集给好友导入复刻。

## 3. 进阶检索语法

按 `Ctrl+F` 或 `Ctrl+K` 聚焦搜索框，回车提交为独立筛选标签并清空输入框。多词空格为 AND，引号 `"..."` 匹配短语，前缀 `-` 表示排除（如 `-r18`、`-video`），直接粘贴 Steam 工坊链接会自动提取 ID。

| 前缀（中 / 英） | 匹配内容 | 示例 |
| --- | --- | --- |
| `type:` / `类型:` | 壁纸类型（`video`/`scene`/`web`/`application`/`preset` 或中文） | `type:video`、`-type:web` |
| `rating:` / `age:` / `分级:` | 生效分级（`g`/`pg13`/`r18`/`unknown` 或中文） | `rating:g`、`-r18` |
| `work:` / `作品:` | 已匹配作品名、ID 或别名 | `work:原神` |
| `char:` / `character:` / `角色:` | 已匹配角色名、ID 或别名 | `char:芙宁娜` |
| `author:` / `creator:` / `作者:` | 工坊作者或项目作者 | `author:yuki` |
| `scenery:` / `景色:` | 景色标签 | `scenery:雨景` |
| `tone:` / `色调:` | 视觉色调（含 `multicolor` / `unclassified`） | `tone:蓝调`、`tone:多彩` |
| `brightness:` / `明暗:` | 明暗度（`dark`/`balanced`/`bright`） | `brightness:dark` |
| `complexity:` / `繁简:` | 画面繁简（`minimal`/`moderate`/`intricate`） | `complexity:minimal` |
| `style:` / `画风:` | 场面与画风（含 `unclassified`） | `style:二次元插画` |
| `tag:` / `标签:` | 工坊标签、自定义标签或分类标签 | `tag:赛博朋克` |
| `group:` / `分组:` | 手动分组或原有喜好 | `group:夜用` |
| `id:` / `wid:` / `工坊:` | 工坊 ID | `id:2812345678` |
| `is:` / `has:` / `状态:` | `fav`/`unclassified`/`missing-char`/`manual`/`approved`/`r18`/`g` | `is:unclassified`、`is:fav` |
| `size:` / `大小:` | 磁盘占用比较（`>`、`>=`、`<`、`<=`，单位 `b/k/m/g`） | `size:>200m` |

“只看全年龄风景”可在筛选菜单下方切换，也可在菜单里绑定前台快捷键。

## 4. 手动修正、批量操作与 20 步撤销

右键壁纸选“编辑标签…”可增删作品、角色、景色和自定义标签，修改保存到 `classification.manual.json`，优先级高于个人规则与社区分类库。点“恢复自动标签”并保存可撤回手动修正。

开启多选后会显示 `7 + 更多` 单行自适应批量栏，同时支持单张壁纸和文件夹（自动展开文件夹内符合当前筛选的壁纸）。标签增删、分组增删、R-18 切换、暂时隐藏、文件夹封面设置/恢复（含批量）以及隐藏/恢复分类文件夹都接入了 **20 步撤销栈**（`LibraryUndoManager`），可按 `Ctrl+Z` 或点分类状态提示条右侧的“撤销”按钮回退。

## 5. 本机数据目录、备份与退订历史

本机配置目录按 `LocalDataPaths.cs` 顺序解析：启动参数 `--profile` > 环境变量 `WALLARCHIVIST_DATA_DIRECTORY` > 程序旁的 `WallArchivist.profile.txt`（便携版）> 默认安装版 `%LOCALAPPDATA%\WallArchivist`。

- 全部核心 JSON 采用临时文件原子替换（`ClassificationStore.WriteAtomic`），并保留 `.previous` 快照。
- 个人数据保险箱（`PersonalDataVaultService`）提供三层防护：`AutoBackup\` 本地滚动自动备份（`latest` + 7 天日快照）、单文件 `.wallarchivist-backup.zip`（含 **37 项**个人文件及主题预设底图，逐文件 SHA-256 校验，上限 80 MB，支持智能合并与覆盖）、以及可选云盘同步目录镜像。不打包缓存和 DPAPI 凭据。
- 删除或退订壁纸后，个人规则的 `items` 与 `classification.history.json` 会按十进制工坊 ID 保留分类，重新订阅同一 ID 后会自动补回。

## 6. 补全工坊作者与冷启动缓存

在“规则与数据 → 从 Steam 补全工坊作者”里可按全库或当前筛选批量读取公开作者信息，结果缓存在 `classification.workshop.json`（代理不通时可切直连）。冷启动扫描缓存为 `workshop.scan-cache.json`，GIF 预览采用单帧 WIC 后台解码；常规模式缩略图缓存上限 128 张，低占用模式降至 36 张。

## 7. 接入 AI 补标签或本地多模态 AI Harness

1. 进入“规则与数据 → AI 分类与规则 → 导出 AI 分类数据…”，选紧凑 JSON、网页聊天分批包或完整 JSON；识别 2025–2026 新角色/新作品时勾选“另存 20 格预览拼图和看图提示词”。
2. 参考 [AI-Classification-Tutorial.md](AI-Classification-Tutorial.md) 操作，把 [AI-Classification.md](AI-Classification.md) 交给助手。如果接入 DeepSeek API 看图，请使用支持原生识图的 `deepseek-flash`（DeepSeek-V4.1-Flash），不要配成旧纯文本 `deepseek-chat` 或 `deepseek-reasoner`。
3. 合并前都会在弹窗展示本库差异预览，且直接拦截 AI 输入文件。完整可导入的 `version: 1` 补丁示例如下（工坊 ID `123456789` 仅为演示）：

```json
{
  "version": 1,
  "works": [
    {
      "id": "example-work",
      "name": "示例作品",
      "aliases": ["Example Work", "サンプル作品"],
      "characters": [
        {
          "id": "example-character",
          "name": "示例角色",
          "aliases": ["Example Character"],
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
      "workIds": ["example-work"],
      "characters": [{ "workId": "example-work", "characterId": "example-character" }],
      "sceneryIds": ["rain"],
      "customTags": ["低亮度", "适合办公"]
    }
  }
}
```

规则 ID 使用小写字母、数字、连字符或下划线，同一作品内角色 ID 唯一。图像分析工具可在单张 `items` 中写 `vision`（`source` 与可选 `clue`），分类依据里会展示来源。

## 8. 构建和检查

使用 `.NET 10 SDK` 在仓库根目录执行：

```powershell
dotnet build WallArchivist/WallArchivist.csproj -c Release -r win-x64 -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -p:SelfContained=true
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community
dotnet run --project tests/WallArchivist.ClassificationChecks -c Release
```

想让本地 AI Harness 看懂整体架构并帮忙修 bug 或加功能，请直接阅读 [AI-Developer-Guide.md](AI-Developer-Guide.md)。试用独立配置目录时，可先设 `WALLARCHIVIST_DATA_DIRECTORY` 或传入 `--profile "<目录>"`。
