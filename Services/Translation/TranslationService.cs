using System.Diagnostics;
using LocalLingo.Models;

namespace LocalLingo.Services.Translation;

public sealed record TranslationResult(string Text, string SourceLanguage, string TargetLanguage, TranslationStats Stats);

/// <summary>一次翻译的耗时指标。首字延迟从「模型就绪后开始推理」算起，不含模型加载。</summary>
public sealed record TranslationStats(long FirstTokenMs, int Tokens, long TotalMs)
{
    public string LatencyText => FirstTokenMs < 1000
        ? $"{FirstTokenMs} ms"
        : $"{FirstTokenMs / 1000.0:0.00} s";

    /// <summary>生成速度：token 数 / 首字之后的耗时。</summary>
    public double TokensPerSecond
    {
        get
        {
            if (Tokens <= 0) return 0;
            var span = Math.Max(0.05, (TotalMs - FirstTokenMs) / 1000.0);
            return Tokens / span;
        }
    }

    /// <summary>译文字段上方那行小字。</summary>
    public string Summary => Tokens > 0
        ? $"首字 {LatencyText} · {TokensPerSecond:0.0} tok/s"
        : $"耗时 {TotalMs / 1000.0:0.00} s";

    public string Detail =>
        $"首字延迟 {LatencyText} · {Tokens} tokens · 总耗时 {TotalMs / 1000.0:0.00} s · {TokensPerSecond:0.0} tok/s";
}

public sealed class TranslationService : IDisposable
{
    private readonly LlamaSharpEngine _local;
    private readonly HunyuanDenseEngine _hunyuan;
    private readonly OpenAiCompatibleEngine _remote;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AppSettings Settings { get; private set; }

    public TranslationService(AppSettings settings)
    {
        Settings = settings;
        _local = new LlamaSharpEngine(settings);
        _hunyuan = new HunyuanDenseEngine(settings);
        _remote = new OpenAiCompatibleEngine(settings);
    }

    /// <summary>当前引擎对应的本地推理实现（接口模式没有本地引擎）。</summary>
    private ITranslationEngine LocalEngine => Settings.Engine == EngineKind.Hunyuan ? _hunyuan : _local;

    public bool IsModelLoaded => LocalEngine.IsLoaded;

    public void ApplySettings(AppSettings settings)
    {
        Settings = settings;
        _local.UpdateSettings(settings);
        _hunyuan.UpdateSettings(settings);
        _remote.UpdateSettings(settings);
    }

    public void UnloadModel()
    {
        _local.Unload();
        _hunyuan.Unload();
    }

    /// <summary>根据输入与目标语言，算出实际使用的语言对。</summary>
    public static (string Source, string Target) ResolveLanguages(string text, string sourceCode, string targetCode)
    {
        var source = sourceCode == "auto" ? LanguageDetector.Detect(text) : sourceCode;
        var target = targetCode;
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
        {
            target = LanguageCatalog.DefaultTargetFor(source);
        }

        return (source, target);
    }

    public async Task<TranslationResult> TranslateAsync(string text, string sourceCode, string targetCode,
        Action<string>? onDelta, IProgress<string>? status, CancellationToken cancellationToken)
    {
        var (source, target) = ResolveLanguages(text, sourceCode, targetCode);

        var userPrompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(target), text);

        var local = LocalEngine;

        // 本地模型只能串行推理；排队等待前一次结束或被取消
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 模型加载 / 连接建立完成后再开始计时，只统计真正的推理耗时
            if (Settings.IsLocalEngine)
            {
                await local.EnsureReadyAsync(status, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _remote.EnsureReadyAsync(status, cancellationToken).ConfigureAwait(false);
            }

            var stopwatch = Stopwatch.StartNew();
            var tokens = 0;
            long firstTokenMs = 0;

            void TrackedDelta(string piece)
            {
                if (tokens == 0)
                {
                    firstTokenMs = stopwatch.ElapsedMilliseconds;
                }

                tokens++;
                onDelta?.Invoke(piece);
            }

            var translated = Settings.IsLocalEngine
                ? await local.TranslateAsync(userPrompt, TrackedDelta, cancellationToken).ConfigureAwait(false)
                : await _remote.TranslateAsync(userPrompt, TrackedDelta, cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();

            var totalMs = stopwatch.ElapsedMilliseconds;
            var stats = new TranslationStats(tokens > 0 ? firstTokenMs : totalMs, tokens, totalMs);

            return new TranslationResult(translated, source, target, stats);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _local.Dispose();
        _hunyuan.Dispose();
        _remote.Dispose();
        _gate.Dispose();
    }
}
