# LocalLingo · 本地离线翻译

常驻后台的 Windows 翻译工具：按 `Alt+Q` 唤出，粘贴即译，也可截图取字或划词取词。翻译完全在本机完成，模型用你自己的 GGUF 文件，断网可用。

界面是深色无边框浮窗：顶部一排图标（置顶 / 引擎 / 历史 / 设置），中间输入区，单行语言条，下方译文卡片。关闭窗口只是收进托盘，程序继续在后台等热键。

**当前版本 1.2.4** · Windows 10 / 11 x64 · .NET 10 · 纯离线

## 功能

**翻译**

- **流式输出**：边生成边显示，不等整段结束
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
- **其他**：默认不置顶（图钉随时切置顶）、失焦自动隐藏、翻译完自动复制、开机自启（`--silent` 后台启动），均为可选项

**引擎**

- **本地 GGUF 推理**：内置 llama.cpp（LLamaSharp 0.30），直接加载 `.gguf`，不需要 Python / Ollama
- **GPU 加速**：按 CUDA 13 → Vulkan → CPU 的顺序自动挑第一个可用的后端，无需手动选择
- **接口模式**：也支持 OpenAI 兼容接口（llama-server / LM Studio / Ollama / vLLM），跑大模型更省事

## 环境

- **发布包**：自包含（self-contained），解压双击 `LocalLingo.exe` 即可运行，目标机不需要装 .NET、Python 或 CUDA Toolkit
- **自行编译**：需要 .NET 10 SDK
- Windows 10 / 11 x64，CPU 需支持 AVX2（PaddleOCR 推理库的要求）

## 编译 / 发布

```bash
# 编译
dotnet build -c Release
# 产物：bin/Release/net10.0-windows/win-x64/LocalLingo.exe

# 发布（自包含，同时生成分发包 zip）
dotnet publish -c Release -p:Platform=x64
# 发布目录：bin/x64/Release/net10.0-windows/win-x64/publish/win-x64/
# 分发包：  bin/x64/Release/net10.0-windows/win-x64/publish/LocalLingo-1.2.4-win-x64.zip
```

发布时必须整目录分发。**不能开 `PublishSingleFile`**：LLamaSharp 与 PaddleOCRSharp 都按相对路径加载原生库（`runtimes\win-x64\native\avx2\llama.dll`、`ocr\paddle_inference.dll`），单文件发布会把这些目录拍平进 exe，运行时直接报 native library 加载失败。csproj 里的 `GuardAgainstSingleFile` 会在发布前拦下这个配置。

不想每次发布都等压缩（约 46 秒）可以加 `-p:MakePublishZip=false`。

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
| `Ctrl+A` / `C` / `X` | 全选 / 复制 / 剪切（走纯 Win32 剪贴板，见常见问题） |

**截图翻译**：按 `Alt+W` → 屏幕变暗 → 拖框选中要翻译的文字 → 松开鼠标。识别结果自动填进输入框并开始翻译。右键或 `Esc` 取消；选区小于 8×8 像素视为取消。

**划词翻译**：在浏览器 / Word / PDF 阅读器 / IDE 里选中文字，按 `Alt+1`，内容会自动填进主窗口翻译。

实现方式是模拟一次 `Ctrl+C` 再读剪贴板——这是各类划词工具的通用做法，覆盖面比 UI Automation 广得多。因此有几个前提：

- 目标程序必须支持复制（绝大多数都支持）
- 按下时会短暂接管剪贴板，读完立刻还原原来的**文本**；原本是图片 / 文件的会被清掉
- 取词通常 0.2–0.5 秒（其中前 300 ms 在等你松开 `Alt`）
- 全局热键会在目标程序之前拿到按键，若某个软件正好用 `Alt+1`，把划词热键换掉

**设置项**：引擎（内置 GGUF / 接口）、模型路径、GPU 层数、上下文长度、线程数、最大输出 token、温度、接口地址 / 模型名 / API Key、三组快捷键、四项开关（置顶、失焦隐藏、自动复制、截图识别优先速度）、开机自启。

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

## 配置与数据

都在 `%AppData%\LocalLingo\`：

| 文件 | 内容 |
| --- | --- |
| `settings.json` | 全部设置（模型路径、推理参数、快捷键、语言对等） |
| `history.json` | 翻译历史（全量保存，可在历史窗口里单条删除） |
| `error.log` | 未处理异常日志 |
| `bench.log` | `--bench` 的后端与速度结果 |
| `selftest.log` | `--selftest` 的分阶段内存与链路检查 |
| `selection.log` | 划词取词的排查记录（前台窗口、是否管理员、耗时） |
| `backend.log` | 每次加载模型前记录选中的后端与库路径 |

删除 `settings.json` 即恢复默认。

## 项目结构

```
Models/            AppSettings（设置模型）、HistoryItem
Services/          SettingsService / HistoryService / HotkeyService（多组热键槽）/ AutoStart
                   OcrService（PaddleOCR 识别）/ SelectionService（划词取词）
                   ClipboardService（纯 Win32 剪贴板）/ MemoryTrimmer / ScreenHelper / SpeechService
                   NativeBackend（后端选择 + 原生库锁定）/ GgufReader（读头部层数）
                   LanguageCatalog / LanguageDetector / TrayIcon（Shell_NotifyIcon）
Services/Translation/
                   ITranslationEngine        引擎抽象
                   LlamaSharpEngine          内置 GGUF 推理（LLamaSharp + StatelessExecutor）
                   OpenAiCompatibleEngine    OpenAI 兼容接口（SSE 流式）
                   TranslationService        引擎调度、语言判定、串行排队
                   PromptBuilder             提示词（混元 MT 格式）
                   NativeLog                 抓取加载期原生日志，校准实际 offload 层数
Views/             MainWindow（浮窗）/ SettingsWindow / HistoryWindow / ScreenshotWindow
                   TrayMenuWindow（托盘右键菜单，自绘以贴合深色主题）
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
1.2 GB 的构成：`runtimes/native/cuda13` 625 MB（`cublasLt64_13.dll` 441 MB + `ggml-cuda.dll` 135 MB + `cublas64_13.dll` 43 MB）、`ocr` 315 MB（PaddleOCR 推理引擎）、`inference` 37 MB、自包含 .NET 运行时约 150 MB。压缩后分发包 707 MB——`cublasLt` 是 FatBin，压缩率只有 19%，光它就能省 350 MB。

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

## 已知限制

- 一个进程只能固定一种原生后端（CPU 或 GPU），切换需要重启程序
- 单实例保护：已有实例在跑时再双击 exe 会直接退出，唤出窗口要用热键或托盘图标
- 内置模式同一时间只跑一个推理：新输入会打断上一次生成（llama.cpp 在下一个 token 边界停止）
- 语言自动识别是启发式的（按字符集判断），混排文本可能被判成主要语言
- 截图选区按主显示器的缩放比例换算坐标；多显示器且各屏缩放比例不同时，副屏上的选区可能偏移几个像素
- 历史记录不设上限，但每次新增都会整体重写 `history.json`，条目上千后写入会变慢
- 只在 Windows 上测试；路径、SAPI 朗读、开机自启、托盘均为 Windows 专属
