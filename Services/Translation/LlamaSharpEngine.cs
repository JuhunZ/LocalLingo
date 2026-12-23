using System.IO;
using System.Text;
using LLama;
using LLama.Common;
using LLama.Sampling;
using LLama.Transformers;
using LocalLingo.Models;

namespace LocalLingo.Services.Translation;

/// <summary>内置 llama.cpp 推理（LLamaSharp），直接吃本地 GGUF。</summary>
public sealed class LlamaSharpEngine : ITranslationEngine
{
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private LLamaWeights? _weights;
    private StatelessExecutor? _executor;
    private bool _templateAvailable = true;
    private string _signature = "";
    private AppSettings _settings;

    public LlamaSharpEngine(AppSettings settings) => _settings = settings;

    public bool IsLoaded => _executor != null;

    public string DisplayName => _settings.ModelDisplayName;

    public void UpdateSettings(AppSettings settings) => _settings = settings;

    public async Task EnsureReadyAsync(IProgress<string>? status, CancellationToken cancellationToken)
    {
        var s = _settings;

        if (string.IsNullOrWhiteSpace(s.ModelPath))
        {
            throw new TranslationException("还没有指定 GGUF 模型文件。点右上角齿轮，在「模型文件」里选择本地的 .gguf 模型。");
        }

        if (!File.Exists(s.ModelPath))
        {
            throw new TranslationException($"模型文件不存在：{s.ModelPath}");
        }

        var signature = $"{s.ModelPath}|{s.GpuLayerCount}|{s.ContextSize}|{s.Threads}";
        if (_executor != null && _signature == signature) return;

        await _loadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_executor != null && _signature == signature) return;

            Unload();
            status?.Report("正在加载模型（首次加载可能需要十几秒）…");

            var path = s.ModelPath;
            var gpuLayers = s.GpuLayerCount;
            var contextSize = (uint)s.ContextSize;
            var threads = s.Threads;

