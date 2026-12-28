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
    public bool HideOnBlur { get; set; } = true;
    public bool AutoCopyResult { get; set; } = false;
    public bool AutoStart { get; set; } = false;

    /// <summary>
    /// 配置结构版本，用来把老配置一次性迁到新默认值。
    /// 老版本 settings.json 里没有这个字段，反序列化后保持 0。
    /// </summary>
    public int SettingsVersion { get; set; } = 0;

    // ---- 翻译领域 ----
    /// <summary>可选领域列表，每个领域自带一段提示词。</summary>
    public List<TranslationDomain> Domains { get; set; } = TranslationDomain.CreateDefaults();

    /// <summary>当前使用的领域 Id（翻译弹窗、扩展「跟随全局」都取它）。</summary>
    public string ActiveDomainId { get; set; } = TranslationDomain.GeneralId;

    // ---- 术语库 ----
    /// <summary>翻译时是否启用术语库（总开关；各个术语库还有自己的启用状态）。</summary>
    public bool GlossaryEnabled { get; set; } = true;

    /// <summary>
    /// 浅拷贝 + 领域列表深拷贝。设置窗口拿的是 Clone，
    /// 用户在窗口里增删领域不该动到正在用的这份配置。
    /// </summary>
    public AppSettings Clone()
    {
        var clone = (AppSettings)MemberwiseClone();
        clone.Domains = Domains.Select(d => d.Clone()).ToList();
        return clone;
    }

    /// <summary>按 Id 找领域，找不到返回 null。</summary>
    public TranslationDomain? FindDomain(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Domains.FirstOrDefault(d => d.Id == id);

    /// <summary>当前领域；列表为空时兜底出一个「通用」。</summary>
    public TranslationDomain ActiveDomain =>
        FindDomain(ActiveDomainId) ?? Domains.FirstOrDefault() ?? new TranslationDomain
        {
            Id = TranslationDomain.GeneralId,
            Name = "通用"
        };

    /// <summary>请求里指定的领域（扩展可传 Id），缺省 / 失效时用当前领域。</summary>
    public TranslationDomain DomainFor(string? id) => FindDomain(id) ?? ActiveDomain;

    [JsonIgnore]
    public string ModelDisplayName =>
        string.IsNullOrWhiteSpace(ModelPath) ? "未选择模型" : Path.GetFileName(ModelPath);

    [JsonIgnore]
    public string EngineDisplayName => Engine == EngineKind.Embedded
        ? $"本地模型 · {ModelDisplayName}"
        : $"接口 · {ServerModel}";
}
