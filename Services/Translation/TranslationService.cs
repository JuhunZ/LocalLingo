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
    TranslationStats Stats,
    bool Segmented = false,
    bool FromGlossary = false,
    IReadOnlyList<GlossaryMatch>? GlossaryHits = null)
{
    public bool HasAlternatives => Candidates.Count > 1;

    /// <summary>命中的术语条数：整句命中记 1 条（<see cref="FromGlossary"/>），句中命中是注入提示词的术语数。</summary>
    public int GlossaryHitCount => GlossaryHits?.Count ?? 0;
}

/// <summary>批量翻译的结果。<see cref="Degraded"/> 表示编号没对上、已经退回逐段翻译；<see cref="GlossaryHits"/> 是命中术语库的条数。</summary>
public sealed record BatchTranslationResult(
    IReadOnlyList<string> Translations,
    string SourceLanguage,
    string TargetLanguage,
    TranslationStats Stats,
    bool Degraded,
    int GlossaryHits = 0);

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
    private readonly GlossaryService? _glossaries;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>单次批量请求允许的最大段数，超过就拆成多次。</summary>
    public const int MaxBatchSegments = 32;

    public AppSettings Settings { get; private set; }

    public TranslationService(AppSettings settings, GlossaryService? glossaries = null)
    {
        Settings = settings;
        _glossaries = glossaries;
        _local = new LlamaSharpEngine(settings);
        _remote = new OpenAiCompatibleEngine(settings);
    }

    /// <summary>本次请求可用的术语库快照（全局开关关掉或没有术语库服务时为空）。</summary>
    private List<Glossary> ActiveGlossaries() =>
        Settings.GlossaryEnabled && _glossaries != null ? _glossaries.Snapshot() : new List<Glossary>();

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
        var domain = Settings.DomainFor(domainId);
        var glossaries = ActiveGlossaries();

        // 整段原文就是术语库里的词条（或其译文）：直接用预设译法，不排队、不启动模型
        var exact = GlossaryMatcher.Exact(glossaries, domain.Id, text);
        if (exact != null)
        {
            onDelta?.Invoke(exact.Target);
            return new TranslationResult(exact.Target, new[] { exact.Target }, source, target,
                new TranslationStats(0, 0, 0), FromGlossary: true, GlossaryHits: new[] { exact });
        }

        // 句中出现的术语：注入系统提示，要求模型按给定译法来
        var glossaryMatches = GlossaryMatcher.Matches(glossaries, domain.Id, text);

        var count = NormalizeCandidateCount(candidateCount ?? Settings.CandidateCount);
        var userPrompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(target), text, count);
        var systemPrompt = SystemPromptFor(domain, source, target, glossaryMatches);

        // 记录已经流给界面的内容：分段合并后要补发剩余部分，让补译期间界面先显示完整译文
        var streamed = new System.Text.StringBuilder();
        Action<string>? trackedDelta = onDelta == null
            ? null
            : piece =>
            {
                lock (streamed) streamed.Append(piece);
                onDelta(piece);
            };

        var (_, candidates, stats, segmented) =
            await RunAsync(userPrompt, count, null, trackedDelta, status, cancellationToken, systemPrompt, text.Length)
                .ConfigureAwait(false);

        if (count > 1 && candidates.Any(candidate => PromptBuilder.LooksLikePromptLeak(candidate, text)))
        {
            LogPromptLeak(text, candidates);

            // 模型把多候选指令本身当成了待译文本：退回最稳的单条提示词重译一次。
            // 宁可少给候选，也不能把提示词内容当译文交给用户。
            onRestart?.Invoke();

            var fallbackPrompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(target), text);
            var (plain, _, plainStats, _) =
                await RunAsync(fallbackPrompt, 1, null, onDelta, status, cancellationToken, systemPrompt)
                    .ConfigureAwait(false);

            return new TranslationResult(plain, new[] { plain }, source, target, plainStats,
                GlossaryHits: glossaryMatches);
        }

        if (count > 1 && segmented && candidates.Count < count)
        {
            // 模型把长文本按段落分给了多个编号（见 CandidateParser.Segmented），只合并出一条完整译文。
            // 候选数不能因此悄悄失效：其余候选改用单条提示词逐条补译，每条都是全文完整译文。
            if (onDelta != null)
            {
                var merged = candidates[0];
                string sent;
                lock (streamed) sent = streamed.ToString();
                if (merged.Length > sent.Length && merged.StartsWith(sent, StringComparison.Ordinal))
                {
                    onDelta(merged[sent.Length..]);
                }
            }

            (candidates, stats) = await CompleteSegmentedCandidatesAsync(
                    text, target, count, candidates, systemPrompt, status, cancellationToken, stats)
                .ConfigureAwait(false);
        }

        return new TranslationResult(candidates[0], candidates, source, target, stats, segmented,
            GlossaryHits: glossaryMatches);
    }

    /// <summary>
    /// 分段合并后把候选补足到设置条数：单条提示词逐条重译（每条都是全文完整译文），
    /// 温度逐条抬高让再次采样的措辞有差异。不往提示词里加「换种说法」之类指令——
    /// 专用 MT 模型容易把指令本身当正文翻出来（见 <see cref="PromptBuilder.LooksLikePromptLeak"/>）。
    /// 补译失败不拖累已经拿到的第一条译文。
    /// </summary>
    private async Task<(IReadOnlyList<string> Candidates, TranslationStats Stats)> CompleteSegmentedCandidatesAsync(
        string text, string target, int count, IReadOnlyList<string> first,
        string systemPrompt, IProgress<string>? status, CancellationToken cancellationToken,
        TranslationStats stats)
    {
        var list = first.ToList();
        var plainPrompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(target), text);
        var tokens = stats.Tokens;
        var totalMs = stats.TotalMs;

        for (var i = list.Count; i < count; i++)
        {
            status?.Report($"补译候选 {i + 1}/{count}…");

            try
            {
                var temperature = (float)Math.Clamp(Settings.Temperature + 0.25 * i, 0.0, 1.2);

                var (alt, _, altStats, _) =
                    await RunAsync(plainPrompt, 1, null, null, status, cancellationToken,
                            systemPrompt, text.Length, temperature)
                        .ConfigureAwait(false);

                totalMs += altStats.TotalMs;
                tokens += altStats.Tokens;

                // 不去重：候选条数按设置来，偶尔采样相同也比悄悄少一条强
                if (!string.IsNullOrWhiteSpace(alt)) list.Add(alt);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 补译失败就保留已有候选，不把整次翻译拖失败
                break;
            }
        }

        return (list, stats with { Tokens = tokens, TotalMs = totalMs });
    }

    /// <summary>本次请求该用哪段系统提示：领域指令 + 语言对 + 命中术语表（无命中时和原来完全一致）。</summary>
    private static string SystemPromptFor(TranslationDomain domain, string source, string target,
        IReadOnlyList<GlossaryMatch> glossary) =>
        PromptBuilder.SystemPromptFor(domain, LanguageCatalog.PromptName(source),
            LanguageCatalog.PromptName(target), glossary);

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
        var domain = Settings.DomainFor(domainId);
        var glossaries = ActiveGlossaries();

        // 先挑出整段就等于术语条目的段落：这些直接回预设译法，剩下的才发给模型
        var output = new string?[segments.Count];
        var pendingIndexes = new List<int>(segments.Count);
        var pendingTexts = new List<string>(segments.Count);
        var presetHits = 0;

        for (var i = 0; i < segments.Count; i++)
        {
            var exact = GlossaryMatcher.Exact(glossaries, domain.Id, segments[i]);
            if (exact != null)
            {
                output[i] = exact.Target;
                presetHits++;
            }
            else
            {
                pendingIndexes.Add(i);
                pendingTexts.Add(segments[i]);
            }
        }

        // 整批都被术语库接住了，模型完全不用动
        if (pendingTexts.Count == 0)
        {
            watch.Stop();
            return new BatchTranslationResult(output.Select(v => v ?? "").ToList(), source, target,
                new TranslationStats(0, 0, watch.ElapsedMilliseconds), false, presetHits);
        }

        if (pendingTexts.Count == 1)
        {
            var single = await TranslateAsync(pendingTexts[0], source, target, null, status, cancellationToken, 1, domain.Id)
                .ConfigureAwait(false);
            output[pendingIndexes[0]] = single.Text;

            if (presetHits == 0)
            {
                return new BatchTranslationResult(new[] { single.Text }, single.SourceLanguage, single.TargetLanguage,
                    single.Stats, false, single.GlossaryHitCount);
            }

            return new BatchTranslationResult(output.Select(v => v ?? "").ToList(), single.SourceLanguage,
                single.TargetLanguage, single.Stats, false, presetHits + single.GlossaryHitCount);
        }

        var prompt = PromptBuilder.BatchPrompt(LanguageCatalog.PromptName(target), pendingTexts);
        var glossaryMatches = GlossaryMatcher.Matches(glossaries, domain.Id, string.Join("\n", pendingTexts));
        var systemPrompt = SystemPromptFor(domain, source, target, glossaryMatches);

        // 输出长度基本跟着原文走（中文译文接近原文字数），按字符数估上限：
        // 少了会被截断成「只回了一半段落」，多了白占上下文
        var totalChars = 0;
        foreach (var segment in pendingTexts) totalChars += segment.Length;
        var maxTokens = Math.Clamp((int)(totalChars * 1.5) + 96, 512, 8192);

        var (raw, _, stats, _) = await RunAsync(prompt, 1, maxTokens, null, status, cancellationToken, systemPrompt)
            .ConfigureAwait(false);

        var parsed = BatchParser.Parse(raw, pendingTexts.Count);
        if (parsed != null)
        {
            for (var i = 0; i < pendingIndexes.Count; i++) output[pendingIndexes[i]] = parsed[i];

            return new BatchTranslationResult(output.Select(v => v ?? "").ToList(), source, target, stats, false,
                presetHits + glossaryMatches.Count);
        }

        // 编号没对上：宁可慢，也不能把错位的译文贴到错的段落上
        LogBatchFailure(pendingTexts.Count, raw);

        var fallback = new string[segments.Count];
        var tokens = 0;
        var hits = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            // 已经由术语库给出预设译文的段落不用再发模型
            if (output[i] is { } preset)
            {
                fallback[i] = preset;
                hits++;
                continue;
            }

            var one = await TranslateAsync(segments[i], source, target, null, status, cancellationToken, 1, domain.Id)
                .ConfigureAwait(false);
            fallback[i] = one.Text;
            tokens += one.Stats.Tokens;
            hits += one.GlossaryHitCount;
        }

        watch.Stop();
        return new BatchTranslationResult(fallback, source, target,
            new TranslationStats(stats.TotalMs, tokens, watch.ElapsedMilliseconds), true, hits);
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
    private async Task<(string Primary, IReadOnlyList<string> Candidates, TranslationStats Stats, bool Segmented)> RunAsync(
        string userPrompt, int candidateCount, int? maxTokens,
        Action<string>? onDelta, IProgress<string>? status, CancellationToken cancellationToken,
        string? systemPrompt = null, int sourceLength = 0, float? temperature = null)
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
            var parser = candidateCount > 1 ? new CandidateParser(onDelta, candidateCount, sourceLength) : null;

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
                ? await _local.TranslateAsync(userPrompt, OnEngineDelta, cancellationToken, maxTokens, systemPrompt, temperature)
                    .ConfigureAwait(false)
                : await _remote.TranslateAsync(userPrompt, OnEngineDelta, cancellationToken, maxTokens, systemPrompt, temperature)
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
                // 分段合并的结果是完整译文，不能用带编号的引擎原始输出覆盖
                candidates = parser.Segmented
                    ? parsed
                    : parsed.Count > 1 ? parsed : new[] { translated };

                if (parser.Segmented) LogCandidateSplit(candidateCount, parser.Segments);
            }

            var primary = candidates.Count > 0 ? candidates[0] : translated;

            return (primary, candidates, stats, parser?.Segmented ?? false);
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
    /// 模型把长原文按段落切给多个编号时留一份现场，方便换模型 / 调提示词后核对。
    /// 结果已经合并成一条完整译文，界面不会出现候选切换；正常路径不写盘。
    /// </summary>
    private static void LogCandidateSplit(int expected, IReadOnlyList<string>? segments)
    {
        if (segments is null || segments.Count == 0) return;

        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 期望 {expected} 条候选，模型按段落切成了 {segments.Count} 块，已合并为一条完整译文。");
            for (var i = 0; i < segments.Count; i++)
            {
                var preview = segments[i].Length > 600 ? segments[i][..600] + "…" : segments[i];
                sb.AppendLine($"  [{i + 1}] {preview.Replace("\n", "⏎")}");
            }

            sb.AppendLine("---");
            File.AppendAllText(Path.Combine(SettingsService.DataDirectory, "candidate-split.log"), sb.ToString());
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
