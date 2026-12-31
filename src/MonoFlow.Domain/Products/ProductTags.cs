namespace MonoFlow.Domain;

public static class ProductTags
{
    public const int MaxCount = 12;
    public const int MaxLength = 100;

    public static string[] Split(string text) => text.Split([',', '，', ';', '；', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static string[] Normalize(IEnumerable<string>? tags)
    {
        if (tags is null) throw new RuleViolation("标签格式无效。");
        var result = new List<string>();
        foreach (var value in tags)
        {
            if (value is null) throw new RuleViolation("标签格式无效。");
            var tag = value.Trim();
            if (tag.Length == 0) continue;
            if (tag.Length > MaxLength) throw new RuleViolation("每个标签不能超过 100 个字符。");
            if (!result.Contains(tag, StringComparer.OrdinalIgnoreCase)) result.Add(tag);
            if (result.Count > MaxCount) throw new RuleViolation("标签不能超过 12 个。");
        }
        return result.ToArray();
    }
}
