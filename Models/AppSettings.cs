using System.IO;
using System.Text.Json.Serialization;

namespace LocalLingo.Models;

public enum EngineKind
{
    /// <summary>内置 llama.cpp（LLamaSharp），直接加载本地 GGUF 文件。</summary>
    Embedded = 0,

    /// <summary>OpenAI 兼容接口（llama-server / Ollama / LM Studio / vLLM 等）。</summary>
    OpenAiCompatible = 1
}

public sealed class AppSettings
{
    public EngineKind Engine { get; set; } = EngineKind.Embedded;

    // ---- 内置 GGUF ----
    public string ModelPath { get; set; } = "";
    public int GpuLayerCount { get; set; } = 0;
    public int ContextSize { get; set; } = 4096;
    public int Threads { get; set; } = 0;          // 0 = 交给 llama.cpp 自动决定
    public int MaxTokens { get; set; } = 512;
    public double Temperature { get; set; } = 0.2;

    /// <summary>每次请求产出的候选译文条数（1 = 关闭，只出最稳的一条）。</summary>
    public int CandidateCount { get; set; } = 3;

    // ---- HTTP 兼容接口 ----
    public string ServerUrl { get; set; } = "http://127.0.0.1:8080/v1/chat/completions";
    public string ServerModel { get; set; } = "local-model";
    public string ApiKey { get; set; } = "";

    // ---- 浏览器扩展接口（本机回环 HTTP） ----
    /// <summary>是否在启动时监听本地接口。</summary>
    public bool ApiEnabled { get; set; } = true;

    /// <summary>监听端口，只绑 127.0.0.1 / [::1]。</summary>
    public int ApiPort { get; set; } = 5180;

    /// <summary>扩展请求必须带的令牌，首次启动自动生成。</summary>
    public string ApiToken { get; set; } = "";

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

    [JsonIgnore]
    public string EngineDisplayName => Engine == EngineKind.Embedded
        ? $"本地模型 · {ModelDisplayName}"
        : $"接口 · {ServerModel}";
}
