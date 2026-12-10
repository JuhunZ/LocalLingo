using System.Text.Json.Serialization;

namespace LocalLingo.Services.Api;

/// <summary>单段翻译请求。字段都可空，缺省时按设置里的语言对与「自动识别」走。</summary>
public sealed class TranslateRequest
{
    public string? Text { get; set; }
    public string? Source { get; set; }
    public string? Target { get; set; }
}

/// <summary>批量翻译请求。segments 的顺序就是返回值的顺序，空串原样留在原位。</summary>
public sealed class BatchRequest
{
    public List<string>? Segments { get; set; }
    public string? Source { get; set; }
    public string? Target { get; set; }
}

public sealed record StatsResponse(long FirstTokenMs, int Tokens, long TotalMs, double TokensPerSecond)
{
    public static StatsResponse From(Translation.TranslationStats stats) =>
        new(stats.FirstTokenMs, stats.Tokens, stats.TotalMs, Math.Round(stats.TokensPerSecond, 1));
}

public sealed record HealthResponse(
    string App,
    string Version,
    string Engine,
    string Model,
    string Backend,
    bool ModelLoaded,
    int Port,
    string Source,
    string Target);

public sealed record TranslateResponse(
    string Text,
    string Source,
    string Target,
    StatsResponse Stats);

public sealed record BatchResponse(
    IReadOnlyList<string> Translations,
    string Source,
    string Target,
    StatsResponse Stats,
    bool Degraded);

public sealed record ErrorResponse(string Error, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hint = null);
