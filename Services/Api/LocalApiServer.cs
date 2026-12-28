using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalLingo.Models;
using LocalLingo.Services.Translation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LocalLingo.Services.Api;

/// <summary>
/// 给浏览器扩展用的本地 HTTP 接口（只绑回环地址）。
///
/// 用 Kestrel 而不是 HttpListener：HttpListener 走 http.sys，非管理员必须先
/// `netsh http add urlacl` 预留，否则开机自启（普通权限）一启动就 Access denied；
/// Kestrel 是纯 socket 绑定，不需要 ACL、不需要提权。
///
/// 客户端断开（fetch abort / 关标签页）会触发 <see cref="HttpContext.RequestAborted"/>，
/// 直接串到推理的 CancellationToken，所以扩展侧「取消」就是 abort 请求，服务端不用额外接口。
/// </summary>
public sealed class LocalApiServer
{
    private const int MaxTextLength = 8000;
    private const int MaxBatchChars = 12000;

    private readonly Func<AppSettings> _settings;
    private readonly TranslationService _translator;
    private readonly string _version;

    private WebApplication? _app;

    public LocalApiServer(Func<AppSettings> settings, TranslationService translator)
    {
        _settings = settings;
        _translator = translator;
        _version = typeof(LocalApiServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    public bool IsRunning => _app != null;

    /// <summary>正在监听的端口，没起来时是 0。</summary>
    public int Port { get; private set; }

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>启动（异步落地，不阻塞调用方——调用方通常是 UI 线程）。</summary>
    public void Start() => _ = Task.Run(StartAsync);

    /// <summary>设置里改了开关 / 端口时调用：没变就什么都不做。</summary>
    public void Reconfigure()
    {
        var settings = _settings();

        if (!settings.ApiEnabled)
        {
            if (_app != null) _ = Task.Run(StopAsync);
            return;
        }

        if (_app != null && Port == settings.ApiPort) return;

        _ = Task.Run(async () =>
        {
            await StopAsync().ConfigureAwait(false);
            await StartAsync().ConfigureAwait(false);
        });
    }

    public async Task StartAsync()
    {
        var settings = _settings();
        if (!settings.ApiEnabled || _app != null) return;

        WebApplication? app = null;

        try
        {
            // Build 也要包在 try 里：缺 ASP.NET Core 运行时的时候这里就会抛
            // （TypeLoadException / FileNotFound），漏在 try 外面就成了静默的未观察任务异常，
            // 现象是「程序在跑、端口没监听、error.log 什么都没有」
            app = Build(settings);
            await app.StartAsync().ConfigureAwait(false);
            _app = app;
            Port = settings.ApiPort;
        }
        catch (Exception ex)
        {
            Port = 0;
            if (app != null) await SafeDisposeAsync(app).ConfigureAwait(false);
            App.LogError($"本地接口启动失败（端口 {settings.ApiPort}）", ex);
        }
    }

    public async Task StopAsync()
    {
        var app = _app;
        _app = null;
        Port = 0;

        if (app == null) return;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // 已经在关了，忽略
        }

        await SafeDisposeAsync(app).ConfigureAwait(false);
    }

    /// <summary>退出时用：给个上限，不让关不掉的监听拖住进程。</summary>
    public void Stop() => Task.Run(StopAsync).Wait(TimeSpan.FromSeconds(2));

    private static async Task SafeDisposeAsync(WebApplication app)
    {
        try
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }
    }

