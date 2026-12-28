using System.Text.Json.Serialization;

namespace LocalLingo.Services.Api;

/// <summary>单段翻译请求。字段都可空，缺省时按设置里的语言对与「自动识别」走。</summary>
public sealed class TranslateRequest
{
    public string? Text { get; set; }
    public string? Source { get; set; }
    public string? Target { get; set; }

    /// <summary>领域 Id（设置里那一列），缺省 / 失效时用当前领域。</summary>
    public string? Domain { get; set; }
}

/// <summary>批量翻译请求。segments 的顺序就是返回值的顺序，空串原样留在原位。</summary>
public sealed class BatchRequest
{
    public List<string>? Segments { get; set; }
    public string? Source { get; set; }
    public string? Target { get; set; }
    public string? Domain { get; set; }
}

/// <summary>领域摘要：扩展下拉里显示的就是这两个字段。</summary>
public sealed record DomainInfo(string Id, string Name);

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
    string Target,
    string Domain,
    IReadOnlyList<DomainInfo> Domains);

/// <summary>单段翻译响应。GlossaryHits 是命中术语库的条数（整句命中记 1；0 表示没用到术语库）。</summary>
public sealed record TranslateResponse(
    string Text,
    string Source,
    string Target,
    StatsResponse Stats,
    int GlossaryHits);

/// <summary>批量翻译响应。GlossaryHits 是本批命中术语库的段落 / 术语条数。</summary>
public sealed record BatchResponse(
    IReadOnlyList<string> Translations,
    string Source,
    string Target,
    StatsResponse Stats,
    bool Degraded,
    int GlossaryHits);

public sealed record ErrorResponse(string Error, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hint = null);
