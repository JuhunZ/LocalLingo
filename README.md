# LocalLingo · 本地离线翻译

常驻后台的 Windows 翻译工具：按 `Alt+Q` 唤出，粘贴即译，也可截图取字或划词取词。翻译完全在本机完成，模型用你自己的 GGUF 文件，断网可用。

界面是深色无边框浮窗：顶部一排图标（置顶 / 引擎 / 历史 / 设置），中间输入区，单行语言条，下方译文卡片。关闭窗口只是收进托盘，程序继续在后台等热键。

**当前版本 1.6.0** · Windows 10 / 11 x64 · .NET 10 · 纯离线

## 功能

**翻译**

- **流式输出**：边生成边显示，不等整段结束
- **翻译领域**：设置里可以增删领域，每个领域一段自定义提示词（技术文档 / 学术论文 / 合同 / 小说 / 口语…内置 8 套模板，可改可删，另有不带指令的「通用」）。顶栏的领域按钮一点就切，扩展里也能选；切换只换系统提示里的那段指令，模型不重载、速度不受影响
- **术语库**：按领域归属的术语对照表，可浏览、手动增删改，或上传 CSV / TSV / TXT / JSON 术语表（也认 Excel 另存的 GBK CSV），可导出 CSV。翻译时优先使用术语库的预设译法：整句就是术语条目直接返回预设译文、不启动模型；句中出现术语则把「原文 ⇒ 译文」写进系统提示要求模型照用。顶栏「术语」胶囊显示当前领域启用的术语条数，一点可逐个启停或打开管理窗口
- **多译文候选**：一次生成里让模型给出 2–4 条措辞不同的译文（设置里可选，默认 3 条），译文卡片下方出现 `1 / 2 / 3` 切换，`Ctrl+数字` 也能切；模型只给出一条时不会出现切换行
- **性能指标**：译文标题行显示首字延迟与生成速度（如「首字 47 ms · 78 tok/s」），悬停可看 token 数与总耗时
- **语言对**：15 种语言 + 自动识别，一键交换；识别结果与目标语言相同时自动反向翻译
- **不闪空白**：翻下一段时旧译文留在原位（标题改为「上一次的译文」并降低透明度），新结果第一个 token 到达才替换
- **朗读 / 复制**：系统 SAPI 离线朗读原文或译文，一键复制

**取词**

- **截图翻译**：默认 `Alt+W`，拖框选中屏幕任意区域，PaddleOCR 本地识别后直接填进输入框开始翻译，单张 0.14–0.26 秒
- **划词翻译**：默认 `Alt+1`，在任意程序里选中文字按下即可取词，剪贴板原有文本自动还原
- **粘贴即译**：`Ctrl+V`、右键粘贴或拖入文本后立刻翻译；手动打字不自动翻，回车才触发

**交互**

- **全局热键**：呼出 / 截图 / 划词三组各自独立，可在设置里改成任意 `Ctrl/Alt/Shift/Win + 键`，注册失败会在状态栏指明是哪一组
- **托盘常驻**：左键呼出主界面；右键菜单有「打开主界面 / 翻译历史 / 设置 / 开机自启 / 退出」。窗口关掉只是隐藏，第一次收起时弹一条气泡提示
- **历史记录**：本地全量保存（不设条数上限），每条可复制译文或单独删除，也能一键清空。面板是非模态小窗，贴在主窗口旁边不挡翻译区，开着历史照样能输入和翻译，双击条目即重新翻译
- **引擎菜单**：点顶栏「译」图标可换模型、重新加载模型、打开历史、以管理员身份重启、退出
- **其他**：默认不置顶（图钉随时切置顶）；失焦自动隐藏默认开启——点到别的窗口、切到其他软件时会连同历史窗口一起收起，可在设置里关闭；翻译完自动复制、开机自启（`--silent` 后台启动）为可选项

**引擎**

- **本地 GGUF 推理**：内置 llama.cpp（LLamaSharp 0.30），直接加载 `.gguf`，不需要 Python / Ollama
- **GPU 加速**：按 CUDA 13 → Vulkan → CPU 的顺序自动挑第一个可用的后端，无需手动选择
- **接口模式**：也支持 OpenAI 兼容接口（llama-server / LM Studio / Ollama / vLLM），跑大模型更省事

**接口**

