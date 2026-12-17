namespace LocalLingo.Models;

/// <summary>
/// 一个翻译领域：名字 + 一段追加到系统提示词里的指令。
///
/// 领域不是「不同的模型」，而是同一套推理前端加一段上下文说明——
/// 提示词告诉模型这是什么材料（技术文档 / 合同 / 小说…），
/// 术语、语气、格式的处理方式跟着变，首字延迟和速度基本不受影响。
/// </summary>
public sealed class TranslationDomain
{
    /// <summary>内置「通用」领域的固定 Id：它代表原始行为（不加任何额外指令）。</summary>
    public const string GeneralId = "general";

    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>
    /// 追加到系统提示词之后的领域指令。支持两个占位符：
    /// <c>{source}</c> / <c>{target}</c>，运行时替换成源 / 目标语言的英文名。
    /// 留空 = 只走基础提示词（和没有这个领域一样）。
    /// </summary>
    public string Prompt { get; set; } = "";

    public TranslationDomain Clone() => new() { Id = Id, Name = Name, Prompt = Prompt };

    /// <summary>有没有实际指令。顶栏 / 标题只在有指令时显示领域名。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPrompt => !string.IsNullOrWhiteSpace(Prompt);

    // ---- 内置预设 ----
    //
    // 第一次启动（settings.json 里还没有 domains 字段）时种下这一套，
    // 用户可以随便改、随便删——它们只是起点，不是写死的枚举。

    public static List<TranslationDomain> CreateDefaults() => new()
    {
        new TranslationDomain
        {
            Id = GeneralId,
            Name = "通用",
            Prompt = ""
        },
        new TranslationDomain
        {
            Id = "tech",
            Name = "技术文档",
            Prompt =
                "原文是技术文档或软件界面。术语使用行业通用译法并全篇保持一致；产品名、API、命令行、" +
                "代码片段、变量名、文件路径、URL 保持原样不译。语气客观简洁，不要口语化，" +
                "不要补充原文没有的解释。"
        },
        new TranslationDomain
        {
            Id = "academic",
            Name = "学术论文",
            Prompt =
                "原文是学术论文或研究材料。使用规范的学术书面语，术语准确且前后一致；公式、符号、" +
                "引用标记、图表编号原样保留。不要扩写、概括或改写论证结构，不要用口语和感叹语气。"
        },
        new TranslationDomain
        {
            Id = "legal",
            Name = "商务法律",
            Prompt =
                "原文是商务或法律文本（合同、条款、往来函件）。用严谨的书面语，权利、义务、条件、" +
                "期限的表述不得含糊，也不得自行加重或减轻；数字、日期、金额、百分比、条款编号、" +
                "主体名称原样保留，不添加任何解释或评论。"
        },
        new TranslationDomain
        {
            Id = "literary",
            Name = "文学小说",
            Prompt =
                "原文是小说、散文等文学文本。保留叙事节奏、人物语气与情感强度；对话译成自然口语，" +
                "比喻、双关和修辞尽量在译文中重现。不要改成说明文式的平铺直叙，不要省略细节。"
        },
        new TranslationDomain
        {
            Id = "game",
            Name = "游戏本地化",
            Prompt =
                "原文是游戏文本（对话、技能、道具、任务、界面提示）。译文要短促有力，适合界面空间；" +
                "术语与专有名词全篇统一；保留角色口吻、语气和情绪；界面文字不要超长，尽量不扩写。"
        },
        new TranslationDomain
        {
            Id = "casual",
            Name = "口语对话",
            Prompt =
                "原文是日常口语、聊天记录或字幕对白。译成自然口语，可以用省略句、语气词，" +
                "不要书面腔，不要逐字对译导致生硬。"
        },
        new TranslationDomain
        {
            Id = "news",
            Name = "新闻媒体",
            Prompt =
                "原文是新闻或报道。保持客观中立的新闻语体；人名、机构名、地名用通行译法（首次出现可" +
                "在括号内保留原文）；数字、单位、时间准确；不要添加评论或情绪化表达。"
        },
        new TranslationDomain
        {
            Id = "marketing",
            Name = "营销文案",
            Prompt =
                "原文是营销或品牌文案。可读性与感染力优先，允许为通顺和节奏调整句式，不要生硬直译；" +
                "品牌名、标语按常见惯例保留或意译；不得夸大原文没有的承诺。"
        }
    };
}
