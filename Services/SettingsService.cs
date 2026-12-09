using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalLingo.Models;

namespace LocalLingo.Services;

public static class SettingsService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LocalLingo");

    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var s = JsonSerializer.Deserialize<AppSettings>(json, Options);
                if (s != null)
                {
                    Normalize(s);
                    return s;
                }
            }
        }
        catch
        {
            // 配置损坏时回落到默认值，不阻塞启动
        }

        var fresh = new AppSettings();
        Normalize(fresh);
        return fresh;
    }

    public static void Save(AppSettings settings)
    {
        Normalize(settings);
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, Options));
    }

    private static void Normalize(AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.Hotkey)) s.Hotkey = "Alt+Q";
        if (string.IsNullOrWhiteSpace(s.ScreenshotHotkey)) s.ScreenshotHotkey = "Alt+W";
        if (string.IsNullOrWhiteSpace(s.SelectionHotkey)) s.SelectionHotkey = "Alt+1";
        if (s.ContextSize < 512) s.ContextSize = 2048;
        if (s.MaxTokens < 32) s.MaxTokens = 256;
        if (s.GpuLayerCount is < 0 or > 999) s.GpuLayerCount = Math.Clamp(s.GpuLayerCount, 0, 999);
        if (s.ComputeBackend is not ("auto" or "cpu" or "vulkan")) s.ComputeBackend = "auto";
        if (s.Temperature <= 0 || s.Temperature > 2) s.Temperature = 0.2;
        if (string.IsNullOrWhiteSpace(s.ServerModel)) s.ServerModel = "local-model";
        if (string.IsNullOrWhiteSpace(s.SourceLanguage)) s.SourceLanguage = "auto";
        if (string.IsNullOrWhiteSpace(s.TargetLanguage)) s.TargetLanguage = "zh";
    }
}
