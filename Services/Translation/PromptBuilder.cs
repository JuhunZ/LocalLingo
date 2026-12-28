namespace LocalLingo.Services.Translation;

using System.Text;
using LocalLingo.Models;

public static class PromptBuilder
{
    /// <summary>固定的系统提示：只输出译文。</summary>
    public const string SystemPrompt =
        "You are a professional translation engine. Translate faithfully, keep the original meaning, tone, " +
        "line breaks and formatting. Output only the translation, without any explanation, notes or quotes.";

    /// <summary>混元 MT 系列使用这个格式最稳：指令 + 原文。</summary>
    public static string UserPrompt(string targetPromptName, string text) =>
        $"Translate the following segment into {targetPromptName}, without additional explanation.\n\n{text}";

    /// <summary>
    /// 多候选版本：在同一个回答里要求编号列表（1. 2. 3.），由 <see cref="CandidateParser"/> 拆开。
    /// 只生成一次，耗时只随输出长度增加，不是把同一次推理跑 N 遍。
    /// </summary>
    public static string UserPrompt(string targetPromptName, string text, int candidates)
    {
        if (candidates <= 1) return UserPrompt(targetPromptName, text);

        // 采用混元 MT 官方「个性化偏好」模板的结构：先原文、后任务列表、最后一行才下翻译指令。
        // 之前把多候选要求写成一大段英文指令放在原文前面，专用 MT 模型遇到短文本时
        // 会把指令本身当正文翻译/改写（输出「Translate it into English in a way that...」）。
        //
        // 两个针对长文本的要点：
        // 1. 任务列表用「- 」而不是「1. 2. 3.」：编号和期望的译文编号列表同形，模型容易把
        //    任务列表的编号当成输出骨架，进而把长原文按段落切成 N 块分别编号输出。
        // 2. 不再要求「one translation per line」：多段落原文根本不可能压进一行。明确每个
        //    编号项都是整篇原文从头到尾的完整译文、保留原有段落和换行，避免模型把「N 条」
        //    理解成「N 段」。
        return
            $"[Source Text]\n{text}\n" +
            "[Translation Tasks]\n" +
            $"- Give {candidates} translations of the entire [Source Text] with different wording.\n" +
            "- Each numbered item must translate the whole [Source Text] from its first sentence to its last sentence, including every paragraph, keeping its original meaning, tone, line breaks and formatting. Never split the [Source Text] between numbered items.\n" +
            $"- Put the translations in a numbered list from 1. to {candidates}., one complete translation per number.\n" +
            "- Output only the translations, without any explanation, notes or quotes.\n" +
            $"- Translate the [Source Text] into {targetPromptName}.";
    }

    /// <summary>提示词指令的特征词：输出里出现这些、而原文里没有，说明模型把指令当正文了。</summary>
    private static readonly string[] PromptLeakMarkers =
    {
        "original meaning", "different wording", "different ways", "different translations",
        "numbered list", "additional explanation", "translate the following", "following segment",
        "translation per number", "explanation, notes", "no explanations",
        "translate the [source text]", "the entire [source text]", "the whole [source text]",
        "[source text]", "[translation tasks]", "line breaks and formatting",
        "原文的意思", "保留原意", "不同的措辞", "不同措辞", "编号列表", "额外解释",
        "以下段落", "翻译以下", "每条一行", "完整译文", "只输出译文", "不要任何解释"
    };

    /// <summary>
    /// 判断输出是不是把提示词指令本身改写/翻译出来了。专用翻译模型（如 Hy-MT2）
    /// 遇到「多候选」这类长指令时偶发把指令当正文，只认指令里有、原文里没有的特征词，
    /// 避免用户原文本来就包含这些词时误判。
    /// </summary>
    public static bool LooksLikePromptLeak(string output, string source)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;

        foreach (var marker in PromptLeakMarkers)
        {
            if (output.Contains(marker, StringComparison.OrdinalIgnoreCase) &&
                !source.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 实际使用的系统提示：基础提示 + 领域指令 + 术语表。
    /// 领域指令里 <c>{source}</c> / <c>{target}</c> 换成语言英文名，方便用户写「把 {source} 译成 {target} 时…」。
    /// 没有领域（或提示词为空）时就是原来的 <see cref="SystemPrompt"/>，行为完全不变；
    /// 术语表只在传入非空时追加，没有命中术语的请求和以前一模一样。
    /// </summary>
    public static string SystemPromptFor(TranslationDomain? domain, string sourceName = "auto", string targetName = "",
        IReadOnlyList<GlossaryMatch>? glossary = null)
    {
        var prompt = SystemPrompt;

        if (domain is not null && !string.IsNullOrWhiteSpace(domain.Prompt))
        {
            var rules = domain.Prompt
                .Replace("{source}", sourceName, StringComparison.OrdinalIgnoreCase)
                .Replace("{target}", targetName, StringComparison.OrdinalIgnoreCase)
                .Trim();

            if (rules.Length > 0) prompt += "\n\n" + rules;
        }

        if (glossary is { Count: > 0 }) prompt += "\n\n" + GlossaryBlock(glossary);

        return prompt;
    }

    /// <summary>
    /// 术语表段落：告诉模型这些词必须按给定的译法来，不要意译、不要改写。
    /// 只列出原文里实际出现过的术语（由 <see cref="GlossaryMatcher"/> 筛过），长度随命中数线性增长。
    /// </summary>
    public static string GlossaryBlock(IReadOnlyList<GlossaryMatch> terms)
    {
        var sb = new StringBuilder();
        sb.Append("Terminology (mandatory: for each term below, always use the required translation exactly as given, ")
          .Append("instead of any other rendering, and keep it consistent throughout the translation):\n");

        foreach (var term in terms)
        {
            sb.Append("- ").Append(term.Source).Append(" => ").Append(term.Target).Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>模型没有内置 chat 模板时的兜底提示词。</summary>
    public static string RawPrompt(string userPrompt) => $"{SystemPrompt}\n\n{userPrompt}";

    /// <summary>兜底提示词（带领域指令）：系统提示 + 用户提示一起塞进单条文本。</summary>
    public static string RawPrompt(string userPrompt, string? systemPrompt) =>
        string.IsNullOrWhiteSpace(systemPrompt) || systemPrompt == SystemPrompt
            ? RawPrompt(userPrompt)
            : $"{systemPrompt}\n\n{userPrompt}";

    /// <summary>
    /// 网页批量翻译：一次 prompt 里塞多段，按 [n] 编号让模型逐段对齐输出。
    /// 比逐段请求省掉 N-1 次 prefill，也不会把每段的「首字延迟」叠加 N 遍。
    /// 段数不要超过 8 段 / 1200 字符，再大模型容易漏段、段间串味。
    /// </summary>
    public static string BatchPrompt(string targetPromptName, IReadOnlyList<string> segments)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Translate each numbered segment of a web page into {targetPromptName}.");
        sb.AppendLine("Keep the order and the count: exactly one entry per segment, prefixed with the same [n].");
        sb.AppendLine("Never merge, split, reorder or skip segments. Keep the original tone.");
        sb.AppendLine("Output only the numbered translations, no explanations, notes or quotes.");
        sb.AppendLine();

        for (var i = 0; i < segments.Count; i++)
        {
            sb.Append('[').Append(i + 1).Append("] ").Append(segments[i]).Append('\n');
        }

        return sb.ToString().TrimEnd();
    }
}