- **浏览器扩展后端**：常驻监听 `127.0.0.1:5180`，配套 Chrome 扩展做整页翻译；批量接口一次请求翻 8 段，编号对不上自动降级逐段（见[浏览器接口](#浏览器接口chrome-扩展)）
- **只绑回环 + 令牌**：局域网访问不到，普通网页也拿不到数据；令牌首次启动自动生成，可在设置里复制 / 轮换

## 环境

- **发布包**：自包含（self-contained），解压双击 `LocalLingo.exe` 即可运行，目标机不需要装 .NET、Python 或 CUDA Toolkit
- **自行编译**：需要 .NET 10 SDK
- Windows 10 / 11 x64，CPU 需支持 AVX2（PaddleOCR 推理库的要求）

## 编译 / 发布

```bash
# 编译
dotnet build -c Release
# 产物：bin/x64/Release/net10.0-windows/win-x64/LocalLingo.exe

# 发布（自包含，同时生成分发包 zip）
dotnet publish LocalLingo.csproj -c Release -p:Platform=x64 -p:MakePublishZip=true
# 发布目录：bin/x64/Release/net10.0-windows/win-x64/publish/
# 分发包：  bin/x64/Release/net10.0-windows/win-x64/LocalLingo-1.6.0-win-x64.zip
```

发布目录本身就是能直接跑的分发包，整目录拷走即可。`MakePublishZip` 默认 false（压缩约 46 秒），要 zip 就显式传 `-p:MakePublishZip=true`。

发布必须整目录分发。**不能开 `PublishSingleFile`**：LLamaSharp 与 PaddleOCRSharp 都按相对路径加载原生库（`runtimes\win-x64\native\avx2\llama.dll`、`ocr\paddle_inference.dll`），单文件发布会把这些目录拍平进 exe，运行时直接报 native library 加载失败。csproj 里的 `GuardAgainstSingleFile` 会在发布前拦下这个配置。

发布还要指定**项目**（`LocalLingo.csproj`），不要在仓库根目录直接 `dotnet publish`——那里会挑到 `LocalLingo.slnx` 走解决方案级发布，这种情况下 `PublishSelfContained` 不生效，`Microsoft.AspNetCore.App` 整个框架在打包时被跳过，而且不报错：程序能启动、端口不监听、`error.log` 里一片空白。csproj 的 `GuardAgainstMissingAspNetCoreRuntime` 会在发布结束时检查 `Microsoft.AspNetCore.Server.Kestrel.Core.dll`，缺了就直接失败。

> 仓库里不含二进制运行时：`native/cuda13/*.dll`（cublas）和 `native/vcredist/x64/*.dll`（VC143 运行时）都在 `.gitignore` 里。新克隆的代码可以直接编译运行（缺 cublas 会自动退到 Vulkan，VC 运行时缺省用系统自带的），但要产出和正式包一致的目录，需要按下面两节自己补齐。

## 准备模型

程序不自带模型，任何 **llama.cpp 能加载的 GGUF 翻译模型** 都可以：

| 模型 | 体积 | 说明 |
| --- | --- | --- |
| 腾讯混元 MT 系列（Hy-MT2 / Hunyuan-MT） | 1.8B Q8 ≈ 1.8 GB；7B Q4_K_M ≈ 4.5 GB | 中英互译质量最好，本项目实测使用 1.8B Q8 |
| Qwen2.5-7B / 3B / 0.5B-Instruct | 0.4 – 4.5 GB | 通用模型，指令跟随好，小尺寸可当兜底 |
| Gemma / Llama 系列 | 视量化而定 | 也能用，指令理解弱一些，容易出现多余解释 |

下载途径：ModelScope、HuggingFace、LM Studio 的模型库。文件放任意目录，设置里「浏览」选中即可——程序只读 GGUF 头部拿模型名与层数，不会移动或改写文件。

## 使用

1. 启动程序：双击 `LocalLingo.exe`（首次会直接显示窗口），之后常驻托盘；按 `Alt+Q` 或点托盘图标唤出；
2. 点右上角**齿轮** →「本地模型」选择 `.gguf` → 保存（没选模型时状态栏会提示）；
3. 粘贴一段文字（立即翻译），或手动输入后按回车；
4. 译文出现在下方卡片，`Esc` 收起窗口。

| 按键 | 作用 |
| --- | --- |
| `Alt+Q` | 呼出 / 收起主窗口 |
| `Alt+W` | 截图翻译 |
| `Alt+1` | 划词翻译 |
| `Enter` | 翻译 |
| `Shift+Enter` | 换行 |
| `Esc` | 收起窗口 / 取消截图选区 |
| `Ctrl+1`…`4` | 在译文的第 1–4 条候选之间切换 |
| `Ctrl+A` / `C` / `X` | 全选 / 复制 / 剪切（走纯 Win32 剪贴板，见常见问题） |

**多候选**：设置里「译文候选」选 2–4 条后，提示词会要求模型在一次回答里给编号列表（`1. … 2. … 3. …`），程序按编号拆成多条。切到哪条，复制 / 朗读 / 交换语言都用哪条。选「1 条」就是原来的单结果，耗时也回到原样。每个编号项都要求是**整篇原文从头到尾的完整译文**、保留原有段落和换行——任务列表本身用 `- ` 而不是数字编号，免得和译文编号同形，模型把长文本按段落切给各个编号。

> 多候选提示词沿用混元 MT 官方「原文在前、任务列表在后」的个性化模板结构。专用翻译模型偶尔会把长指令本身当正文改写（输出类似「Translate it into English in a way that...」的提示词句子），遇到这种输出会自动改用单条提示词重译一次兜底，并把现场记到 `prompt-leak.log`。

> 还有一种长文本特有的跑偏：模型把「3 条候选」理解成「3 段」，按原文的 `FEATURES` / `REQUIREMENTS` 之类结构把译文切开分别编号。程序用二元组重合度、原文长度比加专有名词覆盖率识别这种「分段冒充候选」，先把碎片合并成一条完整译文，再用单条提示词逐条补译其余候选（温度逐条抬高，再次采样的措辞才有差异）——候选条数照常生效，每条都是全文完整译文；代价是长文本要按条数多跑几次推理（实测 TexSnippets 那段 3 条约 36 s，单条约 12 s），现场记到 `candidate-split.log`。真候选之间共享大量术语与句式，不会被合并

**翻译领域**：设置 →「翻译领域」里列出所有领域，选中的那个就是当前领域，它的名称和提示词在下面直接改，随时可「新增」或「删除」（至少留一个）。提示词追加在系统提示之后，写清「原文是什么材料、术语和语气怎么处理」，模型就按这个口径翻；`{source}` / `{target}` 会被替换成源语言和目标语言。出厂共 9 个（通用 + 技术文档、学术论文、商务法律、文学小说、游戏本地化、口语对话、新闻媒体、营销文案），除「通用」外都只是一段可改的提示词，删掉也不影响其它功能。

切换有两个入口，效果一样：翻译弹窗顶栏「译」右边那颗领域按钮（点开是领域列表，顺带有「管理翻译领域…」）；浏览器扩展弹窗的「翻译领域」下拉（默认「跟随全局」，也可以给某个页面单独指定）。切换后当前内容会立刻用新领域重译，译文标题会标出领域名。领域只改系统提示词，不重载模型，也不影响首字延迟。

**术语库**：每个术语库归属一个领域，里面是一张「原文 → 译文（备注可选）」对照表。翻译时只用**当前领域**下**已启用**的库——切领域时生效的术语库跟着换，互不串味。术语库不写进 `settings.json`，单独存在 `%AppData%\LocalLingo\glossaries.json`，管理窗口里的每次改动即时落盘。

- **打开方式**：顶栏的「术语」胶囊（显示当前领域已启用的术语条数，点开列出当前领域的库，点一下即启停并重译，最下面「管理术语库…」）；设置 → 术语库 →「管理术语库…」；托盘右键菜单「术语库」。管理窗口是非模态的，开着也能继续翻译
- **界面**：左边是术语库列表（领域 · 条数 · 是否停用），左上「＋ 新建术语库」、左下删除；右边改名称、归属领域（点选领域胶囊）、启用状态，表格里直接双击单元格改「原文术语 / 译文术语 / 备注」，支持搜索、增删行、导入、导出 CSV
- **上传（导入）**：认这几种格式，按扩展名和内容自动判断——CSV / TSV / TXT 每行一条，支持「原文,译文,备注」、制表符分列、`原文 = 译文`、`原文 → 译文`、`原文 -> 译文`、两列以上空白分隔；带表头（原文/术语/source/term … 译文/target/translation …）自动跳过，`#` 开头是注释；JSON 支持 `[{"source":"…","target":"…","note":"…"}]`、`[["原文","译文"]]`、`{"原文":"译文"}`。编码看 BOM，无 BOM 先试 UTF-8 再按 GBK 读（Excel 另存的中文 CSV 直接能导）。同一库内「原文」重复时更新已有条目的译文 / 备注，不算新增
- **翻译时怎么优先**：
  1. **整句命中**：整段原文（忽略大小写和多余空白）恰好等于某条术语的原文或译文时，直接返回预设译法，不排队、不启动模型；译文标题带「· 术语库」，右上角显示「术语库预设」。中英互译两个方向共用同一份库
  2. **句中命中**：原文包含术语（英文 / 数字开头结尾的术语按词边界匹配，`API` 不会命中 `rapid`），命中的术语按「原文里出现的那一侧 → 另一侧」注入系统提示的术语段落（`Terminology (mandatory…)`，单次最多 32 条、长词优先），模型被要求严格照用；译文标题带「· 术语×N」，悬停可看具体命中，状态栏会提示
  3. 批量（网页）翻译同样先挑出整句命中的段落直接回预设，其余合并翻译时的提示词也带术语段落；扩展和本地 HTTP 接口不需要改，`/v1/translate` 和 `/v1/translate/batch` 响应里多一个 `glossaryHits` 字段（命中条数，0 表示没用到术语库）
- **开关**：设置 → 术语库卡片的「翻译时启用术语库」是总开关；每个术语库还有自己的启用状态。两者都打开才会生效。领域被删掉的术语库在管理窗口会标「原领域已删除」，重新点一个领域即可
- **出厂示例**：技术文档、学术论文、商务法律、游戏本地化各带一个可删可改的示例术语库（只在 `glossaries.json` 还不存在时种一次），其余领域初始为空

**截图翻译**：按 `Alt+W` → 屏幕变暗 → 拖框选中要翻译的文字 → 松开鼠标。识别结果自动填进输入框并开始翻译。右键或 `Esc` 取消；选区小于 8×8 像素视为取消。

**划词翻译**：在浏览器 / Word / PDF 阅读器 / IDE 里选中文字，按 `Alt+1`，内容会自动填进主窗口翻译。

实现方式是模拟一次 `Ctrl+C` 再读剪贴板——这是各类划词工具的通用做法，覆盖面比 UI Automation 广得多。因此有几个前提：

- 目标程序必须支持复制（绝大多数都支持）
- 按下时会短暂接管剪贴板，读完立刻还原原来的**文本**；原本是图片 / 文件的会被清掉
- 取词通常 0.2–0.5 秒（其中前 300 ms 在等你松开 `Alt`）
- 全局热键会在目标程序之前拿到按键，若某个软件正好用 `Alt+1`，把划词热键换掉

**设置项**：引擎（内置 GGUF / 接口）、模型路径、GPU 层数、上下文长度、线程数、最大输出 token、温度、译文候选条数、翻译领域（列表 / 名称 / 提示词）、术语库（总开关 / 管理入口）、接口地址 / 模型名 / API Key、三组快捷键、四项开关（置顶、失焦隐藏、自动复制、截图识别优先速度，其中失焦隐藏默认开）、开机自启。

## 浏览器接口（Chrome 扩展）

程序内置一个只监听回环地址的 HTTP 接口，给浏览器扩展做整页翻译。扩展是瘦客户端——不带模型、不带引擎，只负责切段落、调接口、把译文贴回 DOM。

设置 → **浏览器接口**：开关、端口（默认 5180）、访问令牌（复制 / 轮换）。关闭后扩展会一直连不上。

### 端点

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/v1/health` | 应用名、版本、引擎、模型文件名、GPU 后端、模型是否已加载、端口，全局的 `source` / `target`（扩展的「跟随全局」靠这两项），以及当前领域 `domain` 和可选领域列表 `domains: [{id,name}]` |
| POST | `/v1/translate` | 单段同步翻译，给划词气泡用 |
| POST | `/v1/translate/batch` | 批量（一次最多 32 段、总字符 ≤12000），网页翻译走它 |

```bash
TOKEN=设置里复制的那串

curl -s http://127.0.0.1:5180/v1/health -H "X-LocalLingo-Token: $TOKEN"

curl -s -X POST http://127.0.0.1:5180/v1/translate \
  -H "content-type: application/json" -H "X-LocalLingo-Token: $TOKEN" \
  -d '{"text":"Please review the attached invoice before Friday.","target":"zh","domain":"legal"}'

curl -s -X POST http://127.0.0.1:5180/v1/translate/batch \
  -H "content-type: application/json" -H "X-LocalLingo-Token: $TOKEN" \
  -d '{"segments":["First paragraph.","Second paragraph."],"target":"zh"}'
```

```json
// 批量响应：translations 与请求 segments 一一对应，空串原样留在原位
{ "translations": ["...","..."], "source": "en", "target": "zh",
  "stats": { "firstTokenMs": 217, "tokens": 104, "totalMs": 3032, "tokensPerSecond": 36.9 },
  "degraded": false, "glossaryHits": 2 }
```

`glossaryHits` 是术语库命中数（整句预设命中记 1；句中术语按注入条数算；0 表示没用到术语库）。接口和主窗口共用同一套 `TranslationService`，所以按请求的 `domain` 自动套用该领域下已启用的术语库。

字段缺省：`source` 不填按 `auto`，`target` 不填按设置里的目标语言，`domain` 不填（或传了不存在的 id）按设置里的当前领域——扩展「跟随全局」就是把 health 里的 `domain` 原样带回来。领域只影响系统提示词，接口行为和以前完全一致。候选数固定按 1 条生成——页面上只显示一条，多生成两条纯属白烧 token。

### 几个设计点

- **批量合并**：一次 prompt 里按 `[1] [2] …` 编号塞多段，模型逐段对齐输出，程序用编号把译文对回原段落。省掉 N-1 次 prefill，也避免把每段的首字延迟叠加 N 遍。实测 6 段约 3 s（RTX 4060 + Hy-MT2-7B-Q4_K_M，首字 217 ms）
- **`degraded: true`**：编号数量或顺序对不上时整批退回逐段翻译，宁可慢也不把错位的译文贴到错的段落上；现场（模型原始输出）记在 `batch.log`
- **语言判定按批算**：按字符数加权取多数，而不是把段落拼起来判——一篇英文文章里夹一句中文引用，拼起来判会把整批翻成反方向
- **取消就是断连接**：扩展 abort 请求 / 关掉标签页会触发 `RequestAborted`，直接中断推理；没有额外的取消接口
- **限流与边界**：请求体 ≤1 MB，单段 ≤8000 字符，单批 ≤32 段；超了返回 400/413

### 为什么用 Kestrel 而不是 HttpListener

`HttpListener` 走 http.sys，非管理员必须先 `netsh http add urlacl` 预留，否则开机自启（普通权限）一启动就 `Access denied`。Kestrel 是纯 socket 绑定，不需要 ACL 也不需要提权；代价是自包含发布多带一份 ASP.NET Core 运行时，约 12 MB。

### 安装（开发者模式）

扩展就在仓库的 `extension/` 目录，不打包、不上商店：

1. Chrome 打开 `chrome://extensions`，右上角开「开发者模式」；
2. 「加载已解压的扩展程序」→ 选仓库里的 `extension` 目录；
3. 点扩展图标，把 LocalLingo 设置 → 浏览器接口里的**令牌**粘进去（首次装完会自动打开这一页）；
4. 任意网页按 `Alt+T`，或点弹窗里的「翻译此页」。

**它能做什么**

- **段落级双语对照**：按「最近的非 inline 祖先」切段（`<p>Hello <a>world</a> again</p>` 算一段，不会被链接切断），译文接在原文后面
- **样式保真**：不套容器、不重排原文，只给每个文本节点加一个行内 `<font>` 包裹，译文用 `<font>` 而不是 `<span>`——现代 CSS 框架几乎不会命中 `font` 标签，站点样式不会被我们的选择器顶掉。除 `display` / `white-space` / `text-indent` 外不加 `!important`
- **按容器类型决定插哪**：flex / grid 容器里的译文插到容器**后面**（否则会变成新的 flex item，把一行挤成两列）；`td` / `li` 里插在最后一个原文节点之后（不会多出一个单元格或列表项）
- **横排控件行用「原地包裹」**：`flex-direction: row` 容器里的短文字（标题里的仓库名、`Built by`、统计标签）会被包进一个行内 `<font>`，原文和译文**共用一个盒子**——条目数不变，`flex-wrap` 的行不会被多挤出一个 item、把头像顶到下一行
- **浮动 / 绝对定位的盒子也按行内处理**：`float` 会把 `inline-block` 块化成 `block`，这类盒子的宽度由内容决定，塞块级译文会把内容挤成两行（`★ 25 stars today` 那种），所以它们走和行内一样的插入方式
- **「文字 + 头像串」按占位符拆开裹住**：`Built by` + 一串头像这种标签，模型会用省略号占位（`由……构建`），程序按省略号把译文劈成前后两半，分别插到头像**外层**的前后，得到 `由 ●●●● 构建`；模型没给占位符、或锚点里没头像可裹时整段跳过，不输出 `由...构建` 这种残句
- **行内标签原样还原**：段落里的 `<a>` / `<code>` / `<strong>` 等行内元素在发给模型时换成 `<a1>…</a1>` 这种标签形状的占位符（a=链接、c=代码、e=加粗），译文回来按占位符还原成**真实元素**（克隆原标签，保留 `href`、`class`、样式）。代码字面量始终用原文回填——模型翻了也覆盖掉。占位符缺失、乱序、嵌套交叉、被改写成 `[a1]` 却对不上时整段退回纯文本，绝不把错位的 HTML 拼进页面
  - 为什么用标签形状而不是 `⟦1⟧`：拿 `Hy-MT2-1.8B` 逐种试过，标签形状下模型会把标签内文字照常翻译、标签原样带回；数学括号那套会被当成「不要动」的占位符，链接文字就留在英文里了
  - **别在 prompt 里加占位符说明**：混元 MT 只认「指令 + 空行 + 原文」，写在原文前的任何说明都会被当成正文翻译出来，直接漏进译文第一段
- **链接不会丢**：文字整个落在链接里（`📖 Readme` 这种图标 + 标题、整段就是一个链接的提交信息）时，译文插进链接**内部**并保持行内，图标和译文同一行、译文天然可点；句中链接走上面的占位符还原，占位符对不上时退回「按原文链接文字在译文里定位后包回 `<a>`」
- **跟随全局**：目标语言和翻译领域选「跟随全局」时，扩展通过 `/v1/health` 读应用里设的值（缓存 10 秒），改应用设置不用改扩展
- **悬浮球**：可选开关，27px 小球，球面就是应用图标。**无论拖到哪，松手都会吸到最近的左/右边缘**（沉浸式翻译那种姿势），垂直位置保留，整颗球始终留在视口里、不半隐（贴边留 2px，右下角那枚勾选角标才不会被边缘切掉）；滚动条那 15px 用 `clientWidth` 扣掉，不然贴右边会被整个压在滚动条底下。图标外面垫了一圈 40px 的**页面背景色圆盘**（按 `body` → `html` 取色，深浅色主题自动跟着变），圆盘会探出边缘几个像素、和页面底色连成一片，图标就像嵌在边缘而不是糊在正文上。贴左边时左下角那颗深灰小圆钮（白色叉）会翻到球右侧——它和图标之间有一道缝，所以 `pointer-events` 常开，否则鼠标滑过去 hover 会断、再也点不到。点球切换译文/原文；翻译中外圈转一道弧，译好后托盘亮一圈绿光、右下角挂勾选角标。图标以 data URI 内嵌，不走 `chrome-extension://`——页面自己的 CSP 会把扩展 URL 的图拦掉
- **翻译缓存**：可选开关（默认开）。键名是 `hash(领域|目标语言|原文)`，FNV-1a 存 `chrome.storage.local`，内存里是 Map，命中是 O(1)；写盘防抖 3 秒、上限 4000 条，超了砍掉最旧的一半。实测同一页面二次翻译 6.4s → 0.5s
- **视口优先**：`IntersectionObserver` 先翻首屏，滚到哪翻到哪，不会一次把整页几百段全塞进队列
- **去重 + 缓存**：同页重复文案只发一次请求；译文按 `hash(领域|目标语言|原文)` 存在 `chrome.storage.local`，二次打开同一页几乎零请求
- **动态页**：`MutationObserver` 防抖 600 ms，只处理新增节点（SPA 可用）
- **划词**：选中文字 → 右键「用 LocalLingo 翻译选中文本」→ 页内气泡，`Esc` 关闭
- **两种呈现**：双语对照（默认）、只看译文（隐藏原文）；单击某条译文可单独折叠它上面的原文；「译文左侧加绿杠」是可选开关，默认关（加杠会改缩进）。藏原文时，段落里的行内 `<code>` / `<kbd>` 也会被一起包进 `.lling-src` 藏掉——它们的文字不在取词范围里，不额外包裹的话「只看译文」会在译文上方留一行裸代码（满是 `<code>` 的功能列表最明显）
- **还原**：弹窗「还原原文」或再按一次 `Alt+T`，DOM 不留痕迹（包装层、`data-lling-state`、样式类全部清掉）
- **进度**：扩展图标徽标显示已完成段数

**它的边界**

- 只翻主文档，iframe 里的内容不动（`all_frames: false`）
- `pre` / `button` / 输入框不翻——译文塞进按钮会把控件撑变形；行内 `<code>` 会跟着段落一起发出去，但内容用原文回填，不会被翻掉
- 行内短标签（标题里的仓库名、`33.9k stars`）和「整段就是一个链接」的段落不走占位符，仍按纯文本插——在横排 flex 行里复制一份 `<a>` 会把行撑开
- 已经是目标语言的段落跳过（按字符集做启发式判断），中英混排文章里中文段落保持原样
- 被 CSS 定死高度的容器（如 `height: 40px; overflow: hidden`）里加译文仍可能被裁，这是原文容器自己的约束

### 扩展侧要点

- `host_permissions` 写 `http://127.0.0.1:5180/*`；**fetch 放在 service worker 里**，它有 host_permissions 豁免，不做 CORS 检查；放在 content script 里会被当作页面 Origin，要走预检
- 换端口要同步改扩展的 host_permissions（或改用 `optional_host_permissions` 运行时申请）
- 已装扩展但程序没开：`/v1/health` 连不上是连接被拒，令牌错是 401——两者足够区分「没启动」和「令牌不对」
- 普通网页的 Origin 不回 CORS 头，配合令牌，页面上随便一段 JS 白嫖不了本机模型

## 性能

### OCR 速度与精度

默认走 **PP-OCRv6 tiny**（检测 1.9 MB + 识别 4.4 MB）。取消勾选「截图识别优先速度」会切到 **small**（9.6 MB + 21 MB，小字、生僻字更准，慢约 3 倍）。

同一台机器（CPU 推理，3 轮平均）实测：

| 截图尺寸 | small + 960（旧默认） | tiny + 736（当前默认） |
| --- | --- | --- |
| 1280×720 / 12 行 | 473 ms | **141 ms** |
| 2560×1440 / 20 行 | 840 ms | **259 ms** |

差别只在个位数的字符识别量。调过的参数：`max_side_len` 960→736（快 15%）、`rec_batch_num` 6→16（多行一次喂一批）、线程数按核心数取（上限 16，再多也无收益，Paddle 内部已并行）。

送图格式也验证过：PNG 编码慢（30 ms）但解码快，端到端反而最快（234 ms vs JPEG 295 ms / BMP 298 ms），所以保持 PNG。

首次识别要加载 PaddleOCR 的推理库和模型（约 3 秒，dll 首次进内存的固定成本），之后常驻，单张 0.14–0.26 秒。截图选区那几秒程序已在后台预热，实际等待通常更短。

### GPU 后端

随包带两套 GPU 后端，运行时按 **CUDA 13 → Vulkan → CPU** 的顺序挑第一个能用的（代码里也认 CUDA 12 / ROCm 目录，只是不分发对应的库）：

| 后端 | 体积 | 依赖 | 说明 |
| --- | --- | --- | --- |
| CUDA 13 | ggml-cuda 135 MB + cublas 485 MB（43 MB + 441 MB） | `cublas64_13.dll` / `cublasLt64_13.dll`，驱动 580+ | N 卡首选，prefill 走 cuBLAS，首字最快 |
| Vulkan | 55 MB | 显卡驱动自带的 `vulkan-1.dll` | 免装 CUDA，多数显卡能跑 |
| CPU | 6 MB | 无 | 默认 avx2，avx / noavx 兜底 |

设置里把「GPU 层数」填成大于 0 的值（设置窗口会读出模型实际层数，填 99 也行）就会启用 GPU，重载模型后生效。

实测同一台机器、同一模型（Hy-MT2-1.8B-Q8_0，32 层全 offload，RTX 4060 8 GB）：

| 后端 | 短句首字 | 短句解码 | 长文（约 350 token）首字 | 长文解码 | 短句端到端 |
| --- | --- | --- | --- | --- | --- |
| CUDA 13 | 47 ms | 78–81 tok/s | 76–85 ms | 75–85 tok/s | 0.62 s |
| Vulkan | 304–320 ms | 70–72 tok/s | 400–550 ms | 67–69 tok/s | 0.96 s |
| CPU（AVX2，8 线程） | ≈ 1.5 s | ≈ 4 tok/s | — | — | — |

结论：**decode 两边差不多**（1.8B Q8 已经贴着显存带宽墙，约 7 GB/s 的量级谁都跑不动更快），**差距全在 prefill**——CUDA 的首字延迟是 Vulkan 的 1/5，翻长段落时尤其明显。7B 模型上 CUDA 的优势会更大（Vulkan 的 7B prefill 更吃力）。

**cublas 怎么来**：LLamaSharp 的 CUDA 包里不含 cublas（485 MB，不适合塞进 NuGet 包）。从 `nvidia-cublas` 的 Windows 轮子里解出两个 dll 即可，不需要装整个 CUDA Toolkit：

```bash
pip download nvidia-cublas --no-deps -d cublas --platform win_amd64
unzip -j cublas/*.whl "nvidia/cu13/bin/x86_64/cublas64_13.dll" \
                      "nvidia/cu13/bin/x86_64/cublasLt64_13.dll" -d native/cuda13
dotnet build -c Release
```

构建时会把 `native/cuda13/*.dll` 复制到 `runtimes/win-x64/native/cuda13/`。这两个文件不在时构建照常通过，运行时自动退到 Vulkan。`native/cuda13/*.dll` 已在 `.gitignore` 里，不要提交进仓库。

**VC 运行时**：`native/vcredist/x64/` 收 8 个 VC143 文件（约 1.4 MB，从 System32 拷的 14.52），构建时复制到 exe 根目录和每个后端目录。根目录那份给 `PinSystemRuntimes()` 用，后端目录那份给 `llama.dll` 按自身目录解析——目标机 CRT 太旧时会崩在 `llama_backend_init`，且留不下任何托管异常。

### 多候选的代价

候选不是把推理跑 N 遍：同一次生成里让模型吐编号列表，只多花输出 token，首字延迟不变。本机（RTX 4060 + Hy-MT2-7B-Q4_K_M）实测一句 45 字的英文，**3 条候选端到端 1.2–1.3 s、首字约 105 ms、37 tok/s**。

`max_tokens` 会自动按候选条数放大（上限 8192），否则第 3 条容易被截断；选「1 条」时不放大、提示词也不带编号要求，行为和之前完全一样。

长文本被模型分段时（见上面那条），第 1 条是碎片合并的结果，其余候选改为逐条重新生成，耗时约 × 条数：TexSnippets 那段 1200 字符的英文，3 条候选 35.7 s（首字 348 ms、1230 tokens）；短句仍是一次生成的编号列表，1.2–1.3 s 不受影响。

### 自己压测

```bat
:: 默认后端（会自动选 CUDA 13）
LocalLingo.exe --bench

:: 强制指定后端再跑一次做对比
set LOCALLINGO_BACKEND=vulkan && LocalLingo.exe --bench
set LOCALLINGO_BACKEND=cpu    && LocalLingo.exe --bench
```

结果写到 `%AppData%\LocalLingo\bench.log`：后端名、加载耗时、短句 3 轮 + 长文 2 轮的首字延迟与 tok/s。走的是和正式翻译完全相同的代码路径（同一个 `LlamaSharpEngine`），不是另写一套基准。

注意事项：

- CPU / GPU 后端不能在同一个进程里切换，**改完 GPU 层数保存时会提示重启**；选「否」则下次启动生效
- 显存吃紧时把层数填一半左右（例如 16/32），剩下的留在内存里跑
- `LOCALLINGO_BACKEND` 只影响当前进程（`cuda13` / `cuda12` / `vulkan` / `cpu` / `avx2` / `avx512`），正式使用不用设
- 想固定某个后端，可以把它写进快捷方式的环境变量

## 内存占用

GPU 模式下译文在显存里算，进程内存主要来自两块，都做了处理：

| 来源 | 大小 | 处理方式 |
| --- | --- | --- |
| 模型文件的 mmap 页缓存 | 加载 1.8B Q8 后约 390 MB | 权重进显存后立刻 `SetProcessWorkingSetSize(-1,-1)` 还给系统 |
| PaddleOCR 推理库 + 内存池 | 约 165 MB | 识别完闲置 5 分钟自动释放引擎，下次用重新加载（dll 已常驻，重建约 0.3 秒） |

实测（RTX 4060 + Hy-MT2-1.8B-Q8 全 GPU offload）：

```
启动基线            50 MB
OCR 引擎加载后      215 MB   (+165)
模型加载完成后      609 MB   (+392，全是 mmap 页)
TrimWorkingSet 后     2 MB   ← 页缓存全部交还
```

加载完成后那 392 MB 不是真被占着，只是系统还没回收；trim 一次就回去了。稳定运行时进程内存通常在两三百 MB 量级，刚截完图的一段时间会多 165 MB。

自己验证：

```bash
LocalLingo.exe --selftest
```

它会在后台走完「OCR → 加载模型 → trim」并记录每阶段内存，结果写到 `%AppData%\LocalLingo\selftest.log`，最后一行 `RESULT: PASS` 表示整条链路正常。注意它会真的加载一次模型（占显存），已有实例在跑时建议先退出。

### 多候选自检

换模型 / 改提示词后想确认「模型到底会不会按编号给多条」：

```bash
LocalLingo.exe --candidates
```

跑三段短文本加一段多段落长文本，把原文、耗时、拆出的每条候选、流式实际显示的文字，以及是否触发「分段合并」写进 `%AppData%\LocalLingo\candidates.log`。`候选: 1` 说明这个模型不按编号输出（界面上也就不会有切换行）；长文本那段的 `分段合并: 是` 表示模型仍把候选理解成分段，已先合并成完整译文再补译其余候选（3 条都是全文完整译文），细节在 `candidate-split.log`。

界面排版的自检是 `LocalLingo.exe --uitest`：真跑一次翻译，把主窗口截图存成 `uitest.png`、设置窗口存成 `uitest-settings.png`，用来核对候选行的间距与选中态。

术语库的自检是 `LocalLingo.exe --glossarytest`（不需要模型）：跑一遍整句 / 句中 / 反向 / 词边界 / 领域隔离的匹配用例、系统提示拼接、CSV / TSV / TXT / JSON / GBK 导入与 CSV 导出往返，结果写到 `glossarytest.log`，同时把术语库管理窗口截成 `glossarytest.png`。最后一行 `RESULT: PASS` 表示全过。

## 配置与数据

都在 `%AppData%\LocalLingo\`：

| 文件 | 内容 |
| --- | --- |
| `settings.json` | 全部设置（模型路径、推理参数、快捷键、语言对等） |
| `glossaries.json` | 全部术语库（归属领域、启用状态、术语对照），术语库管理窗口的改动即时写盘 |
| `history.json` | 翻译历史（全量保存，可在历史窗口里单条删除） |
| `error.log` | 未处理异常日志 |
| `bench.log` | `--bench` 的后端与速度结果 |
| `selftest.log` | `--selftest` 的分阶段内存与链路检查 |
| `candidates.log` | `--candidates` 的多候选取样结果 |
| `candidate-split.log` | 长文本被模型按段落切给多个编号、已合并为一条译文时的现场 |
| `uitest.log` / `uitest.png` / `uitest-settings.png` | `--uitest` 的界面自检日志与截图 |
| `glossarytest.log` / `glossarytest.png` | `--glossarytest` 的术语库自检日志（匹配 / 提示词 / 导入导出）与管理窗口截图 |
| `selection.log` | 划词取词的排查记录（前台窗口、是否管理员、耗时） |
| `backend.log` | 每次加载模型前记录选中的后端与库路径 |
| `model.log` | 模型元数据异常（如伪 EOS 指向普通文本 token）时的记录 |
| `batch.log` | 网页批量翻译编号解析失败时的原始输出（只在降级时追加） |

删除 `settings.json` 即恢复默认。

## 项目结构

```
Models/            AppSettings（设置模型）、TranslationDomain（领域 + 内置提示词）、Glossary（术语库 + 术语条目）、HistoryItem
Services/          SettingsService / HistoryService / HotkeyService（多组热键槽）/ AutoStart
                   GlossaryService（术语库存储，glossaries.json）/ GlossaryFile（术语表 CSV / TSV / TXT / JSON 导入导出）
                   OcrService（PaddleOCR 识别）/ SelectionService（划词取词）
                   ClipboardService（纯 Win32 剪贴板）/ MemoryTrimmer / ScreenHelper / SpeechService
                   NativeBackend（后端选择 + 原生库锁定）/ GgufReader（读头部层数）
                   LanguageCatalog / LanguageDetector / TrayIcon（Shell_NotifyIcon）
Services/Api/      LocalApiServer（Kestrel 宿主 + 令牌中间件）/ ApiContracts（DTO）
Services/Translation/
                   ITranslationEngine        引擎抽象
                   LlamaSharpEngine          内置 GGUF 推理（LLamaSharp + StatelessExecutor）
                   OpenAiCompatibleEngine    OpenAI 兼容接口（SSE 流式）
                   TranslationService        引擎调度、语言判定、串行排队、批量合并
                   PromptBuilder             提示词（领域指令 + 术语表 / 混元 MT 格式 / 多候选编号格式 / 网页批量编号格式）
                   GlossaryMatcher           术语库匹配（整句精确命中、句中词边界匹配、正反向通用）
                   CandidateParser           把流式的编号列表拆成多条候选，只让第一条边生成边显示；识别并合并「分段冒充候选」
                   BatchParser               把网页批量输出按 [n] 拆回段落，对不上就报失败
                   NativeLog                 抓取加载期原生日志，校准实际 offload 层数
Views/             MainWindow（浮窗）/ SettingsWindow / HistoryWindow / GlossaryWindow（术语库管理）/ ScreenshotWindow
                   TrayMenuWindow（托盘右键菜单，自绘以贴合深色主题）
extension/         Chrome 扩展（MV3）：manifest + service worker + content script + popup
extension/test/    端到端自测脚手架（CDP 驱动无头 Chrome，见该目录的 README）
Themes/Dark.xaml   深色样式表
Assets/            图标（LocalLingo.ico + 多尺寸 png，由 build_icon.py 生成）
ocr/               构建时移入的 PaddleOCR 原生库（隔离它自带的旧 VC 运行时）
inference/         OCR 模型（PP-OCRv6 tiny / small，构建时裁掉 v5 与 SLANet）
native/cuda13/     cublas 运行时（可选，约 485 MB，构建时复制到 cuda13 后端目录）
native/vcredist/   VC143 运行时（构建时复制到 exe 根目录和各后端目录）
```

## 常见问题

**提示「加载模型失败：The native library cannot be correctly loaded」**
`runtimes\win-x64\native\` 下的 `avx*` 目录必须和 exe 一起分发。程序按 CPU 指令集自动预加载，若你裁剪了发布目录，请确认这些 dll 都在；也检查一下是不是误开了 `PublishSingleFile`。

**双击翻译，进程直接没了，error.log 里什么都没有**
原生崩溃走不到托管异常处理。先看 `%AppData%\LocalLingo\backend.log`：如果最后一行停在「库=…」而没有后续，基本是 VC 运行时版本问题——`llama.dll` 要求 `msvcp140.dll` ≥ 14.40，目标机 System32 里是 14.2x 时会崩在 `llama_backend_init`。发布包已在 exe 根目录和各后端目录放了一份 14.52，正常不会再触发；自己裁剪目录时别把 `msvcp140*.dll` / `vcruntime140*.dll` 删掉。

**截图识别完翻译就闪退（无任何提示）**
Paddle 自带的 VC 运行时（14.28）会顶掉 `llama.dll` 需要的系统版本（14.5x），崩在 `llama_backend_init`，属于原生访问冲突，托管层捕获不到。现在的处理方式：

- 构建时把 Paddle 的原生库连同那套运行时整个挪进 `ocr\` 子目录（`LocalLingo.csproj` 的 `MovePaddleNativeLibs`）
- OCR 初始化前先 `PinSystemRuntimes()` 把 exe 目录里的新版运行时钉进进程，再 `SetDllDirectory(ocr)` 加载 Paddle

排查可以跑 `LocalLingo.exe --selftest`，输出 `RESULT: PASS` 表示「OCR → 加载 llama 后端」这条链路正常。

**扩展连不上本地接口**
按顺序看：

1. 设置 → 浏览器接口是否勾选；`netstat -ano | findstr 5180` 有没有 `127.0.0.1:5180` 在监听
2. 端口被别的程序占了：`error.log` 里会有「本地接口启动失败」。换一个端口保存（会立即重启监听），扩展那边地址跟着改
3. 令牌不对返回 401，端口不对/程序没启动是连接被拒——两者能区分开
4. `curl http://127.0.0.1:5180/v1/health -H "X-LocalLingo-Token: 令牌"` 通就说明服务正常，问题在扩展侧（`host_permissions` 里的端口没改、fetch 写在了 content script 里）

**快捷键没反应**
`Alt+Q` / `Alt+W` / `Alt+1` 都可能被其它程序占用（输入法、IDE、浏览器菜单）。去设置里换一个组合；保存时会提示注册失败，状态栏会指明是哪一组没注册上。三组热键各自独立，可以分别改。

**划词翻译抓不到内容**
先确认是否真的选中了文字（选中的文本会高亮）。有些程序不响应模拟的 `Ctrl+C`：图片型 PDF、部分游戏、终端里的某些模式。另外全局热键会抢在目标程序之前处理按键，如果某个软件依赖这个组合，把划词热键换掉即可。

**同一个程序里别人能划词、我这里不行（尤其是 IDE）**
如果目标程序以**管理员权限**运行（窗口标题带「(管理员)」），Windows 的 UIPI（用户界面特权隔离）会静默丢弃普通权限进程注入的按键，取词必然失败——这是权限边界，不是功能坏了。程序检测到这种情况会直接在状态栏说明。

解决办法：点顶栏「译」图标 →「以管理员身份重启」，走一次 UAC。注意开机自启仍以普通权限运行，如果常用管理员程序，需要用「任务计划程序」把自启项设为「以最高权限运行」。排查记录在 `selection.log`。

**截图翻译没反应 / 识别不出字**
先确认按 `Alt+W` 后屏幕有没有变暗：变暗说明热键正常，此时拖框要拖出至少 8×8 像素；没变暗就是热键被别的程序抢了，去设置里换一组。识别空白区域或纯图形不会返回文字。若日志里出现 `paddle_inference.dll` 加载失败，多半是发布目录被裁剪过——`ocr\` 子目录必须和 exe 一起分发。

**为什么发布目录这么大**
1.2 GB 的构成：`runtimes/native/cuda13` 625 MB（`cublasLt64_13.dll` 441 MB + `ggml-cuda.dll` 135 MB + `cublas64_13.dll` 43 MB）、`ocr` 315 MB（PaddleOCR 推理引擎）、`inference` 37 MB、自包含 .NET 运行时约 150 MB、ASP.NET Core 运行时约 22 MB（浏览器接口用的 Kestrel，87 个程序集）。压缩后分发包 707 MB——`cublasLt` 是 FatBin，压缩率只有 19%，光它就能省 350 MB。

`inference\` 下只保留 `PP-OCRv6_tiny_*`（快速档）和 `PP-OCRv6_small_*`（精确档），`PP-OCRv5_mobile_*`、`SLANet_infer` 由构建目标自动删掉。`mklml.dll`（92 MB）看着没人引用，但 Paddle 3.x 是运行时 `dlopen` 的，删了直接报 error code 126，别动。

**有 N 卡，但状态栏显示的是 Vulkan 而不是 CUDA**
按顺序排查：

1. `runtimes/win-x64/native/cuda13/` 里有没有 `cublas64_13.dll` 和 `cublasLt64_13.dll`。没有就按上面「cublas 怎么来」解一份进去，或重新 `dotnet publish`（构建会把 `native/cuda13/` 复制过去）。
2. 驱动太老。CUDA 13 需要 NVIDIA 驱动 580 以上（`nvidia-smi` 第一行能看到版本号）。
3. 想确认是不是真的在跑 CUDA，看 `bench.log` 第一行的后端名，或 `backend.log` 里记录的库路径，或直接 `LocalLingo.exe --bench`。

**复制提示「剪贴板被占用」**
Windows 剪贴板是全局独占资源。早期版本走 WPF 的 `Clipboard` API，OLE 刷写失败时会把剪贴板留在自己进程里没关上，之后每次复制都失败（只能重启）。现在复制按钮、`Ctrl+C`、`Ctrl+X`、`Shift+Delete` 以及右键菜单的剪切/复制全部改成纯 Win32 读写，自动重试 12 次（约 0.5 秒），任何分支都会 `CloseClipboard`；若仍失败，说明别的程序（输入法、远程桌面、剪贴板管理器）正长时间独占，稍后再试一次即可。

**翻译很慢**
7B 模型在 CPU 上就是慢。改用接口模式接 GPU 服务，或换成 3B / 1.8B / 0.5B 的小模型。

**`--bench` 里长文首字比短句还慢**
正常。首字延迟包含 prefill，prompt 越长越慢；同一后端下比较短句/长文的首字才有意义，跨后端比 decode 看 tok/s。

**译文里出现多余解释**
说明模型不是翻译专用模型。用混元 MT 系列，或把设置里的温度降到 0.1–0.2。

**原文里有 `$` 时只翻到了 `$` 前面那几个词**
个别 GGUF 转换版把 `tokenizer.ggml.eos_token_id` 错写成普通文本 token 的 id（比如 Hy-MT2-7B 的某个转换版写成 3，而 id 3 正好是 `$`），llama.cpp 生成到 `$` 就当成 EOS 停住。加载模型时会检查 EOS 是否指向普通文本 token，是的话生成时忽略这个伪 EOS、只认真正的控制型结束符，`$变量名` 会完整保留并继续翻完；记录在 `model.log`。

## 已知限制

- 一个进程只能固定一种原生后端（CPU 或 GPU），切换需要重启程序
- 单实例保护：已有实例在跑时再双击 exe 会直接退出，唤出窗口要用热键或托盘图标
- 内置模式同一时间只跑一个推理：新输入会打断上一次生成（llama.cpp 在下一个 token 边界停止）
- 浏览器接口和主窗口共用这同一个推理闸门：整页批量翻译进行中按 `Alt+Q` 的请求会排在后面，反之亦然
- 扩展只翻主文档（`all_frames: false`），iframe / 跨域嵌入的内容不翻
- 扩展的令牌存在 `chrome.storage.local`，明文；它只对本机回环接口有效，泄露面限于本机
- 语言自动识别是启发式的（按字符集判断），混排文本可能被判成主要语言
- 截图选区按主显示器的缩放比例换算坐标；多显示器且各屏缩放比例不同时，副屏上的选区可能偏移几个像素
- 历史记录不设上限，但每次新增都会整体重写 `history.json`，条目上千后写入会变慢
- 术语库按「当前领域」精确匹配，没有跨领域继承；术语表注入提示词的单次上限 32 条（长词优先），给模型看的是「建议译法」——专用小模型偶尔不听话，重要内容可在译文出来后对照标题上的「术语×N」检查
- 浏览器扩展的译文缓存键不含术语库版本，改了术语库后已缓存的页面段落要等扩展缓存刷新 / 清缓存才会用上新译法
- 只在 Windows 上测试；路径、SAPI 朗读、开机自启、托盘均为 Windows 专属
