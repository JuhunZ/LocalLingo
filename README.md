# LocalLingo · 本地离线 AI 翻译

一个常驻后台的 Windows 翻译小工具：按 `Alt+Q` 唤出，粘贴文字即刻翻译，手动输入时按回车翻译。
翻译完全在本机完成，模型由你自己提供（GGUF 文件），断网也能用。

界面参考 TTime：深色浮窗、单行语言条、底部显示当前引擎。

## 功能

- **全局热键**：默认 `Alt+Q` 呼出 / 收起，可在设置里改成任意 `Ctrl/Alt/Shift/Win + 键`
- **托盘图标**：常驻任务栏通知区。左键呼出主界面，右键菜单里有「打开主界面 / 翻译历史 / 设置 / 开机自启 / 退出」；窗口关掉只是隐藏，第一次收起时会弹一条气泡提示，免得以为程序已经退了
- **截图翻译**：默认 `Alt+W`，拖框选中屏幕任意区域，PaddleOCR 离线识别文字后直接填进输入框开始翻译；识别在本地完成，不联网，单张 0.15–0.25 秒
- **划词翻译**：默认 `Alt+1`，在任意程序里选中文字按下，自动取词翻译；剪贴板原有内容会自动还原
- **粘贴即译**：`Ctrl+V` / 右键粘贴 / 拖入文本后立刻翻译，不用按回车；打字时不会自动翻，回车才触发，避免打到一半就被拿去翻译
- **快捷键**：`回车`翻译、`Shift+回车`换行、`Esc` 收起、`Ctrl+A/C/X` 全选/复制/剪切
- **流式输出**：边生成边显示，不必等整段生成完
- **性能指标**：译文标题行显示首字延迟与生成速度（如「首字 1.51 s · 4.1 tok/s」），悬停可看 token 数与总耗时
- **本地 GGUF 推理**：内置 llama.cpp（LLamaSharp），直接加载 `.gguf`，无需 Python / Ollama
- **GPU 加速**：自带 CUDA 13 与 Vulkan 两套后端，N 卡优先走 CUDA（实测 1.8B Q8 首字 47 ms / 78 tok/s，比 Vulkan 快 1.5 倍），没有 CUDA 运行时自动退到 Vulkan，再退 CPU
- **混元引擎（备用）**：另带一个 Sdcb.HyMT2Sharp 后端，纯 C# 跑混元 Hy-MT2 / Hy-MT3，不需要 `llama.dll` 那套原生库，CPU 下 prefill 比 llama.cpp 快好几倍；在设置里「混元 MT」一键切换
- **接口模式**：也支持 OpenAI 兼容接口（llama-server / LM Studio / Ollama / vLLM），用 GPU 跑大模型更省事
- **语言对**：16 种语言 + 自动识别；一键交换；识别到与目标语言相同会自动反向翻译
- **朗读 / 复制**：调用系统 SAPI 离线朗读原文或译文，一键复制
- **历史记录**：本地保存全部记录（不设条数上限），每条可复制译文 / 单条删除，也能一键清空；面板是独立小窗，贴在主窗口旁边不挡翻译区，开着历史照样能输入和翻译，双击条目即重新翻译
- **其他**：窗口默认不置顶（图钉可随时切到置顶）、失焦自动隐藏、翻译完自动复制、开机自启

## 环境

- Windows 10 / 11 x64（CPU 需支持 AVX2，PaddleOCR 推理库的要求）
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（若自行编译则需 .NET 10 SDK）

## 编译 / 运行

```bash
dotnet build -c Release
# 产物：bin/Release/net10.0-windows/win-x64/LocalLingo.exe
```

双击 `LocalLingo.exe` 即可启动；首次启动会提示选择模型。

## 准备模型

程序不自带模型，任何 **llama.cpp 能加载的 GGUF 翻译模型** 都可以：

| 模型 | 体积（Q4_K_M） | 说明 |
| --- | --- | --- |
| 腾讯混元 `Hy-MT2-7B` / `Hunyuan-MT-7B` | ≈ 4.5 GB | 中英互译质量最好，本项目实测使用 |
| Qwen2.5-7B / 3B / 0.5B-Instruct | 0.4 – 4.5 GB | 通用模型，指令跟随好，小尺寸可当兜底 |
| Gemma / Llama 系列 | 视量化而定 | 也可用，指令理解略弱 |

