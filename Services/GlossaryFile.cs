using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalLingo.Models;

namespace LocalLingo.Services;

/// <summary>
/// 术语表的导入导出。导入认这几种格式，按扩展名 + 内容自动判断，不用用户选：
///   • CSV / TSV / TXT：每行一条，「原文,译文,备注」或制表符分列；也认「原文=译文」「原文 → 译文」「原文-&gt;译文」和两列以上空白分隔；
///     带表头（原文/术语/source/term … 译名/target/translation …）自动跳过，`#` 开头是注释；
///   • JSON：`[{ "source": "...", "target": "...", "note": "..." }]`、`[["原文","译文"]]` 或 `{"原文":"译文"}`。
/// 编码认 UTF-8 / UTF-16 / UTF-32（看 BOM），无 BOM 先试 UTF-8，再按 GBK 读——Excel 另存的 CSV 多半是 GBK。
/// </summary>
public static class GlossaryFile
{
    private const long MaxFileBytes = 8 * 1024 * 1024;

    static GlossaryFile()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch
        {
            // 没有 CodePages 程序集时只认 UTF-8 / UTF-16
        }
    }

    public static List<GlossaryTerm>? Import(string path, out string error)
    {
        error = "";

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "文件不存在";
                return null;
            }

            if (info.Length == 0)
            {
                error = "文件是空的";
                return null;
            }

            if (info.Length > MaxFileBytes)
            {
                error = "文件超过 8 MB，请拆分后再导入";
                return null;
            }

            var text = ReadText(File.ReadAllBytes(path));
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var terms = Parse(text, ext);

            if (terms.Count == 0)
            {
                error = "没有解析到有效术语（每行至少要有「原文」和「译文」两列）";
                return null;
            }

            return terms;
        }
        catch (Exception ex)
        {
            error = "读取失败：" + ex.Message;
            return null;
        }
    }

    public static void ExportCsv(string path, Glossary glossary)
    {
        var sb = new StringBuilder();
        sb.AppendLine("原文,译文,备注");

        foreach (var term in glossary.Terms)
        {
            if (!term.IsUsable) continue;
            sb.Append(CsvField(term.Source)).Append(',')
              .Append(CsvField(term.Target)).Append(',')
              .Append(CsvField(term.Note)).AppendLine();
        }

        // 带 BOM 的 UTF-8：Excel 双击打开中文不乱码
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string CsvField(string value)
    {
        value ??= "";
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    // ================= 编码 =================

    private static string ReadText(byte[] bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
            return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return new UTF32Encoding(bigEndian: true, byteOrderMark: true).GetString(bytes, 4, bytes.Length - 4);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        // 无 BOM：先按严格 UTF-8 试，失败再按 GBK（Excel 中文 CSV 常见）
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                return Encoding.GetEncoding(936).GetString(bytes);
            }
            catch
            {
                return Encoding.Latin1.GetString(bytes);
            }
        }
    }

    // ================= 解析 =================

    private static List<GlossaryTerm> Parse(string content, string ext)
    {
        var text = content.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (text.Length == 0) return new List<GlossaryTerm>();

        var looksJson = ext == ".json" || text.StartsWith('[') || text.StartsWith('{');
        if (looksJson)
        {
            if (TryParseJson(text, out var jsonTerms)) return jsonTerms;
            if (ext == ".json")
                throw new FormatException("JSON 结构不认识，支持 [{\"source\":\"…\",\"target\":\"…\"}]、[[\"原文\",\"译文\"]] 或 {\"原文\":\"译文\"}");
        }

        return ParseDelimited(text);
    }

    private static bool TryParseJson(string text, out List<GlossaryTerm> terms)
    {
        terms = new List<GlossaryTerm>();

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                ReadElementArray(root, terms);
                return true;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                // { "terms": [...] } / { "glossary": [...] }：包了一层的写法
                if (TryGetProperty(root, out var array, "terms", "glossary", "entries", "术语") &&
                    array.ValueKind == JsonValueKind.Array)
                {
                    ReadElementArray(array, terms);
                    return true;
                }

                // { "原文": "译文", ... }：最省事的映射表
                foreach (var property in root.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.String) continue;
                    var source = property.Name.Trim();
                    var target = property.Value.GetString()?.Trim() ?? "";
                    if (source.Length > 0 && target.Length > 0)
                        terms.Add(new GlossaryTerm { Source = source, Target = target });
                }

                return terms.Count > 0 || root.EnumerateObject().Any();
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static void ReadElementArray(JsonElement array, List<GlossaryTerm> terms)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                var source = StringProperty(item, "source", "term", "original", "src", "原文", "术语", "原词");
                var target = StringProperty(item, "target", "translation", "translated", "dst", "译文", "译名", "译词");
                var note = StringProperty(item, "note", "remark", "comment", "notes", "备注", "说明");
                if (source.Length > 0 && target.Length > 0)
                    terms.Add(new GlossaryTerm { Source = source, Target = target, Note = note });
            }
            else if (item.ValueKind == JsonValueKind.Array)
            {
                var fields = item.EnumerateArray()
                    .Select(f => f.ValueKind == JsonValueKind.String ? f.GetString() ?? "" : "")
                    .Select(f => f.Trim())
                    .ToArray();
                if (fields.Length >= 2 && fields[0].Length > 0 && fields[1].Length > 0)
                    terms.Add(new GlossaryTerm
                    {
                        Source = fields[0],
                        Target = fields[1],
                        Note = fields.Length >= 3 ? fields[2] : ""
                    });
            }
        }
    }

    private static string StringProperty(JsonElement element, params string[] names)
    {
        if (TryGetProperty(element, out var value, names))
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()?.Trim() ?? "",
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
                _ => ""
            };
        }

        return "";
    }

    private static bool TryGetProperty(JsonElement element, out JsonElement value, params string[] names)
    {
        foreach (var property in element.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static List<GlossaryTerm> ParseDelimited(string text)
    {
        var terms = new List<GlossaryTerm>();
        var lines = text.Split('\n');

        var headerChecked = false;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            // 逐行判断分隔符：同一个 TXT 里混着「a = b」和「a → b」也能读；
            // 最前面的制表符 / 逗号优先，所以 CSV 字段里带 = 或 -> 不会被误拆
            var delimiter = DetectDelimiter(line);

            var fields = delimiter == "whitespace"
                ? Regex.Split(line, @"\s{2,}").ToList()
                : delimiter.Length == 1
                    ? ParseFields(line, delimiter[0])
                    : SplitArrow(line, delimiter);

            if (fields.Count < 2) continue;

            var source = fields[0].Trim();
            var target = fields[1].Trim();
            var note = fields.Count >= 3 ? fields[2..].Aggregate((a, b) => a + " " + b).Trim() : "";

            if (!headerChecked)
            {
                headerChecked = true;
                if (IsHeader(source, target)) continue;
            }

            if (source.Length == 0 || target.Length == 0) continue;
            terms.Add(new GlossaryTerm { Source = source, Target = target, Note = note });
        }

        return terms;
    }

    private static string DetectDelimiter(string line)
    {
        if (line.Contains('\t')) return "\t";
        if (line.Contains(',')) return ",";
        if (line.Contains("=>")) return "=>";
        if (line.Contains('→')) return "→";
        if (line.Contains("->")) return "->";
        if (line.Contains('=')) return "=";
        if (Regex.IsMatch(line, @"\S\s{2,}\S")) return "whitespace";
        return ",";
    }

    private static List<string> SplitArrow(string line, string arrow)
    {
        var parts = new List<string>();
        var rest = line;

        while (true)
        {
            var index = rest.IndexOf(arrow, StringComparison.Ordinal);
            if (index < 0)
            {
                parts.Add(rest);
                break;
            }

            parts.Add(rest[..index]);
            rest = rest[(index + arrow.Length)..];
        }

        return parts;
    }

    /// <summary>按分隔符拆一行，支持双引号包裹和 "" 转义（Excel CSV 的写法）。</summary>
    private static List<string> ParseFields(string line, char delimiter)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c == '"' && current.Length == 0)
            {
                inQuotes = true;
            }
            else if (c == delimiter)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }

    private static bool IsHeader(string source, string target)
    {
        var sourceHeaders = new[] { "source", "term", "original", "src", "原文", "术语", "原词" };
        var targetHeaders = new[] { "target", "translation", "translated", "dst", "译文", "译名", "译词" };

        var s = source.Trim().ToLowerInvariant();
        var t = target.Trim().ToLowerInvariant();

        return sourceHeaders.Contains(s) || targetHeaders.Contains(t);
    }
}
