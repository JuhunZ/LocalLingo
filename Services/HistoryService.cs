using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using LocalLingo.Models;

namespace LocalLingo.Services;

public sealed class HistoryService
{
    private const int MaxItems = 200;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly List<HistoryItem> _items = new();

    public string FilePath => Path.Combine(SettingsService.DataDirectory, "history.json");

    public IReadOnlyList<HistoryItem> Items => _items;

    public HistoryService()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<HistoryItem>>(File.ReadAllText(FilePath), Options);
                if (list != null) _items.AddRange(list);
            }
        }
        catch
        {
            // 忽略历史文件损坏
        }
    }

    public void Add(HistoryItem item)
    {
        _items.RemoveAll(i => i.Source == item.Source && i.Target == item.Target);
        _items.Insert(0, item);
        if (_items.Count > MaxItems) _items.RemoveRange(MaxItems, _items.Count - MaxItems);
        Save();
    }

    public void Clear()
    {
        _items.Clear();
        Save();
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_items, Options));
        }
        catch
        {
            // 历史保存失败不影响主流程
        }
    }
}
