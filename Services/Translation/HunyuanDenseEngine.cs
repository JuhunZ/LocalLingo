using System.IO;
using Sdcb.HyMT2Sharp.Model;
using LocalLingo.Models;

namespace LocalLingo.Services.Translation;

/// <summary>
/// 备用内置引擎：Sdcb.HyMT2Sharp —— 纯 C# 的混元 Hy-MT2 / Hy-MT3（hunyuan-dense）实现，
/// 直接吃本地 GGUF，不经过 llama.cpp，也没有原生库要预加载。
/// 只支持 hunyuan-dense 架构的 GGUF；别的模型（Qwen / Llama 之类）走 <see cref="LlamaSharpEngine"/>。
/// </summary>
public sealed class HunyuanDenseEngine : ITranslationEngine
{
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private HunyuanDenseModel? _model;
    private string _signature = "";
    private string _backendLabel = "CPU";
    private AppSettings _settings;

    public HunyuanDenseEngine(AppSettings settings) => _settings = settings;

    public bool IsLoaded => _model != null;

    public string DisplayName => _settings.ModelDisplayName;

    /// <summary>实际生效的后端，例如 "Vulkan GPU" / "CPU"。</summary>
    public string BackendLabel => _backendLabel;

    public void UpdateSettings(AppSettings settings) => _settings = settings;

    /// <summary>本机有没有可用的 GPU 后端（Vulkan）。没有的话设置里只需要显示 CPU。</summary>
    public static bool IsGpuAvailable => Backends.VulkanAvailable;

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

        // 后端 / 线程都只在加载时生效，改了就得重载
        var signature = $"{s.ModelPath}|{s.ComputeBackend}|{s.Threads}";
        if (_model != null && _signature == signature) return;

