using System.Collections.ObjectModel;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using LocalLingo.Models;

namespace LocalLingo.Services;

public sealed class HistoryService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ObservableCollection<HistoryItem> _items = new();

    public string FilePath => Path.Combine(SettingsService.DataDirectory, "history.json");

    /// <summary>只读视图，支持集合变更通知，界面可直接绑定。</summary>
    public ReadOnlyObservableCollection<HistoryItem> Items { get; }

    public HistoryService()
    {
        Items = new ReadOnlyObservableCollection<HistoryItem>(_items);

        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<HistoryItem>>(File.ReadAllText(FilePath), Options);
                if (list != null)
                {
                    foreach (var item in list) _items.Add(item);
                }
            }
        }
        catch
        {
            // 忽略历史文件损坏
        }
    }

    public int Count => _items.Count;

    /// <summary>插入一条记录（同原文同译文视为同一条，移到最前）。不做条数上限。</summary>
    public void Add(HistoryItem item)
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].Source == item.Source && _items[i].Target == item.Target)
            {
                _items.RemoveAt(i);
            }
        }

        _items.Insert(0, item);
        Save();
    }

    /// <summary>删除单条记录。</summary>
    public bool Remove(HistoryItem item)
    {
        if (!_items.Remove(item)) return false;

        Save();
        return true;
    }

    public void Clear()
    {
        if (_items.Count == 0) return;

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