下载途径：ModelScope、HuggingFace、LM Studio 的模型库。放到任意目录，在设置里「浏览」选中即可。

## 两个内置引擎

设置里的「翻译引擎」有三个选项，同一个 GGUF 可以在两套本地引擎之间来回切：

| | 内置 GGUF（llama.cpp） | 混元 MT（Sdcb.HyMT2Sharp） |
| --- | --- | --- |
| 支持的模型 | 任意 llama.cpp 能加载的 GGUF | **只有** `hunyuan-dense` 架构（Hy-MT2 / Hy-MT3） |
| 后端 | CUDA 13 / Vulkan / CPU，可按层卸载 | CPU（AVX2 / AVX-512 内核）/ Vulkan，整模型上卡 |
| 原生依赖 | `llama.dll` + `ggml-*.dll` + cublas | 无，只有托管 dll |
| 适用 | 默认选择，通用、稳 | 只想跑混元时更省事，CPU 下 prefill 快得多 |

混元引擎的几个细节：

- 只支持混元 dense 架构。选了别的模型（Qwen / Llama 等）加载会直接报错，切回「内置 GGUF」即可。
- 没有「GPU 层数」这种按层卸载的说法，模型要么整个进显存，要么整个在内存里；「自动」模式下显存不够会自动退回 CPU。
- 实测 `Hy-MT2-7B-Q4_K_M` 可用（32 层 / 4.4 GB），但 7B 在 CPU 上 decode 只有 3–4 tok/s；想快就用 1.8B 量化，或把后端切到 Vulkan。
- 有些量化模型不吐 EOG，而是把 `<|eos|>`、`<｜hy_User｜>` 当普通文字写出来然后继续「下一轮」，引擎里做了文本级截断，不会把后半截废话带进译文。

## 使用

1. 启动后按 `Alt+Q`（或双击 exe）唤出窗口；
2. 点右上角 **齿轮** → 选择模型文件 → 保存；
3. 粘贴一段文字（立即翻译），或手动输入后按回车；
4. 译文出现在下方卡片，`Esc` 收起窗口。

**截图翻译**：按 `Alt+W` → 屏幕变暗 → 拖框选中要翻译的文字 → 松开鼠标。识别结果会自动填进输入框并开始翻译。`Esc` 或右键取消选区。

**划词翻译**：在浏览器 / Word / PDF 阅读器 / IDE 里选中一段文字，按 `Alt+1`，内容会自动填进主窗口翻译。

实现方式是模拟一次 `Ctrl+C` 再读剪贴板 —— 这是划词工具的标准做法，比 UI Automation 通用得多。所以：

- 目标程序必须支持复制（绝大多数都支持）
- 按下时会短暂接管剪贴板，读完立刻还原原来的内容（只还原文本，原本是图片/文件的会被清掉）
- 取词耗时通常 0.2–0.5 秒（其中前 300 ms 在等你松开 Alt）；抓不到内容会提示原因

首次识别要加载 PaddleOCR 的推理库和模型（约 3 秒，dll 首次进内存的固定成本），之后常驻，单张截图识别 0.15–0.25 秒。截图选区那几秒程序已经在后台预热，实际等待通常短于这个数。

### OCR 速度与精度

默认走 **PP-OCRv6 tiny**（检测 1.9 MB + 识别 4.4 MB），设置里取消勾选「截图识别优先速度」会切到 **small**（9.6 MB + 21 MB，小字、生僻字更准，但慢约 3 倍）。

同一台机器（CPU 推理）实测：

| 截图尺寸 | small + 960（旧默认） | tiny + 736（新默认） |
| --- | --- | --- |
| 1280×720 / 12 行 | 473 ms | **141 ms** |
| 2560×1440 / 20 行 | 840 ms | **208 ms** |

差别只在个位数的字符识别量。另外调过的参数：`max_side_len` 960→736（快 15%）、`rec_batch_num` 6→16（多行一次喂一批）、线程数按核心数取（上限 16）。

顺手验证过 PNG / JPEG / BMP 三种送图格式：PNG 编码慢（30 ms）但解码快，端到端反而最快（234 ms vs JPEG 295 ms / BMP 298 ms），所以保持 PNG。

首次翻译需要加载模型（7B 约 5–20 秒，取决于磁盘和内存），之后常驻内存，后续翻译直接出结果。

## 性能与 GPU

项目带两套 GPU 后端，运行时按 **CUDA 13 → Vulkan → CPU** 的顺序挑第一个能用的，不需要手动选：

