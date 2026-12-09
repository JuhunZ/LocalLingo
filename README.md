# LocalLingo · 本地离线 AI 翻译

一个常驻后台的 Windows 翻译小工具：按 `Alt+W` 唤出，粘贴文字即刻翻译，手动输入时按回车翻译。
翻译完全在本机完成，模型由你自己提供（GGUF 文件），断网也能用。

界面参考 TTime：深色浮窗、单行语言条、底部显示当前引擎。

## 功能

- **全局热键**：默认 `Alt+W` 呼出 / 收起，可在设置里改成任意 `Ctrl/Alt/Shift/Win + 键`
- **粘贴即译**：`Ctrl+V` / 右键粘贴 / 拖入文本后立刻翻译，不用按回车；打字时不会自动翻，回车才触发，避免打到一半就被拿去翻译
- **快捷键**：`回车`翻译、`Shift+回车`换行、`Esc` 收起
- **流式输出**：边生成边显示，不必等整段生成完
- **性能指标**：译文标题行显示首字延迟与生成速度（如「首字 1.51 s · 4.1 tok/s」），悬停可看 token 数与总耗时
- **本地 GGUF 推理**：内置 llama.cpp（LLamaSharp），直接加载 `.gguf`，无需 Python / Ollama
- **GPU 加速**：自带 Vulkan 后端，填好 GPU 层数就能用显卡跑（实测 7B 从 4 tok/s 提到 34 tok/s）
- **接口模式**：也支持 OpenAI 兼容接口（llama-server / LM Studio / Ollama / vLLM），用 GPU 跑大模型更省事
- **语言对**：16 种语言 + 自动识别；一键交换；识别到与目标语言相同会自动反向翻译
- **朗读 / 复制**：调用系统 SAPI 离线朗读原文或译文，一键复制
- **历史记录**：本地保存最近 200 条，双击可重新翻译
- **其他**：窗口置顶（图钉）、失焦自动隐藏、翻译完自动复制、开机自启

## 环境

- Windows 10 / 11 x64
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（若自行编译则需 .NET 8 SDK）

## 编译 / 运行

```bash
dotnet build -c Release
# 产物：bin/Release/net8.0-windows/win-x64/LocalLingo.exe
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

## 使用

1. 启动后按 `Alt+W`（或双击 exe）唤出窗口；
2. 点右上角 **齿轮** → 选择模型文件 → 保存；
3. 粘贴一段文字（立即翻译），或手动输入后按回车；
4. 译文出现在下方卡片，`Esc` 收起窗口。

首次翻译需要加载模型（7B 约 5–20 秒，取决于磁盘和内存），之后常驻内存，后续翻译直接出结果。

## 性能与 GPU

项目自带 **Vulkan GPU 后端**（17 MB，走显卡驱动自带的 Vulkan 运行时，无需装 CUDA Toolkit）。设置里把「GPU 层数」填成大于 0 的值（模型层数直接写在提示里，填 99 也可以）就会自动启用，重载模型后生效。

实测同一台机器、同一模型（Hy-MT2-7B Q4_K_M）：

| | 首字延迟 | 生成速度 |
| --- | --- | --- |
| CPU（AVX2，8 线程） | ≈ 1.5 s | ≈ 4 tok/s |
| Vulkan GPU（RTX 4060） | ≈ 0.5–1.0 s | ≈ 34 tok/s |

注意事项：

- CPU / GPU 后端不能在同一个进程里切换，**改完 GPU 层数保存时会提示重启**；选「否」则下次启动生效。
- 显存吃紧时把层数填一半左右（例如 16/32），剩下的留在内存里跑。
- 想要更高速度可以换 CUDA 后端：`dotnet add package LLamaSharp.Backend.Cuda12.Windows --version 0.30.0`，需要本机装 CUDA 12 运行时（`cublas64_12.dll`）；程序会优先选 CUDA，再退到 Vulkan，最后才是 CPU。
- 也可以用接口模式接 llama-server / LM Studio / Ollama 的本地服务（见下）。

## 配置与数据

都在 `%AppData%\LocalLingo\`：

- `settings.json`：全部设置（模型路径、推理参数、快捷键、语言对等）
- `history.json`：翻译历史（最多 200 条）
- `error.log`：未处理异常日志

删除 `settings.json` 即恢复默认。

## 项目结构

```
Models/            AppSettings（设置模型）、HistoryItem
Services/          SettingsService / HistoryService / HotkeyService / AutoStart
                   NativeBackend（llama.cpp 原生库预加载）/ SpeechService / ScreenHelper
Services/Translation/
                   ITranslationEngine        引擎抽象
                   LlamaSharpEngine          内置 GGUF 推理（LLamaSharp + StatelessExecutor）
                   OpenAiCompatibleEngine    OpenAI 兼容接口（SSE 流式）
                   TranslationService        引擎调度、语言判定、串行排队
                   PromptBuilder             提示词（混元 MT 格式）
Views/             MainWindow（浮窗）/ SettingsWindow / HistoryWindow
Themes/Dark.xaml   深色样式表
```

## 常见问题

**提示「加载模型失败：The native library cannot be correctly loaded」**
`runtimes/win-x64/native/` 下的 `avx*` 目录必须和 exe 一起分发。程序已按 CPU 指令集自动预加载，若你裁剪了发布目录，请确保这些 dll 都在。

**快捷键没反应**
`Alt+W` 可能被其它程序占用（部分输入法、IDE）。去设置里换一个组合，窗口会提示注册失败。

**复制提示「剪贴板被占用」**
Windows 剪贴板是全局独占资源。早期版本走 WPF 的 `Clipboard` API，OLE 刷写失败时会把剪贴板留在自己进程里没关上，之后每次复制都失败（只能重启）。现在改成纯 Win32 读写并自动重试 12 次（约 0.5 秒），任何分支都会 `CloseClipboard`；若仍失败，说明别的程序（输入法、远程桌面、剪贴板管理器）正长时间独占，稍后再点一次即可。

**翻译很慢**
7B 模型在 CPU 上就是慢。改用接口模式接 GPU 服务，或换 3B / 0.5B 的小模型。

**译文里出现多余解释**
说明模型不是翻译专用模型。用混元 MT 系列，或把设置里的温度降到 0.1–0.2。

## 已知限制

- 一个进程只能固定一种原生后端（CPU 或 GPU），切换需要重启程序
- 内置模式同一时间只跑一个推理：新的输入会打断上一次生成（llama.cpp 在下一个 token 边界停止）。
- 语言自动识别是启发式的（按字符集判断），混排文本可能判断成主要语言。
- 只在 Windows 上测试；README 里的路径、SAPI 朗读、开机自启均为 Windows 专属。
