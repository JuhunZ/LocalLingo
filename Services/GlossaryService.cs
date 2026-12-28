using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using LocalLingo.Models;

namespace LocalLingo.Services;

/// <summary>
/// 术语库的存储：全部术语库落在 %AppData%\LocalLingo\glossaries.json。
/// 不进 settings.json —— 术语表可能几百上千条，混进设置文件会把每次保存放大成整表重写，
/// 设置窗口拿的又是 Clone，拎出来单独存两边都干净。
///
/// 翻译线程每次请求都从 <see cref="Snapshot"/> 拿一份深拷贝再用，编辑窗口随便改都不会和正在跑的翻译打架。
/// </summary>
public sealed class GlossaryService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _lock = new();
    private readonly bool _inMemory;
    private List<Glossary> _glossaries = new();

    public static string FilePath => Path.Combine(SettingsService.DataDirectory, "glossaries.json");

    public GlossaryService()
    {
        Load();
    }

    /// <summary>仅内存实例（自检 / 测试用）：不读也不写 glossaries.json。</summary>
    public GlossaryService(IEnumerable<Glossary> seed, bool inMemory)
    {
        _inMemory = inMemory;
        _glossaries = Normalize(seed);
    }

    public int Count
    {
        get { lock (_lock) return _glossaries.Count; }
    }

    /// <summary>当前所有术语库的深拷贝，按列表顺序。</summary>
    public List<Glossary> Snapshot()
    {
        lock (_lock) return _glossaries.Select(g => g.Clone()).ToList();
    }

    /// <summary>整体替换并立即落盘（管理窗口里的每次增删改都走这里）。</summary>
    public void ReplaceAll(IEnumerable<Glossary> glossaries)
    {
        var normalized = Normalize(glossaries);

        lock (_lock)
        {
            _glossaries = normalized;
            if (!_inMemory) SaveLocked();
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<List<Glossary>>(json, Options);
                if (loaded != null)
                {
                    _glossaries = Normalize(loaded);
                    return;
                }
            }
        }
        catch
        {
            // 文件损坏时回落到示例术语库，不阻塞启动
        }

        _glossaries = Normalize(Glossary.CreateDefaults());
        SaveLocked();
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_glossaries, Options));
        }
        catch
        {
            // 写盘失败不阻塞翻译；下次操作会再试
        }
    }

    private static List<Glossary> Normalize(IEnumerable<Glossary> glossaries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Glossary>();

        foreach (var source in glossaries)
        {
            if (source == null) continue;

            var glossary = new Glossary
            {
                Id = string.IsNullOrWhiteSpace(source.Id) ? NewId() : source.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(source.Name) ? "未命名术语库" : source.Name.Trim(),
                DomainId = source.DomainId ?? "",
                Description = (source.Description ?? "").Trim(),
                Enabled = source.Enabled
            };

            if (!seen.Add(glossary.Id))
            {
                glossary.Id = NewId();
                seen.Add(glossary.Id);
            }

            foreach (var term in source.Terms ?? new List<GlossaryTerm>())
            {
                if (term == null) continue;

                var cleaned = new GlossaryTerm
                {
                    Source = (term.Source ?? "").Trim(),
                    Target = (term.Target ?? "").Trim(),
                    Note = (term.Note ?? "").Trim()
                };

                // 三个字段全空的行是表格里点了「添加」还没填的，落盘时丢掉
                if (cleaned.Source.Length == 0 && cleaned.Target.Length == 0 && cleaned.Note.Length == 0) continue;

                glossary.Terms.Add(cleaned);
            }

            result.Add(glossary);
        }

        return result;
    }

    public static string NewId() => "glo-" + Guid.NewGuid().ToString("N")[..8];
}