| 后端 | 体积 | 依赖 | 说明 |
| --- | --- | --- | --- |
| CUDA 13 | 135 MB + cublas 485 MB | `cublas64_13.dll` / `cublasLt64_13.dll` | N 卡首选，prefill 用 cuBLAS，首字最快 |
| Vulkan | 54 MB | 显卡驱动自带的 `vulkan-1.dll` | 免装 CUDA，任何显卡都能跑 |
| CPU | 5 MB | 无 | AVX2 / AVX512 自动选 |

设置里把「GPU 层数」填成大于 0 的值（模型层数写在提示里，填 99 也行）就会启用 GPU，重载模型后生效。

**cublas 怎么来**：LLamaSharp 的 CUDA 包里不含 cublas（500 MB，不适合塞进 NuGet 包）。从 `nvidia-cublas` 的 Windows 轮子里解出来就行，不需要装整个 CUDA Toolkit：

```bash
pip download nvidia-cublas --no-deps -d cublas --platform win_amd64
unzip -j cublas/*.whl "nvidia/cu13/bin/x86_64/cublas64_13.dll" \
                      "nvidia/cu13/bin/x86_64/cublasLt64_13.dll" -d native/cuda13
dotnet build -c Release
```

构建时会把 `native/cuda13/*.dll` 复制到 `runtimes/win-x64/native/cuda13/`，和 `ggml-cuda.dll` 放在一起。没有这两个 dll 也能编译运行，只是会自动退到 Vulkan。`native/cuda13/*.dll` 已在 `.gitignore` 里，别提交进仓库。

实测同一台机器、同一模型（Hy-MT2-1.8B-Q8_0，32 层全 offload，RTX 4060 8 GB）：

| 后端 | 短句首字 | 短句解码 | 长文（约 350 token）首字 | 长文解码 | 一次短句翻译端到端 |
| --- | --- | --- | --- | --- | --- |
| CUDA 13 | 47 ms | 78–81 tok/s | 76–83 ms | 77 tok/s | 0.62 s |
| Vulkan | 304–320 ms | 70–72 tok/s | 400–550 ms | 67–69 tok/s | 0.96 s |
| CPU（AVX2，8 线程） | ≈ 1.5 s | ≈ 4 tok/s | — | — | — |

结论：**decode 两边差不多**（1.8B Q8 已经贴着显存带宽墙，约 7 GB/s 的量级谁都跑不动更快），**差距全在 prefill**——CUDA 的首字延迟是 Vulkan 的 1/5，翻长段落时尤其明显。7B 模型上 CUDA 的优势会更大一些（Vulkan 的 7B prefill 更吃力）。

自己验证：

```bash
# 默认后端（会自动选 CUDA 13）
LocalLingo.exe --bench

# 强制指定后端再跑一次，做对比
set LOCALLINGO_BACKEND=vulkan && LocalLingo.exe --bench
set LOCALLINGO_BACKEND=cpu    && LocalLingo.exe --bench
```

结果写到 `%AppData%\LocalLingo\bench.log`：后端名、加载耗时、短句和长文各跑几轮的首字延迟与 tok/s。走的是和正式翻译完全相同的代码路径（同一个 `LlamaSharpEngine`），不是另写一套基准。

注意事项：

- CPU / GPU 后端不能在同一个进程里切换，**改完 GPU 层数保存时会提示重启**；选「否」则下次启动生效。
- 显存吃紧时把层数填一半左右（例如 16/32），剩下的留在内存里跑。
- `LOCALLINGO_BACKEND` 只影响当前进程，正式使用不用设；想固定用 Vulkan 可以把它写进快捷方式的环境变量。
- 也可以用接口模式接 llama-server / LM Studio / Ollama 的本地服务（见下）。

## 内存占用

GPU 模式下译文在显存里算，进程内存主要来自两块，都做了处理：

| 来源 | 大小 | 处理方式 |
| --- | --- | --- |
| 模型文件的 mmap 页缓存 | 加载 1.8B Q8 后约 390 MB | 权重进显存后立刻 `SetProcessWorkingSetSize(-1,-1)` 还给系统 |
| PaddleOCR 推理库 + 内存池 | 约 165 MB | 识别完闲置 5 分钟自动释放引擎，下次用重新加载（dll 已常驻，重建约 0.3 秒） |

实测（本机 RTX 4060 + Hy-MT2-1.8B-Q8 全 GPU offload）：

