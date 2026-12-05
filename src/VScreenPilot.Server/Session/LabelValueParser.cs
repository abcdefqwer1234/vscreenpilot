using System.Text.RegularExpressions;

namespace VScreenPilot.Session;

/// <summary>属性网格整行文本的解析结果。</summary>
internal sealed record LabelValueParseResult(string? Name, string? Value, string? Error);

/// <summary>
/// 解析属性网格/标签-值行：`name\tvalue`、`name = value`、`name: value`、
/// 以及两个以上空格分隔。解析失败保留原文并标记 parse_error。
/// </summary>
internal static class LabelValueParser
{
    private static readonly Regex MultiSpace = new(
        @"\s{2,}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static LabelValueParseResult Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new LabelValueParseResult(null, null, "empty");
        }

        string text = raw.Replace("\r\n", "\n").Trim();

        int tab = text.IndexOf('\t');

        if (tab > 0)
        {
            return Pair(text[..tab], text[(tab + 1)..]);
        }

        foreach (string separator in new[] { " = ", "=", " : ", ":", "\uFF1A" })
        {
            int index = text.IndexOf(separator, StringComparison.Ordinal);

            if (index > 0)
            {
                return Pair(text[..index], text[(index + separator.Length)..]);
            }
        }

        Match match = MultiSpace.Match(text);

        if (match.Success && match.Index > 0)
        {
            return Pair(text[..match.Index], text[(match.Index + match.Length)..]);
        }

        return new LabelValueParseResult(text, null, "no_separator");
    }

    private static LabelValueParseResult Pair(string name, string value)
    {
        string cleanName = name.Trim();
        string cleanValue = value.Trim();

        return cleanName.Length == 0
            ? new LabelValueParseResult(null, cleanValue, "empty_name")
            : new LabelValueParseResult(cleanName, cleanValue, null);
    }
}
