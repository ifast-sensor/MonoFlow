using MonoFlow.Domain;
namespace MonoFlow.Application;

public enum SqlMaintenanceKind { Update, Delete, Other }
public sealed record SqlMaintenanceStatement(int Index, SqlMaintenanceKind Kind, string Table, string Sql);

// 紧急维护只强制 UPDATE/DELETE 带顶层 WHERE；其他语句按原样执行，交给 PostgreSQL 在预览阶段报错。
// 事务控制语句由窗口统一管理，执行时忽略；SET CONSTRAINTS 等会话设置会照常生效。
public static class SqlMaintenanceGuard
{
    static readonly HashSet<string> TransactionControl = new(StringComparer.Ordinal)
    {
        "BEGIN", "COMMIT", "END", "START", "ROLLBACK", "SAVEPOINT", "RELEASE"
    };

    public static IReadOnlyList<SqlMaintenanceStatement> Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) throw new RuleViolation("请输入要执行的 SQL。", "sql_empty");
        var result = new List<SqlMaintenanceStatement>();
        foreach (var text in Split(sql))
        {
            var tokens = Tokenize(text);
            if (tokens.Count == 0) continue;
            var first = tokens[0].Kind == TokenKind.Word ? tokens[0].Text.ToUpperInvariant() : "";
            if (TransactionControl.Contains(first)) continue;
            var kind = first switch
            {
                "UPDATE" => SqlMaintenanceKind.Update,
                "DELETE" => SqlMaintenanceKind.Delete,
                _ => SqlMaintenanceKind.Other
            };
            if (kind is SqlMaintenanceKind.Update or SqlMaintenanceKind.Delete)
            {
                var depth = 0;
                var hasWhere = false;
                foreach (var token in tokens)
                {
                    if (token.Kind == TokenKind.Symbol && token.Text == "(") depth++;
                    else if (token.Kind == TokenKind.Symbol && token.Text == ")") depth = Math.Max(0, depth - 1);
                    else if (depth == 0 && token.Kind == TokenKind.Word && token.Text.Equals("WHERE", StringComparison.OrdinalIgnoreCase)) hasWhere = true;
                }
                if (!hasWhere) throw new RuleViolation($"第 {result.Count + 1} 条语句是 {first}，必须带顶层 WHERE。", "sql_where_required");
            }
            result.Add(new(result.Count + 1, kind, kind is SqlMaintenanceKind.Update or SqlMaintenanceKind.Delete ? TableName(tokens, kind) : "", text));
        }
        if (result.Count == 0) throw new RuleViolation("请输入要执行的 SQL。", "sql_empty");
        return result;
    }

    private static string TableName(IReadOnlyList<Token> tokens, SqlMaintenanceKind kind)
    {
        var index = 1;
        if (kind == SqlMaintenanceKind.Delete)
        {
            while (index < tokens.Count && !(tokens[index].Kind == TokenKind.Word && tokens[index].Text.Equals("FROM", StringComparison.OrdinalIgnoreCase))) index++;
            index++;
        }
        while (index < tokens.Count && tokens[index].Kind == TokenKind.Word && tokens[index].Text.Equals("ONLY", StringComparison.OrdinalIgnoreCase)) index++;
        var parts = new List<string>();
        if (index < tokens.Count && tokens[index].Kind is TokenKind.Word or TokenKind.Quoted)
        {
            parts.Add(tokens[index].Text);
            if (index + 2 < tokens.Count && tokens[index + 1].Kind == TokenKind.Symbol && tokens[index + 1].Text == "." && tokens[index + 2].Kind is TokenKind.Word or TokenKind.Quoted)
                parts.Add(tokens[index + 2].Text);
        }
        return string.Join(".", parts);
    }

    private enum TokenKind { Word, Quoted, Symbol }
    private readonly record struct Token(TokenKind Kind, string Text);

    private static List<Token> Tokenize(string sql)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if ((c is 'E' or 'e') && i + 1 < sql.Length && sql[i + 1] == '\'' && (i == 0 || !(char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] == '_'))) { i = SkipSingle(sql, i + 1, escape: true); continue; }
            if (c == '\'') { i = SkipSingle(sql, i); continue; }
            if (c == '"') { var (text, next) = ReadQuoted(sql, i); tokens.Add(new(TokenKind.Quoted, text)); i = next; continue; }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { i = SkipLine(sql, i); continue; }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { i = SkipBlock(sql, i); continue; }
            if (c == '$' && TryDollarTag(sql, i, out var tag, out var tagEnd)) { i = SkipDollar(sql, tagEnd, tag); continue; }
            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$')) i++;
                tokens.Add(new(TokenKind.Word, sql[start..i]));
                continue;
            }
            if (c is '(' or ')' or '.' or ',') tokens.Add(new(TokenKind.Symbol, c.ToString()));
            i++;
        }
        return tokens;
    }

    private static IReadOnlyList<string> Split(string sql)
    {
        var result = new List<string>();
        var start = 0;
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if ((c is 'E' or 'e') && i + 1 < sql.Length && sql[i + 1] == '\'' && (i == 0 || !(char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] == '_'))) { i = SkipSingle(sql, i + 1, escape: true); continue; }
            if (c == '\'') { i = SkipSingle(sql, i); continue; }
            if (c == '"') { i = SkipDouble(sql, i); continue; }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { i = SkipLine(sql, i); continue; }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { i = SkipBlock(sql, i); continue; }
            if (c == '$' && TryDollarTag(sql, i, out var tag, out var tagEnd)) { i = SkipDollar(sql, tagEnd, tag); continue; }
            if (c == ';') { Add(sql, start, i); start = i + 1; }
            i++;
        }
        Add(sql, start, sql.Length);
        return result;
        void Add(string text, int from, int to)
        {
            var value = text[from..to].Trim();
            if (value.Length > 0) result.Add(value);
        }
    }

    private static int SkipSingle(string sql, int start, bool escape = false)
    {
        var i = start + 1;
        while (i < sql.Length)
        {
            if (escape && sql[i] == '\\' && i + 1 < sql.Length) { i += 2; continue; }
            if (sql[i] == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'') { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        throw new RuleViolation("SQL 中存在未闭合的字符串。", "sql_unclosed");
    }

    private static int SkipDouble(string sql, int start)
    {
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == '"')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '"') { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        throw new RuleViolation("SQL 中存在未闭合的标识符。", "sql_unclosed");
    }

    private static (string Text, int Next) ReadQuoted(string sql, int start)
    {
        var value = new System.Text.StringBuilder();
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == '"')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '"') { value.Append('"'); i += 2; continue; }
                return (value.ToString(), i + 1);
            }
            value.Append(sql[i++]);
        }
        throw new RuleViolation("SQL 中存在未闭合的标识符。", "sql_unclosed");
    }

    private static int SkipLine(string sql, int start)
    {
        var end = sql.IndexOf('\n', start);
        return end < 0 ? sql.Length : end + 1;
    }

    private static int SkipBlock(string sql, int start)
    {
        var depth = 1;
        var i = start + 2;
        while (i < sql.Length)
        {
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; continue; }
            if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; i += 2; if (depth == 0) return i; continue; }
            i++;
        }
        throw new RuleViolation("SQL 中存在未闭合的注释。", "sql_unclosed");
    }

    private static bool TryDollarTag(string sql, int start, out string tag, out int tagEnd)
    {
        tag = ""; tagEnd = 0;
        var end = sql.IndexOf('$', start + 1);
        if (end < 0) return false;
        var name = sql[(start + 1)..end];
        if (name.Length > 0 && (!(char.IsLetter(name[0]) || name[0] == '_') || name.Any(c => !(char.IsLetterOrDigit(c) || c == '_')))) return false;
        tag = sql[start..(end + 1)]; tagEnd = end + 1; return true;
    }

    private static int SkipDollar(string sql, int start, string tag)
    {
        var end = sql.IndexOf(tag, start, StringComparison.Ordinal);
        if (end < 0) throw new RuleViolation("SQL 中存在未闭合的字符串。", "sql_unclosed");
        return end + tag.Length;
    }
}
