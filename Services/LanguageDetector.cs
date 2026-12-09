using System.Text.RegularExpressions;

namespace LocalLingo.Services;

/// <summary>轻量语言识别：够用即可，避免引入额外模型。</summary>
public static class LanguageDetector
{
    private static readonly Regex Han = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex Kana = new(@"[\u3040-\u30ff]", RegexOptions.Compiled);
    private static readonly Regex Hangul = new(@"[\uac00-\ud7af\u1100-\u11ff]", RegexOptions.Compiled);
    private static readonly Regex Cyrillic = new(@"[\u0400-\u04ff]", RegexOptions.Compiled);
    private static readonly Regex Arabic = new(@"[\u0600-\u06ff]", RegexOptions.Compiled);
    private static readonly Regex Thai = new(@"[\u0e00-\u0e7f]", RegexOptions.Compiled);
    private static readonly Regex Latin = new(@"[A-Za-z\u00c0-\u024f]", RegexOptions.Compiled);

    public static string Detect(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "en";

        if (Kana.IsMatch(text)) return "ja";
        if (Hangul.IsMatch(text)) return "ko";
        if (Han.IsMatch(text) && !Latin.IsMatch(text)) return "zh";
        if (Han.IsMatch(text)) return "zh";
        if (Cyrillic.IsMatch(text)) return "ru";
        if (Arabic.IsMatch(text)) return "ar";
        if (Thai.IsMatch(text)) return "th";
        return "en";
    }
}
