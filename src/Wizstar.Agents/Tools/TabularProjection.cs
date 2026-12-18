using System.Text;
using System.Text.Json;
using Wizstar.Contracts;

namespace Wizstar.Agents.Tools;

/// <summary>
/// 紧凑表格投影与安全单元格清洗辅助类（F7）：
/// 为 ResultSpillStore、复合业务工具与批量 AI 初审提供一致的 Markdown / TSV 输出，
/// 并确保截断不会拆分 UTF-16 代理对、Markdown 单元格正确转义反斜杠与管道符、TSV 清洗制表符与换行符。
/// </summary>
public static class TabularProjection
{
    public const int DefaultMaxColumns = 12;
    public const int DefaultMaxCellChars = 80;

    /// <summary>
    /// 按字符上限安全截断字符串，保证不在 UTF-16 高代理项处断开。
    /// </summary>
    public static string TruncateSafe(string? text, int maxLength = DefaultMaxCellChars)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 3)
        {
            var cutSmall = maxLength;
            if (cutSmall > 0 && char.IsHighSurrogate(text[cutSmall - 1]))
            {
                cutSmall--;
            }
            return text[..cutSmall];
        }

        var cut = maxLength - 3;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }
        return text[..cut] + "...";
    }

    /// <summary>
    /// 清洗表格单元格文本：扁平化换行与制表符，按上限安全截断；
    /// Markdown 模式下先转义反斜杠再转义管道符，TSV 模式下消除制表符与换行符。
    /// </summary>
    public static string SanitizeCell(string? raw, bool markdown, int maxCellChars = DefaultMaxCellChars)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var cleaned = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        cleaned = TruncateSafe(cleaned, maxCellChars);
        if (markdown)
        {
            cleaned = cleaned
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("|", "\\|", StringComparison.Ordinal);
        }
        return cleaned;
    }

    /// <summary>
    /// 将一组 JsonElement 投影为紧凑 Markdown 或 TSV 表格，返回最终列头与表正文。
    /// </summary>
    public static (IReadOnlyList<string> Columns, string Table) FormatJsonElements(
        IReadOnlyList<JsonElement> rows,
        string format = "markdown",
        IReadOnlyList<string>? preferredColumns = null,
        int maxColumns = DefaultMaxColumns,
        int maxCellChars = DefaultMaxCellChars)
    {
        var markdown = !string.Equals(format?.Trim(), "tsv", StringComparison.OrdinalIgnoreCase);
        if (rows.Count == 0)
        {
            return ([], markdown ? "_（无匹配结果）_" : string.Empty);
        }

        var cappedCols = Math.Max(1, maxColumns);
        var hasObjects = rows.Any(e => e.ValueKind == JsonValueKind.Object);
        if (!hasObjects)
        {
            var singleCol = new[] { "value" };
            var scalarRows = rows.Select(item => (IReadOnlyList<string?>)[FormatJsonValue(item)]);
            return (singleCol, FormatRows(singleCol, scalarRows, markdown ? "markdown" : "tsv", maxCellChars));
        }

        var columns = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (preferredColumns is { Count: > 0 })
        {
            foreach (var pref in preferredColumns)
            {
                if (string.IsNullOrWhiteSpace(pref) || columns.Count >= cappedCols)
                {
                    continue;
                }
                if (rows.Any(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty(pref, out _))
                    && seen.Add(pref))
                {
                    columns.Add(pref);
                }
            }
        }

        foreach (var item in rows)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            foreach (var prop in item.EnumerateObject())
            {
                if (seen.Add(prop.Name))
                {
                    columns.Add(prop.Name);
                    if (columns.Count >= cappedCols)
                    {
                        break;
                    }
                }
            }
            if (columns.Count >= cappedCols)
            {
                break;
            }
        }

        if (columns.Count == 0)
        {
            return ([], string.Empty);
        }

        var projected = rows.Select(item =>
        {
            var cells = new string?[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                cells[i] = item.ValueKind == JsonValueKind.Object && item.TryGetProperty(columns[i], out var val)
                    ? FormatJsonValue(val)
                    : string.Empty;
            }
            return (IReadOnlyList<string?>)cells;
        });

        var table = FormatRows(columns, projected, markdown ? "markdown" : "tsv", maxCellChars);
        return (columns, table);
    }

    /// <summary>
    /// 按给定表头与行数据输出紧凑 Markdown 或 TSV 表格。
    /// </summary>
    public static string FormatRows(
        IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyList<string?>> rows,
        string format = "markdown",
        int maxCellChars = DefaultMaxCellChars)
    {
        if (headers.Count == 0)
        {
            return string.Empty;
        }

        var markdown = !string.Equals(format?.Trim(), "tsv", StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder();

        if (markdown)
        {
            sb.Append("| ").Append(string.Join(" | ", headers.Select(h => SanitizeCell(h, true, maxCellChars)))).AppendLine(" |");
            sb.Append("| ").Append(string.Join(" | ", headers.Select(_ => "---"))).AppendLine(" |");
            foreach (var row in rows)
            {
                sb.Append("| ");
                for (var i = 0; i < headers.Count; i++)
                {
                    if (i > 0) sb.Append(" | ");
                    var raw = i < row.Count ? row[i] : string.Empty;
                    sb.Append(SanitizeCell(raw, true, maxCellChars));
                }
                sb.AppendLine(" |");
            }
        }
        else
        {
            sb.AppendLine(string.Join('\t', headers.Select(h => SanitizeCell(h, false, maxCellChars))));
            foreach (var row in rows)
            {
                for (var i = 0; i < headers.Count; i++)
                {
                    if (i > 0) sb.Append('\t');
                    var raw = i < row.Count ? row[i] : string.Empty;
                    sb.Append(SanitizeCell(raw, false, maxCellChars));
                }
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatJsonValue(JsonElement val) =>
        val.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            JsonValueKind.String => val.GetString() ?? string.Empty,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => val.GetRawText(),
            _ => JsonSerializer.Serialize(val, ToolEnvelope.WireOptions)
        };
}
