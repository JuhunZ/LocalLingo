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

    /// <summary>没有原文长度可参照时，短于此长度的整段输出不参与分段判定：短句措辞差异大，容易误判。</summary>
    private const int SegmentationMinChars = 120;

    /// <summary>
    /// 二元组重合度低于此值才认为「这些块不是同一篇原文的多种措辞」。
    /// 用 candidates.log 里的真候选实测在 0.37–0.47，模拟的分段输出约 0.18。
    /// </summary>
    private const double SegmentationSimilarity = 0.30;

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

    /// <summary>技术译文里的 ASCII 专名 / 版本号，用来复核是不是「同一篇原文的多种措辞」。</summary>
    private static readonly Regex Anchor = new(
        @"[A-Za-z][A-Za-z0-9._+/-]{2,}|[0-9]{3,}", RegexOptions.Compiled);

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
    private readonly int _expectedCount;
    private readonly int _sourceLength;
    private readonly StringBuilder _raw = new();

    private Mode _mode;
    private int _plainStart;
    private int _emitted;
    private IReadOnlyList<string>? _cached;

    /// <summary>
    /// <see cref="Finish"/> 判定输出是「把原文按段落切给多个编号」而不是「同一篇原文的多种措辞」。
    /// 成立时结果合并成一条完整译文，界面不出现候选切换。
    /// </summary>
    public bool Segmented { get; private set; }

    /// <summary>分段判定成立时那些被合并掉的碎片，供服务层记现场日志。</summary>
    public IReadOnlyList<string>? Segments { get; private set; }

    /// <param name="expectedCount">本次请求要几条候选，编号边界最多切这么多。</param>
    /// <param name="sourceLength">原文字符数，用来判断输出是不是「只有一篇译文的量」。</param>
    public CandidateParser(Action<string>? onDelta, int expectedCount = MaxCandidates, int sourceLength = 0)
    {
        _onDelta = onDelta;
        _expectedCount = Math.Clamp(expectedCount, 1, MaxCandidates);
        _sourceLength = Math.Max(0, sourceLength);
    }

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

        if (list.Count == 0)
        {
            _cached = new[] { Clean(text) };
            return _cached;
        }

        // 专用 MT 模型遇到多段落长文时，会把「N 条候选」理解成「N 段」，
        // 按原文结构把内容切开分别编号。这种输出拼起来才是一篇完整译文，
        // 逐块当候选交给用户等于把文章拆碎——合并回去，宁可少给候选。
        if (LooksLikeSegmentation(list, _sourceLength))
        {
            Segmented = true;
            Segments = list;
            _cached = new[] { string.Join("\n\n", list) };
            return _cached;
        }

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

    private List<(int LineStart, int ContentStart)> FindBounds(string text)
    {
        var bounds = new List<(int LineStart, int ContentStart)>();
        var expected = 1;

        foreach (Match match in Boundary.Matches(text))
        {
            if (bounds.Count >= _expectedCount) break;

            // 只按 1、2、3… 的顺序切；跳号 / 乱序都当成普通文本，不硬拆
            if (match.Groups[1].Value[0] - '0' != expected) continue;

            // 编号列表必须从输出开头开始（前面只允许空行、围栏和两行引导语），
            // 免得译文正文中段的有序列表被当成候选边界。形态实在像时再由分段检测兜底合并。
            if (bounds.Count == 0 && !IsOpeningBoundary(text, match.Index)) continue;

            bounds.Add((match.Index, match.Index + match.Length));
            expected++;
        }

        return bounds;
    }

    /// <summary>第一个编号前面只允许空行、``` 围栏和两行以内的引导语。</summary>
    private static bool IsOpeningBoundary(string text, int index)
    {
        if (index == 0) return true;

        var lines = text[..index].Replace("\r\n", "\n").Split('\n');
        var preamble = 0;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("```", StringComparison.Ordinal)) continue;

            if (preamble < 2 && LooksLikePreamble(trimmed))
            {
                preamble++;
                continue;
            }

            return false;
        }

        return true;
    }

    /// <summary>
    /// 判断拆出的多块是「同一篇原文的多种措辞」还是「把原文按段落切开分别编号」。
    /// 真候选会共享大量字符组合与专有名词，且总长接近 N 篇完整译文；分段块各讲各的一段。
    /// 三道判据依次收窄，尽量只在高置信度时合并。
    /// </summary>
    private static bool LooksLikeSegmentation(IReadOnlyList<string> parts, int sourceLength)
    {
        if (parts.Count < 2) return false;

        var total = 0;
        foreach (var part in parts) total += part.Length;
        if (total < 60) return false;

        var sum = 0.0;
        var pairs = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            for (var j = i + 1; j < parts.Count; j++)
            {
                sum += Similarity(parts[i], parts[j]);
                pairs++;
            }
        }

        var average = pairs == 0 ? 0 : sum / pairs;
        if (average >= SegmentationSimilarity) return false;

        // 最硬的证据：N 条候选各自是整篇原文的完整译文，合起来却还不到一条译文的量，
        // 只能是按段落切开分给了各编号。中文译文通常比英文原文短，0.9 留了余量。
        if (sourceLength > 0 && total < sourceLength * 0.9) return true;

        // 没有原文长度可参照时，短文本不判定，避免措辞差异大的短句候选被合并
        if (total < SegmentationMinChars) return false;

        // 复核：技术类译文里的 ASCII 专名 / 版本号应该出现在每一条真候选里。
        // 只有每条都覆盖大部分专名，才认定不是分段。
        var anchors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
        {
            foreach (Match match in Anchor.Matches(part)) anchors.Add(match.Value);
        }

        if (anchors.Count >= 4)
        {
            var minCoverage = double.MaxValue;
            foreach (var part in parts)
            {
                var covered = anchors.Count(a => part.Contains(a, StringComparison.OrdinalIgnoreCase));
                minCoverage = Math.Min(minCoverage, (double)covered / anchors.Count);
            }

            if (minCoverage > 0.6) return false;
        }

        return true;
    }

    /// <summary>二元组集合的 overlap coefficient（除以较小集合，抗长度差异）。</summary>
    private static double Similarity(string a, string b)
    {
        var left = Bigrams(a);
        var right = Bigrams(b);
        if (left.Count == 0 || right.Count == 0) return 0;

        var shared = 0;
        foreach (var gram in left)
        {
            if (right.Contains(gram)) shared++;
        }

        return (double)shared / Math.Min(left.Count, right.Count);
    }

    /// <summary>取连续两字符的二元组；标点处断开，只保留字母 / 数字 / 汉字。</summary>
    private static HashSet<int> Bigrams(string text)
    {
        var set = new HashSet<int>();
        var prev = '\0';

        foreach (var ch in text)
        {
            if (!char.IsLetterOrDigit(ch))
            {
                prev = '\0';
                continue;
            }

            if (prev != '\0') set.Add((prev << 16) | ch);
            prev = ch;
        }

        return set;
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
