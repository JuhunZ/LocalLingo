namespace LocalLingo.Services.Translation;

public interface ITranslationEngine
{
    /// <summary>确保模型就绪（首次调用可能耗时）。</summary>
    Task EnsureReadyAsync(IProgress<string>? status, CancellationToken cancellationToken);

    /// <summary>流式翻译，onDelta 逐个 token 回调。</summary>
    Task<string> TranslateAsync(string userPrompt, Action<string>? onDelta, CancellationToken cancellationToken);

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
