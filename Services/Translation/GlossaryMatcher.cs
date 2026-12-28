using LocalLingo.Models;

namespace LocalLingo.Services.Translation;

/// <summary>一条命中术语：<see cref="Source"/> 是原文里出现的形式，<see cref="Target"/> 是要使用的译法。</summary>
public sealed record GlossaryMatch(string Source, string Target);

/// <summary>
/// 术语库匹配。只在「当前领域 + 已启用」的术语库里找：
///   1. <see cref="Exact"/>：整段原文就是某个术语（或它的译文），直接返回预设译文，连模型都不用跑；
///   2. <see cref="Matches"/>：原文里包含的术语，按「原文里出现的那一侧 → 另一侧」交给提示词。
/// 条目方向不写死：原文里出现 Source 就用 Target，只出现 Target 就用 Source，
/// 所以中英互译两个方向共用同一份术语库。
/// </summary>
public static class GlossaryMatcher
{
    /// <summary>一次请求最多注入多少条术语，防止术语表把提示词撑爆、拖慢首字。</summary>
    public const int MaxPromptTerms = 32;

    /// <summary>整段原文与某个术语完全一致（忽略大小写与多余空白）时返回预设译法。</summary>
    public static GlossaryMatch? Exact(IReadOnlyList<Glossary> glossaries, string domainId, string text)
    {
        var normalized = NormalizeSpace(text);
        if (normalized.Length == 0) return null;

        foreach (var glossary in glossaries)
        {
            if (!IsActive(glossary, domainId)) continue;

            foreach (var term in glossary.Terms)
            {
                if (!term.IsUsable) continue;

                var source = NormalizeSpace(term.Source);
                var target = NormalizeSpace(term.Target);
                if (source.Length == 0 || target.Length == 0) continue;

                if (EqualsLoose(normalized, source)) return new GlossaryMatch(term.Source.Trim(), term.Target.Trim());
                if (EqualsLoose(normalized, target)) return new GlossaryMatch(term.Target.Trim(), term.Source.Trim());
            }
        }

        return null;
    }

    /// <summary>原文里包含的术语列表，长词优先，按出现侧 → 另一侧定向，去重后最多 <paramref name="max"/> 条。</summary>
    public static IReadOnlyList<GlossaryMatch> Matches(IReadOnlyList<Glossary> glossaries, string domainId, string text,
        int max = MaxPromptTerms)
    {
        if (string.IsNullOrWhiteSpace(text) || max <= 0) return Array.Empty<GlossaryMatch>();

        var hits = new List<GlossaryMatch>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var glossary in glossaries)
        {
            if (!IsActive(glossary, domainId)) continue;

            foreach (var term in glossary.Terms)
            {
                if (!term.IsUsable) continue;

                var source = term.Source.Trim();
                var target = term.Target.Trim();
                if (source.Equals(target, StringComparison.OrdinalIgnoreCase)) continue;

                // 原文里出现哪一侧，就把那一侧当作「原文术语」
                GlossaryMatch? match = null;
                if (ContainsTerm(text, source)) match = new GlossaryMatch(source, target);
                else if (ContainsTerm(text, target)) match = new GlossaryMatch(target, source);

                if (match == null) continue;
                if (!seen.Add(match.Source)) continue;

                hits.Add(match);
            }
        }

        return hits
            .OrderByDescending(m => m.Source.Length)
            .ThenBy(m => m.Source, StringComparer.Ordinal)
            .Take(max)
            .ToList();
    }

    private static bool IsActive(Glossary glossary, string domainId) =>
        glossary.Enabled &&
        !string.IsNullOrWhiteSpace(domainId) &&
        string.Equals(glossary.DomainId, domainId, StringComparison.Ordinal);

    /// <summary>忽略大小写判断 text 里是否出现 term。拉丁字母/数字开头或结尾的术语要求词边界，避免 API 命中 rapid。</summary>
    public static bool ContainsTerm(string text, string term)
    {
        if (string.IsNullOrEmpty(term) || string.IsNullOrEmpty(text)) return false;

        var start = 0;
        while (start <= text.Length - term.Length)
        {
            var index = text.IndexOf(term, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;

            var beforeOk = index == 0 || !IsAsciiWordChar(term[0]) || !IsAsciiWordChar(text[index - 1]);
            var end = index + term.Length;
            var afterOk = end >= text.Length || !IsAsciiWordChar(term[^1]) || !IsAsciiWordChar(text[end]);

            if (beforeOk && afterOk) return true;
            start = index + 1;
        }

        return false;
    }

    private static bool IsAsciiWordChar(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';

    private static string NormalizeSpace(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var sb = new System.Text.StringBuilder(text.Length);
        var pendingSpace = false;

        foreach (var c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace && sb.Length > 0) sb.Append(' ');
            pendingSpace = false;
            sb.Append(c);
        }

        return sb.ToString();
    }

    private static bool EqualsLoose(string a, string b) =>
        string.Equals(NormalizeSpace(a), NormalizeSpace(b), StringComparison.OrdinalIgnoreCase);
}