    private WebApplication Build(AppSettings settings)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            // 只绑 IPv4 回环。绝不用 0.0.0.0 / ListenAnyIP —— 那等于把接口开到局域网。
            options.Listen(IPAddress.Loopback, settings.ApiPort);
            options.Limits.MaxRequestBodySize = 1 << 20;
            options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
        });

        var app = builder.Build();

        app.Use(GuardAsync);

        app.MapGet("/", () => Results.Text("LocalLingo local API · GET /v1/health", "text/plain; charset=utf-8"));

        app.MapGet("/v1/health", (HttpContext ctx) =>
        {
            var s = _settings();
            return Results.Json(new HealthResponse(
                "LocalLingo",
                _version,
                s.Engine.ToString(),
                s.ModelDisplayName,
                string.IsNullOrEmpty(NativeBackend.Label) ? "unknown" : NativeBackend.Label,
                _translator.IsModelLoaded,
                Port,
                s.SourceLanguage,
                s.TargetLanguage,
                s.ActiveDomain.Id,
                s.Domains.Select(d => new DomainInfo(d.Id, d.Name)).ToList()));
        });

        app.MapPost("/v1/translate", (Func<HttpContext, Task<IResult>>)HandleTranslateAsync);
        app.MapPost("/v1/translate/batch", (Func<HttpContext, Task<IResult>>)HandleBatchAsync);

        return app;
    }

    // ================= 中间件：CORS + 令牌 =================

    private async Task GuardAsync(HttpContext ctx, Func<Task> next)
    {
        AddCors(ctx);

        // 扩展首次安装时靠预检确认「本机服务在不在」，这一步不需要令牌
        if (HttpMethods.IsOptions(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var expected = _settings().ApiToken;
        if (!string.IsNullOrEmpty(expected) &&
            !TokenEquals(ctx.Request.Headers["X-LocalLingo-Token"].ToString(), expected))
        {
            await WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized,
                "unauthorized", "缺少或错误的 X-LocalLingo-Token，令牌在 LocalLingo 设置 → 浏览器接口里复制").ConfigureAwait(false);
            return;
        }

        try
        {
            await next().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // 扩展主动取消或页面关掉了，什么都不用回
        }
        catch (TranslationException ex)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, ex.Message, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            App.LogError("本地接口处理请求失败", ex);
            await WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, ex.GetBaseException().Message, null)
                .ConfigureAwait(false);
        }
    }

    private static void AddCors(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Length == 0) return;

        // 只给扩展自己（和本机调试页）回 CORS 头。
        // 普通网页的 Origin 一律不回——配合令牌，页面上随便一段 JS 就别想白嫖本机模型。
        var allowed = origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                      || origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)
                      || origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase);
        if (!allowed) return;

        ctx.Response.Headers["Access-Control-Allow-Origin"] = origin;
        ctx.Response.Headers["Vary"] = "Origin";
        ctx.Response.Headers["Access-Control-Allow-Headers"] = "content-type, x-locallingo-token";
        ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        ctx.Response.Headers["Access-Control-Max-Age"] = "600";
    }

    private static bool TokenEquals(string actual, string expected)
    {
        if (string.IsNullOrEmpty(actual)) return false;

        var a = Encoding.UTF8.GetBytes(actual);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    // ================= 端点 =================

    private async Task<IResult> HandleTranslateAsync(HttpContext ctx)
    {
        var settings = _settings();

        TranslateRequest? request;
        try
        {
            request = await ctx.Request.ReadFromJsonAsync<TranslateRequest>(ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return JsonError(StatusCodes.Status400BadRequest, "invalid json");
        }

        var text = request?.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return JsonError(StatusCodes.Status400BadRequest, "text 不能为空");
        }

        if (text.Length > MaxTextLength)
        {
            return JsonError(StatusCodes.Status413PayloadTooLarge, $"text 超过 {MaxTextLength} 字符，请分段");
        }

        var result = await _translator.TranslateAsync(
            text,
            Normalize(request!.Source, settings.SourceLanguage),
            Normalize(request.Target, settings.TargetLanguage),
            null, null, ctx.RequestAborted, candidateCount: 1,
            domainId: settings.DomainFor(request.Domain).Id).ConfigureAwait(false);

        return Results.Json(new TranslateResponse(result.Text, result.SourceLanguage, result.TargetLanguage,
            StatsResponse.From(result.Stats), result.GlossaryHitCount));
    }

    private async Task<IResult> HandleBatchAsync(HttpContext ctx)
    {
        var settings = _settings();

        BatchRequest? request;
        try
        {
            request = await ctx.Request.ReadFromJsonAsync<BatchRequest>(ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return JsonError(StatusCodes.Status400BadRequest, "invalid json");
        }

        var segments = request?.Segments;
        if (segments == null || segments.Count == 0)
        {
            return JsonError(StatusCodes.Status400BadRequest, "segments 不能为空");
        }

        if (segments.Count > TranslationService.MaxBatchSegments)
        {
            return JsonError(StatusCodes.Status400BadRequest,
                $"单批最多 {TranslationService.MaxBatchSegments} 段，请拆批");
        }

        // 空串 / 纯空白段落原样留在原位，不参与翻译——批量 prompt 的编号必须连续，
        // 塞空段会让模型对齐错位
        var indexes = new List<int>(segments.Count);
        var texts = new List<string>(segments.Count);
        var totalChars = 0;

        for (var i = 0; i < segments.Count; i++)
        {
            var text = segments[i]?.Trim();
            if (string.IsNullOrEmpty(text)) continue;

            totalChars += text.Length;
            indexes.Add(i);
            texts.Add(text);
        }

        if (totalChars > MaxBatchChars)
        {
            return JsonError(StatusCodes.Status413PayloadTooLarge, $"单批总字符数超过 {MaxBatchChars}，请拆批");
        }

        var result = await _translator.TranslateBatchAsync(
            texts,
            Normalize(request!.Source, settings.SourceLanguage),
            Normalize(request.Target, settings.TargetLanguage),
            null, ctx.RequestAborted,
            settings.DomainFor(request.Domain).Id).ConfigureAwait(false);

        var output = new string[segments.Count];
        Array.Fill(output, "");
        for (var i = 0; i < indexes.Count && i < result.Translations.Count; i++)
        {
            output[indexes[i]] = result.Translations[i];
        }

        return Results.Json(new BatchResponse(output, result.SourceLanguage, result.TargetLanguage,
            StatsResponse.From(result.Stats), result.Degraded, result.GlossaryHits));
    }

    private static string Normalize(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static IResult JsonError(int status, string error, string? hint = null) =>
        Results.Json(new ErrorResponse(error, hint), statusCode: status);

    private static async Task WriteErrorAsync(HttpContext ctx, int status, string error, string? hint)
    {
        if (ctx.Response.HasStarted) return;

        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new ErrorResponse(error, hint)).ConfigureAwait(false);
    }
}
