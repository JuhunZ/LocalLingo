using System.Diagnostics;
using System.IO;
using LocalLingo.Models;

namespace LocalLingo.Services.Translation;

/// <summary>
/// 一次翻译的结果。<see cref="Candidates"/> 至少一条，<see cref="Text"/> 就是第一条；
/// 候选数取决于设置与模型是否真的给了多条，只有一条时界面不显示切换。
/// </summary>
public sealed record TranslationResult(
    string Text,
    IReadOnlyList<string> Candidates,
    string SourceLanguage,
    string TargetLanguage,
    TranslationStats Stats)
{
    public bool HasAlternatives => Candidates.Count > 1;
}

/// <summary>批量翻译的结果。<see cref="Degraded"/> 表示编号没对上、已经退回逐段翻译。</summary>
public sealed record BatchTranslationResult(
    IReadOnlyList<string> Translations,
    string SourceLanguage,
    string TargetLanguage,
    TranslationStats Stats,
    bool Degraded);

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
    private readonly OpenAiCompatibleEngine _remote;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>单次批量请求允许的最大段数，超过就拆成多次。</summary>
    public const int MaxBatchSegments = 32;

    public AppSettings Settings { get; private set; }

    public TranslationService(AppSettings settings)
    {
        Settings = settings;
        _local = new LlamaSharpEngine(settings);
        _remote = new OpenAiCompatibleEngine(settings);
    }

    public bool IsModelLoaded => _local.IsLoaded;

    public void ApplySettings(AppSettings settings)
    {
        Settings = settings;
        _local.UpdateSettings(settings);
        _remote.UpdateSettings(settings);
    }

    public void UnloadModel() => _local.Unload();

    /// <summary>设置里的候选条数，收进 1~4。</summary>
    public static int NormalizeCandidateCount(int count) => Math.Clamp(count, 1, 4);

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

    /// <param name="candidateCount">
    /// 本次请求要几条候选，null 表示沿用设置。网页翻译传 1——多候选只对人工挑选有用，
    /// 页面上只显示一条，多生成两条纯属白烧 token。
    /// </param>
    /// <param name="domainId">
    /// 本次请求的领域（扩展可指定），null 表示用设置里的当前领域。
    /// 领域只影响系统提示词里追加的那段指令，不换模型、不重载。
    /// </param>
    public async Task<TranslationResult> TranslateAsync(string text, string sourceCode, string targetCode,
        Action<string>? onDelta, IProgress<string>? status, CancellationToken cancellationToken,
        int? candidateCount = null, string? domainId = null, Action? onRestart = null)
    {
        var (source, target) = ResolveLanguages(text, sourceCode, targetCode);

        var count = NormalizeCandidateCount(candidateCount ?? Settings.CandidateCount);
        var userPrompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(target), text, count);
        var systemPrompt = SystemPromptFor(source, target, domainId);

        var (primary, candidates, stats) =
            await RunAsync(userPrompt, count, null, onDelta, status, cancellationToken, systemPrompt)
                .ConfigureAwait(false);

        if (count > 1 && candidates.Any(candidate => PromptBuilder.LooksLikePromptLeak(candidate, text)))
        {
            LogPromptLeak(text, candidates);

            // 模型把多候选指令本身当成了待译文本：退回最稳的单条提示词重译一次。
            // 宁可少给候选，也不能把提示词内容当译文交给用户。
            onRestart?.Invoke();

            var fallbackPrompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(target), text);
            var (plain, _, plainStats) =
                await RunAsync(fallbackPrompt, 1, null, onDelta, status, cancellationToken, systemPrompt)
                    .ConfigureAwait(false);

            return new TranslationResult(plain, new[] { plain }, source, target, plainStats);
        }

        return new TranslationResult(primary, candidates, source, target, stats);
    }

    /// <summary>本次请求该用哪段系统提示：当前（或指定）领域 + 语言对。</summary>
    private string SystemPromptFor(string source, string target, string? domainId)
    {
        var domain = Settings.DomainFor(domainId);
        return PromptBuilder.SystemPromptFor(domain, LanguageCatalog.PromptName(source),
            LanguageCatalog.PromptName(target));
    }

    /// <summary>
    /// 批量翻译（网页扩展的主力接口）。一次 prompt 里按 [n] 编号塞多段，
    /// 解析编号把译文对回原段落；编号对不上时自动退回逐段翻译，结果里标记 Degraded。
    /// </summary>
    public async Task<BatchTranslationResult> TranslateBatchAsync(IReadOnlyList<string> segments,
        string sourceCode, string targetCode, IProgress<string>? status, CancellationToken cancellationToken,
        string? domainId = null)
    {
        if (segments.Count == 0)
        {
            return new BatchTranslationResult(Array.Empty<string>(), sourceCode, targetCode,
                new TranslationStats(0, 0, 0), false);
        }

        // 整批判一次语言（按字符数加权取多数），避免同一批里中英混排被逐段判成不同语言
        var source = sourceCode == "auto" ? DetectBatchSource(segments) : sourceCode;
        var target = targetCode;
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
        {
            target = LanguageCatalog.DefaultTargetFor(source);
        }

        var watch = Stopwatch.StartNew();

        if (segments.Count == 1)
        {
            var single = await TranslateAsync(segments[0], source, target, null, status, cancellationToken, 1, domainId)
                .ConfigureAwait(false);
            return new BatchTranslationResult(new[] { single.Text }, single.SourceLanguage, single.TargetLanguage,
                single.Stats, false);
        }

        var prompt = PromptBuilder.BatchPrompt(LanguageCatalog.PromptName(target), segments);
        var systemPrompt = SystemPromptFor(source, target, domainId);

        // 输出长度基本跟着原文走（中文译文接近原文字数），按字符数估上限：
        // 少了会被截断成「只回了一半段落」，多了白占上下文
        var totalChars = 0;
        foreach (var segment in segments) totalChars += segment.Length;
        var maxTokens = Math.Clamp((int)(totalChars * 1.5) + 96, 512, 8192);

        var (raw, _, stats) = await RunAsync(prompt, 1, maxTokens, null, status, cancellationToken, systemPrompt)
            .ConfigureAwait(false);

        var parsed = BatchParser.Parse(raw, segments.Count);
        if (parsed != null)
        {
            return new BatchTranslationResult(parsed, source, target, stats, false);
        }

        // 编号没对上：宁可慢，也不能把错位的译文贴到错的段落上
        LogBatchFailure(segments.Count, raw);

        var fallback = new string[segments.Count];
        var tokens = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            var one = await TranslateAsync(segments[i], source, target, null, status, cancellationToken, 1, domainId)
                .ConfigureAwait(false);
            fallback[i] = one.Text;
            tokens += one.Stats.Tokens;
        }

        watch.Stop();
        return new BatchTranslationResult(fallback, source, target,
            new TranslationStats(stats.TotalMs, tokens, watch.ElapsedMilliseconds), true);
    }

    /// <summary>
    /// 整批的语言判定：按字符数加权取多数，而不是把段落拼起来判。
    /// LanguageDetector 是「出现汉字就算中文」的启发式，一篇英文文章里夹一句中文引用，
    /// 拼起来判会把整批翻成反方向。单段页面照样走这条路（多数就是那一段）。
    /// </summary>
    private static string DetectBatchSource(IReadOnlyList<string> segments)
    {
        var weight = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var segment in segments)
        {
            var code = LanguageDetector.Detect(segment);
            weight[code] = weight.GetValueOrDefault(code) + Math.Max(1, segment.Length);
        }

        return weight.Count == 0 ? "en" : weight.MaxBy(pair => pair.Value).Key;
    }

    /// <summary>
    /// 真正的推理段：排队 → 等模型就绪 → 流式生成 → 拆候选。
    /// 本地模型同一时刻只能跑一个上下文，所有入口共用这一个闸。
    /// </summary>
    private async Task<(string Primary, IReadOnlyList<string> Candidates, TranslationStats Stats)> RunAsync(
        string userPrompt, int candidateCount, int? maxTokens,
        Action<string>? onDelta, IProgress<string>? status, CancellationToken cancellationToken,
        string? systemPrompt = null)
    {
        // 本地模型只能串行推理；排队等待前一次结束或被取消
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 模型加载 / 连接建立完成后再开始计时，只统计真正的推理耗时
            if (Settings.Engine == EngineKind.Embedded)
            {
                await _local.EnsureReadyAsync(status, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _remote.EnsureReadyAsync(status, cancellationToken).ConfigureAwait(false);
            }

            var stopwatch = Stopwatch.StartNew();
            var tokens = 0;
            long firstTokenMs = 0;

            // 多候选时只把第一条的增量交给界面，其余候选等生成结束一起给出
            var parser = candidateCount > 1 ? new CandidateParser(onDelta) : null;

            void OnEngineDelta(string piece)
            {
                if (tokens == 0)
                {
                    firstTokenMs = stopwatch.ElapsedMilliseconds;
                }

                tokens++;

                if (parser != null) parser.Feed(piece);
                else onDelta?.Invoke(piece);
            }

            var translated = Settings.Engine == EngineKind.Embedded
                ? await _local.TranslateAsync(userPrompt, OnEngineDelta, cancellationToken, maxTokens, systemPrompt)
                    .ConfigureAwait(false)
                : await _remote.TranslateAsync(userPrompt, OnEngineDelta, cancellationToken, maxTokens, systemPrompt)
                    .ConfigureAwait(false);

            stopwatch.Stop();

            var totalMs = stopwatch.ElapsedMilliseconds;
            var stats = new TranslationStats(tokens > 0 ? firstTokenMs : totalMs, tokens, totalMs);

            // 只有一条候选时直接用引擎清理过的整段文本，多候选则用拆出来的列表
            IReadOnlyList<string> candidates;
            if (parser == null)
            {
                candidates = new[] { translated };
            }
            else
            {
                var parsed = parser.Finish();
                candidates = parsed.Count > 1 ? parsed : new[] { translated };
            }

            var primary = candidates.Count > 0 ? candidates[0] : translated;

            return (primary, candidates, stats);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>多候选输出把提示词指令翻出来了，留一份现场，方便核对是模型偶发还是提示词需要再调。</summary>
    private static void LogPromptLeak(string text, IReadOnlyList<string> candidates)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);

            var output = string.Join(Environment.NewLine, candidates.Select((c, i) => $"  [{i + 1}] {c}"));
            File.AppendAllText(
                Path.Combine(SettingsService.DataDirectory, "prompt-leak.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 多候选输出疑似把提示词当正文，已改用单条提示词重译。原文：{text}{Environment.NewLine}" +
                output + Environment.NewLine + "---" + Environment.NewLine);
        }
        catch
        {
            // 记不上不影响翻译
        }
    }

    /// <summary>
    /// 编号解析失败时留一份现场（模型原始输出），方便换模型 / 改提示词后核对。
    /// 正常路径不写盘。
    /// </summary>
    private static void LogBatchFailure(int count, string raw)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);

            var preview = raw.Length > 600 ? raw[..600] + "…" : raw;
            File.AppendAllText(
                Path.Combine(SettingsService.DataDirectory, "batch.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 段数={count} 编号解析失败，改为逐段翻译。原始输出：{Environment.NewLine}" +
                preview + Environment.NewLine + "---" + Environment.NewLine);
        }
        catch
        {
            // 记不上不影响翻译
        }
    }

    public void Dispose()
    {
        _local.Dispose();
        _remote.Dispose();
        _gate.Dispose();
    }
}
