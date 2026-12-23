namespace LocalLingo.Services.Translation;

public interface ITranslationEngine
{
    /// <summary>确保模型就绪（首次调用可能耗时）。</summary>
    Task EnsureReadyAsync(IProgress<string>? status, CancellationToken cancellationToken);

    /// <summary>
    /// 流式翻译，onDelta 逐个 token 回调。
    /// <paramref name="maxTokens"/> 为空时按设置的「最大输出 token × 候选条数」算，
    /// 批量翻译会传一个按段数估出来的预算，避免长批被截断。
    /// <paramref name="systemPrompt"/> 是本次请求用的系统提示（基础提示 + 领域指令），
    /// 为空时回落到 <see cref="PromptBuilder.SystemPrompt"/>。
    /// <paramref name="temperatureOverride"/> 只覆盖本次请求的采样温度（多候选补译逐条抬高用），
    /// 为空时用设置里的温度。
    /// </summary>
    Task<string> TranslateAsync(string userPrompt, Action<string>? onDelta, CancellationToken cancellationToken,
        int? maxTokens = null, string? systemPrompt = null, float? temperatureOverride = null);

    /// <summary>卸载模型 / 释放资源。</summary>
    void Unload();

    bool IsLoaded { get; }

    /// <summary>底部状态栏显示的名称。</summary>
    string DisplayName { get; }
}

public sealed class TranslationException : Exception
{
    public TranslationException(string message) : base(message) { }
    public TranslationException(string message, Exception inner) : base(message, inner) { }
}
