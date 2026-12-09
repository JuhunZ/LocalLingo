namespace LocalLingo.Services;

public sealed record LanguageOption(string Code, string Display, string PromptName);

public static class LanguageCatalog
{
    /// <summary>源语言可选（含自动识别）。</summary>
    public static readonly IReadOnlyList<LanguageOption> All = new List<LanguageOption>
    {
        new("auto", "自动识别", "auto"),
        new("zh", "中文", "Chinese"),
        new("en", "English", "English"),
        new("ja", "日本語", "Japanese"),
        new("ko", "한국어", "Korean"),
        new("fr", "Français", "French"),
        new("de", "Deutsch", "German"),
        new("es", "Español", "Spanish"),
        new("ru", "Русский", "Russian"),
        new("pt", "Português", "Portuguese"),
        new("it", "Italiano", "Italian"),
        new("ar", "العربية", "Arabic"),
        new("th", "ไทย", "Thai"),
        new("vi", "Tiếng Việt", "Vietnamese"),
        new("tr", "Türkçe", "Turkish"),
        new("id", "Bahasa Indonesia", "Indonesian"),
    };

    public static string Display(string code) =>
        All.FirstOrDefault(l => l.Code == code)?.Display ?? code;

    /// <summary>写进提示词的语言名（英文，模型更稳）。</summary>
    public static string PromptName(string code) =>
        All.FirstOrDefault(l => l.Code == code)?.PromptName ?? code;

    public static string DefaultTargetFor(string detectedSource) =>
        detectedSource is "zh" ? "en" : "zh";
}