        await _loadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_model != null && _signature == signature) return;

            Unload();
            status?.Report("正在加载模型…");

            var path = s.ModelPath;
            var preference = s.ComputeBackend;
            var threads = Math.Max(0, s.Threads);

            var loaded = await Task.Run(() =>
            {
                var device = Backends.Create(preference);

                try
                {
                    // 后端实例交给模型：构造失败时它负责释放，成功了归它管到 Dispose
                    var m = new HunyuanDenseModel(path, threads, KvCacheConfig.Memory, device);
                    return (Model: m, Label: Backends.Label(device), Note: "");
                }
                catch (Exception ex) when (device is not null && IsAuto(preference) && ex is not NotSupportedException)
                {
                    // 自动模式下显存不够 / 驱动不认就不折腾了，直接退回 CPU
                    var m = new HunyuanDenseModel(path, threads, KvCacheConfig.Memory, null);
                    return (Model: m, Label: "CPU", Note: "（GPU 加载失败，已退回 CPU）");
                }
            }, cancellationToken).ConfigureAwait(false);

            _model = loaded.Model;
            _signature = signature;
            _backendLabel = loaded.Label;

            // 这里故意不做 MemoryTrimmer.Trim()：HyMT2Sharp 把权重读进自己的 NativeBuffer，
            // trim 会把这几 GB 私有页刷进页面文件，下一次推理再一页页读回来，得不偿失。

            var sizeMb = new FileInfo(path).Length / 1024 / 1024;
            var fellBack = !string.Equals(preference, "cpu", StringComparison.OrdinalIgnoreCase)
                           && string.Equals(_backendLabel, "CPU", StringComparison.Ordinal);

            status?.Report(
                $"模型已就绪 · {_backendLabel}{loaded.Note}" +
                $"{(fellBack && loaded.Note.Length == 0 ? "（没找到可用的 Vulkan 设备）" : "")} · " +
                $"{loaded.Model.Config.NumLayers} 层 · {sizeMb} MB");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NotSupportedException ex)
        {
            throw new TranslationException(
                "这个 GGUF 不是混元的 hunyuan-dense 架构，混元引擎跑不了它。" +
                "这个模型请用「内置 GGUF」（llama.cpp），或者换成 Hy-MT2 / Hy-MT3 的 GGUF。" +
                $"（原始报错：{ex.Message}）", ex);
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;

            // 显存不够是最常见的失败，直接把该怎么办写进去
            if (message.Contains("OutOfDeviceMemory", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("OutOfMemory", StringComparison.OrdinalIgnoreCase))
            {
                throw new TranslationException(
                    "显存不够，模型塞不进显卡。把「计算后端」改成「仅 CPU」，或者换小一点的量化（1.8B / 2Bit 约 570 MB）。",
                    ex);
            }

            throw new TranslationException($"加载模型失败：{message}", ex);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public async Task<string> TranslateAsync(string userPrompt, Action<string>? onDelta,
        CancellationToken cancellationToken)
    {
        var model = _model ?? throw new TranslationException("模型尚未加载完成。");
        var s = _settings;

        var maxTokens = Math.Clamp(s.MaxTokens, 32, 8192);

        var sampling = new SamplingParams
        {
            Temperature = (float)s.Temperature,
            TopK = 40,
            TopP = 0.9f,
            // 翻译任务不做重复惩罚：数字、标点、并列项本来就会重复
            RepeatPenalty = 1f
        };

        // 推理本身是同步的（CPU 内核 / Vulkan 命令缓冲），丢到线程池里跑，别堵 UI
        return await Task.Run(
            () => Generate(model, userPrompt, sampling, maxTokens, onDelta, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static string Generate(HunyuanDenseModel model, string userPrompt, SamplingParams sampling,
        int maxTokens, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        // 官方的 hunyuan-dense 模板会自己加 BOS 和 <｜hy_User｜> 标记，这里只给内容
        var prompt = model.Tokenizer.Encode(
            ChatTemplate.RenderHunyuanDense(new[] { new ChatMessage("user", userPrompt) }));

        var completed = false;

        try
        {
            // 温度接近 0 就当贪心处理（翻译任务要的就是确定性）
            var sampler = sampling.Temperature < 0.05f ? null : new Sampler(sampling);

            // 上一轮留下的 KV 能复用前缀就复用，只把尾巴重新 prefill
            var alignment = model.AlignPrompt(prompt);
            var logits = model.Forward(alignment.Suffix);

            var generated = new List<int>(Math.Min(maxTokens, 512));
            var visible = "";

            while (generated.Count < maxTokens)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var token = sampler is null ? Sampler.ArgMax(logits) : sampler.Sample(logits);
                if (model.Tokenizer.IsStop(token)) break;

                generated.Add(token);

                // 末尾的 U+FFFD 说明一个 UTF-8 字符被切在两个 token 中间，等下一个 token 再拼
                var next = model.Tokenizer.DecodeVisible(generated).TrimEnd('\uFFFD');

                if (!next.StartsWith(visible, StringComparison.Ordinal))
                {
                    // 可见文本理应只增不减；真回退了就以新的为准，别把已经播出去的字再播一遍
                    continue;
                }

                // 有的量化模型（实测 Hy-MT2-7B）不吐 EOG，而是把 <|eos|>、<｜hy_User｜> 当普通文字写出来，
                // 然后自顾自接着"下一轮"。IsStop 只拦 token，这里按文本切一刀。
                var cut = StopMarkerIndex(next);

                // 标记可能被拆在几个 token 里，尾巴只要还是标记的前缀就先攥着不放
                var limit = cut >= 0 ? cut : SafeEmitLength(next);

                if (limit > visible.Length)
                {
                    onDelta?.Invoke(next[visible.Length..limit]);
                    visible = next[..limit];
                }

                if (cut >= 0) break;

                logits = model.Forward(new[] { token });
            }

            completed = true;
            return Clean(visible);
        }
        finally
        {
            // 取消 / 出错时不能留下半截 KV；成功时按策略决定保留还是归零
            if (!completed || !model.CacheConfig.KeepFlatCache)
            {
                model.EndRequest();
            }
        }
    }

    /// <summary>模型把结束 / 换轮标记当普通文字输出时，返回最早出现的标记位置；没有则 -1。</summary>
    private static int StopMarkerIndex(string text)
    {
        var cut = -1;

        foreach (var marker in StopMarkers)
        {
            var at = text.IndexOf(marker, StringComparison.Ordinal);
            if (at >= 0 && (cut < 0 || at < cut)) cut = at;
        }

        return cut;
    }

    /// <summary>
    /// 可以安全播出去的长度：如果结尾正好是某个标记的开头，就先别播，
    /// 等下一个 token 到了再看它是标记还是正文字（避免把 "<｜hy_Us" 这种半截播给用户）。
    /// </summary>
    private static int SafeEmitLength(string text)
    {
        var keep = text.Length;

        foreach (var marker in StopMarkers)
        {
            var max = Math.Min(marker.Length - 1, text.Length);
            for (var len = max; len > 0; len--)
            {
                if (text.AsSpan(text.Length - len).SequenceEqual(marker.AsSpan(0, len)))
                {
                    var start = text.Length - len;
                    if (start < keep) keep = start;
                    break;
                }
            }
        }

        return keep;
    }

    private static readonly string[] StopMarkers =
    {
        // 带尖括号和不带尖括号两种写法都见过（模型有时只吐出标记的一半）
        "｜hy_User｜", "｜hy_End｜", "｜hy_place▁holder▁no▁2｜>",
        "<|eos|>", "<|im_end|>", "<|eot_id|>", "<|endoftext|>", "</s>"
    };

    private static bool IsAuto(string preference) =>
        string.IsNullOrWhiteSpace(preference) || preference.Equals("auto", StringComparison.OrdinalIgnoreCase);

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
            _model?.Dispose();
        }
        catch
        {
            // ignored
        }

        _model = null;
        _signature = "";
    }

    public void Dispose() => Unload();
}
