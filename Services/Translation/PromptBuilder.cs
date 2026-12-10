namespace LocalLingo.Services.Translation;

using System.Text;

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

        return
            $"Translate the following segment into {targetPromptName} in {candidates} different ways. " +
            "Each version must keep the original meaning, tone and formatting, but use different wording. " +
            $"Put them in a numbered list from 1. to {candidates}., one translation per number on its own line, " +
            "without any explanation, notes or quotes.\n\n" + text;
    }

    /// <summary>模型没有内置 chat 模板时的兜底提示词。</summary>
    public static string RawPrompt(string userPrompt) => $"{SystemPrompt}\n\n{userPrompt}";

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
