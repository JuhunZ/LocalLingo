using System.Text.Json.Serialization;

namespace LocalLingo.Models;

public sealed class HistoryItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "zh";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string LanguagePairText =>
        $"{Services.LanguageCatalog.Display(SourceLanguage)} → {Services.LanguageCatalog.Display(TargetLanguage)}";

    [JsonIgnore]
    public string TimeText => CreatedAt.ToString("MM-dd HH:mm");

    [JsonIgnore]
    public string Preview => Source.Replace("\r", " ").Replace("\n", " ");
}
