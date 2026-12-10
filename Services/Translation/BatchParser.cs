using System.Text;
using System.Text.RegularExpressions;

namespace LocalLingo.Services.Translation;

/// <summary>
/// 把批量翻译的原始输出按 [n] 编号拆回段落。
/// 模型偶尔会漏段、并段或者换一种编号写法，这里只做「要么完整对齐、要么报失败」，
/// 让调用方整体降级成逐段翻译，而不是把错位的译文贴到错的段落上。
/// </summary>
public static partial class BatchParser
{
    [GeneratedRegex(@"^\s*\[(\d+)\]\s*(.*)$")]
    private static partial Regex BracketLine();

    [GeneratedRegex(@"^\s*(\d+)[.)、]\s+(.*)$")]
    private static partial Regex NumberLine();

    /// <summary>
    /// 解析成按 1..expected 排序的译文列表；数量或顺序对不上时返回 null。
    /// 编号行之后的非编号行视为上一段的续行（模型有时会把长段落折行）。
    /// </summary>
    public static IReadOnlyList<string>? Parse(string raw, int expected)
    {
        if (expected <= 0) return Array.Empty<string>();

        var text = Clean(raw);
        var parsed = ParseWith(text, BracketLine(), expected) ?? ParseWith(text, NumberLine(), expected);
        if (parsed == null) return null;

        for (var i = 1; i <= expected; i++)
        {
            if (!parsed.ContainsKey(i) || parsed[i].Length == 0) return null;
        }

        var result = new string[expected];
        for (var i = 0; i < expected; i++) result[i] = parsed[i + 1].ToString().Trim();
        return result;
    }

    private static Dictionary<int, StringBuilder>? ParseWith(string text, Regex pattern, int expected)
    {
        var found = new Dictionary<int, StringBuilder>();

        StringBuilder? current = null;
        var currentIndex = 0;

        foreach (var line in text.Split('\n'))
        {
            var match = pattern.Match(line);
            if (match.Success)
            {
                currentIndex = int.Parse(match.Groups[1].Value);
                if (currentIndex < 1 || currentIndex > expected) return null;
                if (found.ContainsKey(currentIndex)) return null; // 编号重复，判定为不可信

                current = new StringBuilder(match.Groups[2].Value.Trim());
                found[currentIndex] = current;
                continue;
            }

            if (current == null) continue; // 编号之前的寒暄直接丢掉

            var continuation = line.Trim();
            if (continuation.Length == 0) continue;
            if (current.Length > 0) current.Append(' ');
            current.Append(continuation);
        }

        return found.Count == 0 ? null : found;
    }

    /// <summary>去掉包裹整段的引号、代码块围栏和零宽字符。</summary>
    private static string Clean(string raw)
    {
        var text = raw.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\u200b", "").Trim();

        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstBreak = text.IndexOf('\n');
            if (firstBreak > 0) text = text[(firstBreak + 1)..];
            if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
        }

        return text.Trim();
    }
}
