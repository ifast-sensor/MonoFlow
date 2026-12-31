namespace MonoFlow.Domain;

// Field rules stop at the first defect by default. The optional collector lets one validation pass report
// every defect in a single message, because an AI assistant otherwise learns one missing field per attempt
// and each attempt costs a model round. The wording stays here so the form and the receipts cannot drift.
public static class Rules
{
    public static string Required(string? text, string label, int max, ICollection<string>? problems = null)
    {
        var value = text?.Trim() ?? "";
        if (value.Length == 0 || value.Length > max) Fail(problems, $"{label}须填写，且不超过 {max} 个字符。");
        return value;
    }
    public static string Code(string text, ICollection<string>? problems = null)
    {
        var code = Required(text, "编码", 60, problems).ToUpperInvariant();
        // In collect mode an empty code has already been reported by Required; the pattern check would add a second, useless line.
        if (code.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(code, @"^[A-Z0-9][A-Z0-9._/-]*$")) Fail(problems, "编码仅支持字母、数字、点、下划线、斜线和短横线。");
        return code;
    }
    public static void Length(string? value, int max, ICollection<string>? problems = null, string? label = null)
    {
        if (value?.Length > max) Fail(problems, $"{(label is {} name ? name : "输入")}不能超过 {max} 个字符。");
    }
    public const int PasswordMinLength = 12, PasswordMaxLength = 128;
    // Passwords keep every character: trimming would silently rewrite a credential with surrounding spaces,
    // so this rule reads the raw value and never returns a normalized copy.
    public static void Password(string? value, ICollection<string>? problems = null)
    {
        if (string.IsNullOrEmpty(value)) { Fail(problems, "密码至少 12 位。"); return; }
        if (value.Length < PasswordMinLength) Fail(problems, "密码至少 12 位。");
        else Length(value, PasswordMaxLength, problems, "密码");
    }
    public static void Fail(ICollection<string>? problems, string message)
    {
        if (problems is null) throw new RuleViolation(message);
        problems.Add(message);
    }
    public static RuleViolation? Violation(ICollection<string> problems) => problems.Count > 0 ? new RuleViolation(string.Join("", problems)) : null;
}
