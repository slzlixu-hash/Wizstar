using System.Globalization;
using System.Text;

namespace Wizstar.Contracts;

/// <summary>
/// 商品标题归一化：两表查重与候选池去重的统一口径。
///
/// 规则：NFKC（全角→半角、兼容字符归并）→ 去所有非字母/数字字符（空白、标点、emoji、分隔符）
/// → 小写（Invariant）。不做同义词、品牌别称、规格归并等语义合并，避免误杀。
///
/// 例：「妙泊仕 家用去油去污（泡沫型）」与「妙泊仕家用去油去污泡沫型」→ 同一 norm。
/// </summary>
public static class TitleNormalizer
{
    public static string Normalize(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        string nfkc;
        try
        {
            nfkc = title.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            nfkc = title; // 非法代理对等异常字符：退化为原串继续清洗
        }

        var sb = new StringBuilder(nfkc.Length);
        foreach (var c in nfkc)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>缓存键用 CultureInfo 固定，避免不同区域设置产生不同大小写映射。</summary>
    public static string NormalizeCached(string? title) =>
        Normalize(title).ToLower(CultureInfo.InvariantCulture);
}
