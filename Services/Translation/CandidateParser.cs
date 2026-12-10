using System.Text;
using System.Text.RegularExpressions;

namespace LocalLingo.Services.Translation;

/// <summary>
/// 把模型输出的「1. … 2. … 3. …」编号列表拆成多条候选译文。
///
/// 用法：每来一个 token 就 <see cref="Feed"/>，界面只会收到第一个候选的增量文字
/// （其余候选先攒着）；生成结束后调 <see cref="Finish"/> 拿到全部候选。
///
/// 模型没按编号输出时（或者只给了一条），整段就是单个候选——界面不会出现候选切换，
/// 也就是「有候选才显示候选」。
/// </summary>
public sealed class CandidateParser
{
    private const int MaxCandidates = 4;

    /// <summary>编号行：<c>1. </c>、<c>2、</c>、<c>3)</c>、<c>4：</c>，允许 markdown 粗体（<c>**1.**</c>）。</summary>
    private static readonly Regex Boundary = new(
        @"^[ \t*]*([1-9])[ \t*]*(?:[.．:：](?:[ \t]+|\*)|[、)）])[ \t*]*",
        RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>整行只是一个「还没写完的编号」（"2"、"2."、"**2.** "），先别显示。</summary>
    private static readonly Regex PendingNumber = new(
        @"^[ \t*]*([1-9])[ \t*]*(?:[.．:：][ \t*]*|[、)）][ \t*]*)?$",
        RegexOptions.Compiled);

    /// <summary>整行还只有空白 / 星号（编号的前半截），等下一个 token。</summary>
    private static readonly Regex PrefixOnly = new(@"^[ \t*]*$", RegexOptions.Compiled);

    private enum Mode
    {
        /// <summary>第一行还没写完，看不出模型打不打算编号。</summary>
        Unknown,

        /// <summary>没有编号，整段一条。</summary>
        Plain,

        /// <summary>编号列表，按编号切。</summary>
        Numbered
    }

    private readonly Action<string>? _onDelta;
    private readonly StringBuilder _raw = new();

    private Mode _mode;
    private int _plainStart;
    private int _emitted;
    private IReadOnlyList<string>? _cached;

    public CandidateParser(Action<string>? onDelta) => _onDelta = onDelta;

    /// <summary>喂一段流式 token。</summary>
    public void Feed(string piece)
    {
        if (_cached != null || string.IsNullOrEmpty(piece)) return;

        _raw.Append(piece);

        if (_mode == Mode.Unknown)
        {
            _mode = DetectMode();
            if (_mode == Mode.Unknown) return;
        }

        var text = _raw.ToString();

        if (_mode == Mode.Plain)
        {
            Emit(TrimTrailingNewlines(text, _plainStart, text.Length));
            return;
        }

        var bounds = FindBounds(text);
        if (bounds.Count == 0) return;

        var start = bounds[0].ContentStart;
        var end = bounds.Count > 1 ? bounds[1].LineStart : text.Length;

        // 只看到「1.」、还没看到「2.」时，末尾那行可能正在生成编号本身。
        // 先扣住它，否则「2.」会先露在候选一里，等编号完整了又得回退。
        if (bounds.Count == 1 && end > start)
        {
            var lineStart = text.LastIndexOf('\n');
            if (lineStart >= start)
            {
                var tail = text[(lineStart + 1)..];
                var pending = PendingNumber.Match(tail);

                if (PrefixOnly.IsMatch(tail) ||
                    (pending.Success && pending.Groups[1].Value == (bounds.Count + 1).ToString()))
                {
                    end = lineStart;
                }
            }
        }

        Emit(TrimTrailingNewlines(text, start, end));
    }

    /// <summary>生成结束，返回全部候选（至少一条）。可重复调用。</summary>
    public IReadOnlyList<string> Finish()
    {
        if (_cached != null) return _cached;

        var text = _raw.ToString();
        var bounds = FindBounds(text);

        if (bounds.Count == 0)
        {
            _cached = new[] { Clean(text) };
            return _cached;
        }

        var list = new List<string>();

        for (var i = 0; i < bounds.Count; i++)
        {
            var end = i + 1 < bounds.Count ? bounds[i + 1].LineStart : text.Length;
            var piece = Clean(text[bounds[i].ContentStart..end]);
            if (piece.Length > 0) list.Add(piece);
        }

        if (list.Count == 0) list.Add(Clean(text));

        _cached = list;
        return list;
    }

    // ================= 内部 =================

    private void Emit(string display)
    {
        if (display.Length <= _emitted) return;

        var piece = display[_emitted..];
        _emitted = display.Length;
        _onDelta?.Invoke(piece);
    }

    private static string TrimTrailingNewlines(string text, int start, int end)
    {
        while (end > start && text[end - 1] is '\n' or '\r') end--;
        return text[start..end];
    }

    /// <summary>
    /// 判断是不是编号输出：只看已写完的行；一行都还没写完时，看开头是否可能变成「1.」，
    /// 不像就直接按普通文本开始流式（否则单行译文要等生成结束才显示）。
    /// </summary>
    private Mode DetectMode()
    {
        var text = _raw.ToString();
        var index = 0;
        var contentStart = -1;
        var preamble = 0;

        while (index < text.Length)
        {
            var newline = text.IndexOf('\n', index);
            var line = newline < 0 ? text[index..] : text[index..newline];
            var trimmed = line.Trim();
            var partial = newline < 0;

            if (trimmed.Length == 0 || trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (partial) return Mode.Unknown; // 开头还是空的，继续等
                index = newline + 1;
                continue;
            }

            if (contentStart < 0) contentStart = index + (line.Length - line.TrimStart().Length);

            var boundary = Boundary.Match(trimmed);
            if (boundary.Success && boundary.Groups[1].Value == "1") return Mode.Numbered;

            if (partial)
            {
                // 这行可能是编号 / 围栏的前半截，再等等；否则就是普通译文，立刻开始流式
                if (trimmed.StartsWith("`", StringComparison.Ordinal) ||
                    PrefixOnly.IsMatch(trimmed) ||
                    PendingNumber.IsMatch(trimmed))
                {
                    return Mode.Unknown;
                }

                _plainStart = contentStart;
                return Mode.Plain;
            }

            // 「以下是三个版本的翻译：」这类引导语先跳过，后面可能接着编号列表
            if (preamble < 2 && LooksLikePreamble(trimmed))
            {
                preamble++;
                index = newline + 1;
                continue;
            }

            _plainStart = contentStart;
            return Mode.Plain;
        }

        return Mode.Unknown;
    }

    private static bool LooksLikePreamble(string line) =>
        line.Length <= 80 && (line.EndsWith(':') || line.EndsWith('：'));

    private static List<(int LineStart, int ContentStart)> FindBounds(string text)
    {
        var bounds = new List<(int LineStart, int ContentStart)>();
        var expected = 1;

        foreach (Match match in Boundary.Matches(text))
        {
            if (bounds.Count >= MaxCandidates) break;

            // 只按 1、2、3… 的顺序切；跳号 / 乱序都当成普通文本，不硬拆
            if (match.Groups[1].Value[0] - '0' != expected) continue;

            bounds.Add((match.Index, match.Index + match.Length));
            expected++;
        }

        return bounds;
    }

    /// <summary>去掉 ``` 围栏残留和首尾空白。</summary>
    private static string Clean(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();

        while (lines.Count > 0 && (lines[^1].Trim().Length == 0 ||
                                   lines[^1].TrimStart().StartsWith("```", StringComparison.Ordinal)))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        while (lines.Count > 0 && lines[0].TrimStart().StartsWith("```", StringComparison.Ordinal))
        {
            lines.RemoveAt(0);
        }

        return string.Join("\n", lines).Trim();
    }
}