```
启动基线            50 MB
OCR 引擎加载后      215 MB   (+165)
模型加载完成后      609 MB   (+392，全是 mmap 页)
TrimWorkingSet 后     2 MB   ← 页缓存全部交还
```

也就是说加载完成后那 392 MB 不是真的被占着，只是系统还没回收；trim 一次就回去了。稳定运行时进程内存通常在两三百 MB 量级，刚截完图的一段时间会多 165 MB。

自己验证可以跑：

```bash
LocalLingo.exe --selftest
```

它会在后台走完「OCR → 加载模型 → trim」并记录每阶段内存，结果写到 `%AppData%\LocalLingo\selftest.log`。注意它会真的加载一次模型（占显存），已经有一个实例在跑时建议先退出。

## 配置与数据

都在 `%AppData%\LocalLingo\`：

- `settings.json`：全部设置（模型路径、推理参数、快捷键、语言对等）
- `history.json`：翻译历史（全量保存，可在历史窗口里单条删除）
- `error.log`：未处理异常日志

删除 `settings.json` 即恢复默认。

## 项目结构

```
Models/            AppSettings（设置模型）、HistoryItem
Services/          SettingsService / HistoryService / HotkeyService（多组全局热键）/ AutoStart
                   OcrService（PaddleOCR 文字识别）/ SelectionService（划词取词）
                   ClipboardService / MemoryTrimmer / NativeBackend / ScreenHelper / SpeechService
                   TrayIcon（任务栏托盘：Shell_NotifyIcon + 隐藏窗口收消息）
Services/Translation/
                   ITranslationEngine        引擎抽象
                   LlamaSharpEngine          内置 GGUF 推理（LLamaSharp + StatelessExecutor）
                   HunyuanDenseEngine        混元 MT 推理（Sdcb.HyMT2Sharp，备用引擎）
                   Backends                  HyMT2Sharp 的后端选择（CPU / Vulkan）
                   OpenAiCompatibleEngine    OpenAI 兼容接口（SSE 流式）
                   TranslationService        引擎调度、语言判定、串行排队
                   PromptBuilder             提示词（混元 MT 格式）
Views/             MainWindow（浮窗）/ SettingsWindow / HistoryWindow / ScreenshotWindow（截图选区）
                   TrayMenuWindow（托盘右键菜单，自绘以贴合深色主题）
