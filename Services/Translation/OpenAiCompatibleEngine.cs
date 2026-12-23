using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalLingo.Models;

namespace LocalLingo.Services.Translation;

/// <summary>OpenAI 兼容接口（llama-server / Ollama / LM Studio / vLLM）。</summary>
public sealed class OpenAiCompatibleEngine : ITranslationEngine
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private AppSettings _settings;

    public OpenAiCompatibleEngine(AppSettings settings) => _settings = settings;

    public void UpdateSettings(AppSettings settings) => _settings = settings;

    public bool IsLoaded => true;

    public string DisplayName => _settings.ServerModel;

    public Task EnsureReadyAsync(IProgress<string>? status, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.ServerUrl))
        {
            throw new TranslationException("还没有配置接口地址（例如 http://127.0.0.1:8080/v1/chat/completions）。");
        }

        return Task.CompletedTask;
    }

    public async Task<string> TranslateAsync(string userPrompt, Action<string>? onDelta,
        CancellationToken cancellationToken, int? maxTokensOverride = null, string? systemPrompt = null,
        float? temperatureOverride = null)
    {
        var s = _settings;

        // 多候选和本地模式一样是一次生成多条，token 预算按条数放大；
        // 批量翻译由调用方按段数估好直接传进来
        var maxTokens = maxTokensOverride
                        ?? Math.Min(8192, s.MaxTokens * TranslationService.NormalizeCandidateCount(s.CandidateCount));

        var system = string.IsNullOrWhiteSpace(systemPrompt) ? PromptBuilder.SystemPrompt : systemPrompt;

        var payload = new
        {
            model = s.ServerModel,
            stream = true,
            temperature = temperatureOverride ?? s.Temperature,
            max_tokens = maxTokens,
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = userPrompt }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, s.ServerUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(s.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.ApiKey);
        }

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new TranslationException($"接口返回 {(int)response.StatusCode}：{Shorten(body, 300)}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var result = new StringBuilder();
        var raw = new StringBuilder();
        var sawSse = false;

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            raw.AppendLine(line);

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;

            sawSse = true;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data is "[DONE]" or "DONE") break;

            try
            {
                using var doc = JsonDocument.Parse(data);
                var delta = doc.RootElement.GetProperty("choices")[0].GetProperty("delta");
                if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    var piece = content.GetString() ?? "";
                    if (piece.Length == 0) continue;
                    result.Append(piece);
                    onDelta?.Invoke(piece);
                }
            }
            catch (Exception)
            {
                // 单行解析失败就跳过，不影响整体
            }
        }

        // 服务端没走 SSE 时按普通 JSON 解析
        if (!sawSse || result.Length == 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.ToString());
                var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content")
                    .GetString() ?? "";
                if (text.Length > 0)
                {
                    result.Clear();
                    result.Append(text);
                    onDelta?.Invoke(text);
                }
            }
            catch (Exception)
            {
                if (result.Length == 0)
                {
                    throw new TranslationException($"接口返回内容无法解析：{Shorten(raw.ToString(), 300)}");
                }
            }
        }

        return result.ToString().Trim();
    }

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    public void Unload()
    {
        // HTTP 模式无需卸载
    }

    public void Dispose() => Unload();
}
