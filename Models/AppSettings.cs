using System.IO;
using System.Text.Json.Serialization;

namespace LocalLingo.Models;

public enum EngineKind
{
    /// <summary>内置 llama.cpp（LLamaSharp），直接加载本地 GGUF 文件。</summary>
    Embedded = 0,

    /// <summary>OpenAI 兼容接口（llama-server / Ollama / LM Studio / vLLM 等）。</summary>
    OpenAiCompatible = 1,

    /// <summary>
    /// 备用内置引擎：Sdcb.HyMT2Sharp（纯 C# 的混元 dense 实现）。
    /// 只吃 hunyuan-dense 架构的 GGUF，但不要原生库、CPU 内核比 llama.cpp 快一截。
    /// </summary>
    Hunyuan = 2
}

public sealed class AppSettings
{
    public EngineKind Engine { get; set; } = EngineKind.Embedded;

    // ---- 内置 GGUF ----
    public string ModelPath { get; set; } = "";
    public int GpuLayerCount { get; set; } = 0;
    public int ContextSize { get; set; } = 4096;
    public int Threads { get; set; } = 0;          // 0 = 交给引擎自动决定

    /// <summary>混元引擎的计算后端：auto（有 Vulkan 就上显卡）/ cpu / vulkan。</summary>
    public string ComputeBackend { get; set; } = "auto";

    public int MaxTokens { get; set; } = 512;
    public double Temperature { get; set; } = 0.2;

    // ---- HTTP 兼容接口 ----
    public string ServerUrl { get; set; } = "http://127.0.0.1:8080/v1/chat/completions";
    public string ServerModel { get; set; } = "local-model";
    public string ApiKey { get; set; } = "";

    // ---- 交互 ----
    public string Hotkey { get; set; } = "Alt+Q";
    public string ScreenshotHotkey { get; set; } = "Alt+W";
    public string SelectionHotkey { get; set; } = "Alt+1";
    /// <summary>截图识别用 tiny 模型（快）而不是 small（准）。</summary>
    public bool OcrFastMode { get; set; } = true;
    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "zh";
    public bool AlwaysOnTop { get; set; } = false;
    public bool HideOnBlur { get; set; } = false;
    public bool AutoCopyResult { get; set; } = false;
    public bool AutoStart { get; set; } = false;

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    [JsonIgnore]
    public string ModelDisplayName =>
        string.IsNullOrWhiteSpace(ModelPath) ? "未选择模型" : Path.GetFileName(ModelPath);

    /// <summary>是否用内置引擎（llama.cpp 或混元），false 表示走 HTTP 接口。</summary>
    [JsonIgnore]
    public bool IsLocalEngine => Engine != EngineKind.OpenAiCompatible;

    [JsonIgnore]
    public string EngineDisplayName => Engine switch
    {
        EngineKind.Embedded => $"本地模型 · {ModelDisplayName}",
        EngineKind.Hunyuan => $"混元引擎 · {ModelDisplayName}",
        _ => $"接口 · {ServerModel}"
    };
}