            var loaded = await Task.Run(() =>
            {
                NativeBackend.Prepare(gpuLayers);
                TraceBackend(gpuLayers);
                NativeLog.Capture(); // 抓加载期的原生日志，用来核对 GPU 到底有没有真的用上

                var mp = new ModelParams(path)
                {
                    ContextSize = contextSize,
                    GpuLayerCount = gpuLayers,
                    BatchSize = 512
                };
                if (threads > 0) mp.Threads = threads;

                var weights = LLamaWeights.LoadFromFile(mp);
                try
                {
                    NativeLog.Settle(gpuLayers);

                    // 先探测 GGUF 是否自带 chat 模板，再决定怎么构建执行器
                    var hasTemplate = true;
                    try
                    {
                        var transformer = new PromptTemplateTransformer(weights, true);
                        var history = new ChatHistory(new[]
                        {
                            new ChatHistory.Message(AuthorRole.User, "ping")
                        });
                        hasTemplate = !string.IsNullOrWhiteSpace(transformer.HistoryToText(history));
                    }
                    catch
                    {
                        hasTemplate = false;
                    }

                    var cp = new ModelParams(path)
                    {
                        ContextSize = contextSize,
                        GpuLayerCount = gpuLayers,
                        BatchSize = 512
                    };
                    if (threads > 0) cp.Threads = threads;

                    var executor = new StatelessExecutor(weights, cp)
                    {
                        // 模板由我们自己套：SystemMessage 是 init-only，而领域提示词每次请求都可能变，
                        // 锁在构造时就没法切领域了。这里手动套同一个模板，结果和 ApplyTemplate 完全一致。
                        ApplyTemplate = false
                    };

                    return (weights, executor, hasTemplate);
                }
                catch
                {
                    weights.Dispose();
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);

            _weights = loaded.weights;
            _executor = loaded.executor;
            _templateAvailable = loaded.hasTemplate;
            _signature = signature;

            // 权重已经进显存，mmap 读过的模型文件页可以还给系统了（实测能省 400 MB 左右）
            MemoryTrimmer.Trim();

            var backend = string.IsNullOrEmpty(NativeBackend.Label) ? "llama.cpp" : NativeBackend.Label;
            var gpuNote = gpuLayers > 0 && !NativeBackend.IsGpu ? "（GPU 后端不可用，已用 CPU）" : "";

            status?.Report(
                $"模型已就绪 · {backend}{gpuNote} · {_weights.ParameterCount / 1_000_000_000.0:F1}B · " +
                $"{(long)_weights.SizeInBytes / 1024 / 1024} MB");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new TranslationException($"加载模型失败：{ex.GetBaseException().Message}", ex);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public async Task<string> TranslateAsync(string userPrompt, Action<string>? onDelta,
        CancellationToken cancellationToken, int? maxTokensOverride = null, string? systemPrompt = null,
        float? temperatureOverride = null)
    {
        var executor = _executor ?? throw new TranslationException("模型尚未加载完成。");
        var s = _settings;

        var system = string.IsNullOrWhiteSpace(systemPrompt) ? PromptBuilder.SystemPrompt : systemPrompt;
        var prompt = BuildPrompt(system, userPrompt);

        // 多候选是「一次生成、多段输出」，预算按条数放大，否则第 3 条经常被截断；
        // 批量翻译的预算由调用方按段数估好直接传进来
        var maxTokens = maxTokensOverride
                        ?? Math.Min(8192, s.MaxTokens * TranslationService.NormalizeCandidateCount(s.CandidateCount));

        var inferenceParams = new InferenceParams
        {
            MaxTokens = maxTokens,
            AntiPrompts = new List<string> { "<|im_end|>", "<|eot_id|>", "<|endoftext|>", "</s>", "<|end|>", "<|eot|>" },
            SamplingPipeline = new DefaultSamplingPipeline
            {
                Temperature = temperatureOverride ?? (float)s.Temperature,
                TopP = 0.9f,
                TopK = 40,
                RepeatPenalty = 1.05f
            }
        };

        var builder = new StringBuilder();

        await foreach (var token in executor.InferAsync(prompt, inferenceParams, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            builder.Append(token);
            onDelta?.Invoke(token);
        }

        var text = builder.ToString();
        foreach (var marker in inferenceParams.AntiPrompts)
        {
            text = text.Replace(marker, "");
        }

        return Clean(text);
    }

    /// <summary>
    /// 把「系统提示 + 用户提示」套成模型自己的 chat 模板。
    /// 和 StatelessExecutor.ApplyTemplate 内部做的事逐字一致（同一个 llama_chat_apply_template，
    /// 同样加 assistant 前缀），区别只是系统提示可以在每次请求时换——切领域不用重载模型。
    /// 模型没有可用模板（或套模板失败）时退回纯文本拼接。
    /// </summary>
    private string BuildPrompt(string system, string userPrompt)
    {
        if (!_templateAvailable || _weights == null) return PromptBuilder.RawPrompt(userPrompt, system);

        try
        {
            var template = new LLamaTemplate(_weights.NativeHandle) { AddAssistant = true };
            template.Add("system", system);
            template.Add("user", userPrompt);

            var text = PromptTemplateTransformer.ToModelPrompt(template);
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        catch
        {
            // 模板套不出来就当没有模板，别把整次翻译拖下水
        }

        return PromptBuilder.RawPrompt(userPrompt, system);
    }

    private static string Clean(string text)
    {
        var t = text.Trim();

        foreach (var prefix in new[] { "译文：", "译文:", "Translation:", "translation:" })
        {
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                t = t[prefix.Length..].Trim();
                break;
            }
        }

        return t;
    }

    public void Unload()
    {
        try
        {
            _executor?.Context?.Dispose();
        }
        catch
        {
            // ignored
        }

        _executor = null;

        try
        {
            _weights?.Dispose();
        }
        catch
        {
            // ignored
        }

        _weights = null;
        _signature = "";
    }

    public void Dispose() => Unload();

    /// <summary>
    /// 原生初始化前的现场快照。llama_backend_init 出事是 0xC0000005，走不到托管异常处理，
    /// 进程直接没——只能事前把「这次用哪份库」落盘，崩完看 backend.log 就知道走到哪一步。
    /// </summary>
    private static void TraceBackend(int gpuLayers)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);
            File.AppendAllText(
                Path.Combine(SettingsService.DataDirectory, "backend.log"),
                $"[{DateTime.Now:HH:mm:ss}] GPU 层数={gpuLayers} · 后端={NativeBackend.Label} · " +
                $"库={NativeBackend.LibraryPath}{Environment.NewLine}" +
                $"    CPU: {NativeBackend.CpuFeatures}{Environment.NewLine}");
        }
        catch
        {
            // 记不上就算了，别影响主流程
        }
    }
}