Themes/Dark.xaml   深色样式表
ocr/               PaddleOCR 原生库（构建时从根目录移进来，隔离掉它的旧版 VC 运行时）
inference/         OCR 模型（PP-OCRv6 tiny / small）
native/cuda13/     cublas 运行时（可选，约 485 MB，构建时复制到 cuda13 后端目录）
```

## 常见问题

**提示「加载模型失败：The native library cannot be correctly loaded」**
`runtimes/win-x64/native/` 下的 `avx*` 目录必须和 exe 一起分发。程序已按 CPU 指令集自动预加载，若你裁剪了发布目录，请确保这些 dll 都在。

**快捷键没反应**
`Alt+Q` / `Alt+W` / `Alt+1` 都可能被其它程序占用（输入法、IDE、浏览器菜单）。去设置里换一个组合，窗口会提示注册失败，状态栏会指明是哪一组没注册上。三组热键各自独立，可以分别改。

**划词翻译抓不到内容**
先确认是不是真的选中了文字（选中的文本会高亮）。有些程序不响应模拟的 `Ctrl+C`：图片型 PDF、部分游戏、终端里的某些模式。另外全局热键会抢在目标程序之前处理按键（比如 `Alt+1` 在部分 IDE 里是「项目」面板），如果某个软件依赖这个组合，把划词热键换掉即可。

**同一个程序里别人能划词、我这里不行（尤其是 IDE）**
如果目标程序以**管理员权限**运行（窗口标题带「(管理员)」），Windows 的 UIPI（用户界面特权隔离）会静默丢弃普通权限进程注入的按键，取词必然失败 —— 这不是功能坏了，是权限边界。程序检测到这种情况会直接在状态栏说明。

解决办法：点顶部「译」图标 →「以管理员身份重启」，走一次 UAC。注意开机自启仍是以普通权限跑的，如果常用管理员程序，需要用「任务计划程序」把自启项勾上「以最高权限运行」。

排查记录在 `%AppData%\LocalLingo\selection.log`，会写明前台窗口、是否管理员、Alt 状态和耗时。

**截图翻译没反应 / 识别不出字**
先确认按 `Alt+W` 后屏幕有没有变暗：变暗说明热键正常，此时拖框要拖出至少 8×8 像素；没变暗就是热键被别的程序抢了，去设置里换一组。识别空白区域或纯图形不会返回文字。若日志里出现 `paddle_inference.dll` 加载失败，多半是发布目录被裁剪过——`ocr\` 子目录必须和 exe 一起分发。

**截图识别完翻译就闪退（无任何提示）**
这是 Paddle 自带的 VC 运行时（msvcp140 14.28）顶掉了 llama.dll 需要的系统版本（14.5x）导致的，崩在 `llama_backend_init`，属于 native 访问冲突，托管层捕获不到，所以没有 error.log。现在的处理方式：

- 构建时把 Paddle 的原生库连同那套运行时挪进 `ocr\` 子目录（`LocalLingo.csproj` 里的 `MovePaddleNativeLibs`）
- OCR 初始化前用 `PinSystemRuntimes()` 先把 System32 里的新版运行时钉进进程，再 `SetDllDirectory(ocr)` 加载 Paddle

排查可以跑自检（不弹窗口，结果写到 `%AppData%\LocalLingo\selftest.log`）：

```bash
LocalLingo.exe --selftest
```

输出 `RESULT: PASS` 表示「OCR → 加载 llama 后端」这条链路正常。

**为什么发布目录突然变大了**
PaddleOCR 的推理引擎（`paddle_inference.dll` 等）加上模型占 400 MB 左右，这是离线 OCR 的固定成本。这些原生库在 `ocr\` 子目录里（不是被漏掉了，是有意为之，见上一条），模型在 `inference\` 下，程序只用到 `PP-OCRv6_tiny_*`（快速档）和 `PP-OCRv6_small_*`（精确档），`PP-OCRv5_mobile_*`、`SLANet_infer` 可以删掉省空间。

**复制提示「剪贴板被占用」**
Windows 剪贴板是全局独占资源。早期版本走 WPF 的 `Clipboard` API，OLE 刷写失败时会把剪贴板留在自己进程里没关上，之后每次复制都失败（只能重启）。现在复制按钮、`Ctrl+C`、`Ctrl+X`、`Shift+Delete` 以及右键菜单的剪切/复制全部改成纯 Win32 读写，自动重试 12 次（约 0.5 秒），任何分支都会 `CloseClipboard`；若仍失败，说明别的程序（输入法、远程桌面、剪贴板管理器）正长时间独占，稍后再试一次即可。

**翻译很慢**
7B 模型在 CPU 上就是慢。改用接口模式接 GPU 服务，或换 3B / 0.5B 的小模型。

**有 N 卡，但状态栏显示的是 Vulkan 而不是 CUDA**
按顺序排查：

1. `runtimes/win-x64/native/cuda13/` 里有没有 `cublas64_13.dll` 和 `cublasLt64_13.dll`（约 485 MB）。没有就按上面「cublas 怎么来」解一份进去，或者重新 `dotnet build`（构建会把 `native/cuda13/` 复制过去）。
2. 驱动太老。CUDA 13 需要 NVIDIA 驱动 580 以上（`nvidia-smi` 第一行能看到版本号）。
3. 想确认是不是真的在跑 CUDA，看 `%AppData%\LocalLingo\bench.log` 第一行的后端名，或者直接 `LocalLingo.exe --bench`。

**`--bench` 里长文首字比短句还慢**
正常。首字延迟包含 prefill，prompt 越长越慢；同一后端下比较短句/长文的首字才有意义，跨后端比 decode 看 tok/s。

**译文里出现多余解释**
说明模型不是翻译专用模型。用混元 MT 系列，或把设置里的温度降到 0.1–0.2。

## 已知限制

- 一个进程只能固定一种原生后端（CPU 或 GPU），切换需要重启程序
- 内置模式同一时间只跑一个推理：新的输入会打断上一次生成（llama.cpp 在下一个 token 边界停止）。
- 语言自动识别是启发式的（按字符集判断），混排文本可能判断成主要语言。
- 截图选区按主显示器的缩放比例换算坐标；多显示器且各屏缩放比例不同时，副屏上的选区可能偏移几个像素。
- 只在 Windows 上测试；README 里的路径、SAPI 朗读、开机自启均为 Windows 专属。
