using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace LocalLingo.Models;

/// <summary>
/// 术语库里的一条对照：原文术语 → 译文术语。
/// 实现 INotifyPropertyChanged 只是为了让表格里直接编辑单元格时数据对象同步更新。
/// </summary>
public sealed class GlossaryTerm : INotifyPropertyChanged
{
    private string _source = "";
    private string _target = "";
    private string _note = "";

    public string Source
    {
        get => _source;
        set { value ??= ""; if (_source == value) return; _source = value; OnPropertyChanged(); }
    }

    public string Target
    {
        get => _target;
        set { value ??= ""; if (_target == value) return; _target = value; OnPropertyChanged(); }
    }

    /// <summary>可选备注（词性、适用范围、出处…），不参与提示词拼接。</summary>
    public string Note
    {
        get => _note;
        set { value ??= ""; if (_note == value) return; _note = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>原文或译文为空的行不算有效术语。</summary>
    [JsonIgnore]
    public bool IsUsable => !string.IsNullOrWhiteSpace(Source) && !string.IsNullOrWhiteSpace(Target);

    public GlossaryTerm Clone() => new() { Source = Source, Target = Target, Note = Note };
}

/// <summary>
/// 一个术语库：归属某个翻译领域（<see cref="DomainId"/> 对应设置里的领域 Id），
/// 里面是一组「原文 → 译文」对照。翻译时只使用当前领域下已启用的术语库。
/// </summary>
public sealed class Glossary
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>归属领域 Id。</summary>
    public string DomainId { get; set; } = "";

    /// <summary>可选的说明文字。</summary>
    public string Description { get; set; } = "";

    /// <summary>停用后翻译时不再匹配这个库。</summary>
    public bool Enabled { get; set; } = true;

    public List<GlossaryTerm> Terms { get; set; } = new();

    public Glossary Clone() => new()
    {
        Id = Id,
        Name = Name,
        DomainId = DomainId,
        Description = Description,
        Enabled = Enabled,
        Terms = Terms.Select(t => t.Clone()).ToList()
    };

    /// <summary>有效术语条数（原文、译文都不为空）。</summary>
    public int UsableCount => Terms.Count(t => t.IsUsable);

    /// <summary>
    /// 出厂示例：给几个内置领域各配一个可删可改的小术语库，
    /// 方便第一次打开就知道术语库长什么样。只在 glossaries.json 还不存在时种一次。
    /// </summary>
    public static List<Glossary> CreateDefaults() => new()
    {
        new Glossary
        {
            Id = "glo-tech-default",
            Name = "技术文档示例",
            DomainId = "tech",
            Description = "示例术语库，可自行增删改或导入自己的术语表",
            Terms = new()
            {
                new GlossaryTerm { Source = "pull request", Target = "拉取请求" },
                new GlossaryTerm { Source = "repository", Target = "仓库" },
                new GlossaryTerm { Source = "commit", Target = "提交" },
                new GlossaryTerm { Source = "branch", Target = "分支" },
                new GlossaryTerm { Source = "token", Target = "词元", Note = "模型语境；令牌场景请改成「令牌」" },
                new GlossaryTerm { Source = "prompt", Target = "提示词" },
                new GlossaryTerm { Source = "inference", Target = "推理" },
                new GlossaryTerm { Source = "deployment", Target = "部署" }
            }
        },
        new Glossary
        {
            Id = "glo-academic-default",
            Name = "学术论文示例",
            DomainId = "academic",
            Description = "示例术语库，可自行增删改或导入自己的术语表",
            Terms = new()
            {
                new GlossaryTerm { Source = "abstract", Target = "摘要" },
                new GlossaryTerm { Source = "peer review", Target = "同行评审" },
                new GlossaryTerm { Source = "hypothesis", Target = "假设" },
                new GlossaryTerm { Source = "methodology", Target = "方法论" },
                new GlossaryTerm { Source = "dataset", Target = "数据集" },
                new GlossaryTerm { Source = "citation", Target = "引文" }
            }
        },
        new Glossary
        {
            Id = "glo-legal-default",
            Name = "商务法律示例",
            DomainId = "legal",
            Description = "示例术语库，可自行增删改或导入自己的术语表",
            Terms = new()
            {
                new GlossaryTerm { Source = "force majeure", Target = "不可抗力" },
                new GlossaryTerm { Source = "indemnification", Target = "赔偿保证" },
                new GlossaryTerm { Source = "confidential information", Target = "保密信息" },
                new GlossaryTerm { Source = "governing law", Target = "适用法律" },
                new GlossaryTerm { Source = "breach of contract", Target = "违约" },
                new GlossaryTerm { Source = "Party A", Target = "甲方" },
                new GlossaryTerm { Source = "Party B", Target = "乙方" }
            }
        },
        new Glossary
        {
            Id = "glo-game-default",
            Name = "游戏本地化示例",
            DomainId = "game",
            Description = "示例术语库，可自行增删改或导入自己的术语表",
            Terms = new()
            {
                new GlossaryTerm { Source = "critical hit", Target = "暴击" },
                new GlossaryTerm { Source = "cooldown", Target = "冷却时间" },
                new GlossaryTerm { Source = "quest", Target = "任务" },
                new GlossaryTerm { Source = "inventory", Target = "背包" },
                new GlossaryTerm { Source = "health bar", Target = "生命值条" },
                new GlossaryTerm { Source = "level up", Target = "升级" }
            }
        }
    };
}
