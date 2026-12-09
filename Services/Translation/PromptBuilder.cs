namespace LocalLingo.Services.Translation;

public static class PromptBuilder
{
    /// <summary>固定的系统提示：只输出译文。</summary>
    public const string SystemPrompt =
        "You are a professional translation engine. Translate faithfully, keep the original meaning, tone, " +
        "line breaks and formatting. Output only the translation, without any explanation, notes or quotes.";

    /// <summary>混元 MT 系列使用这个格式最稳：指令 + 原文。</summary>
    public static string UserPrompt(string targetPromptName, string text) =>
        $"Translate the following segment into {targetPromptName}, without additional explanation.\n\n{text}";

    /// <summary>模型没有内置 chat 模板时的兜底提示词。</summary>
    public static string RawPrompt(string userPrompt) => $"{SystemPrompt}\n\n{userPrompt}";
}
