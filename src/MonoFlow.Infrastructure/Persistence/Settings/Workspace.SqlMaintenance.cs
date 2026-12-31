using System.Diagnostics;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Npgsql;

namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    const int StatementTimeoutSeconds = 30;
    const int TotalTimeoutSeconds = 120;

    public async Task<SqlMaintenancePreview> PreviewSqlMaintenanceAsync(Actor a, Guid id, string sql, IReadOnlyList<SqlMaintenanceStatement> statements, int previewMinutes)
    {
        a.Require("system.sqlfix");
        await Execute("SELECT set_config('lock_timeout','5s',true)");
        await Execute("DELETE FROM maintenance_sql_jobs WHERE company_id=@CompanyId AND state='previewed' AND expires_at < now() - interval '1 day'", new { a.CompanyId });
        var counts = new long[statements.Count];
        await Execute("SAVEPOINT maintenance_sql_preview");
        try
        {
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < statements.Count; i++)
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(TotalTimeoutSeconds)) throw new RuleViolation("整段预览超过时间上限，已全部回滚。", "sql_timeout");
                counts[i] = await RunStatementAsync(statements[i]);
            }
            await CheckDeferredConstraintsAsync();
        }
        finally
        {
            await Execute("ROLLBACK TO SAVEPOINT maintenance_sql_preview");
            await Execute("RELEASE SAVEPOINT maintenance_sql_preview");
        }
        var total = counts.Sum();
        var row = await One<PreviewRow>("""
            INSERT INTO maintenance_sql_jobs(id,company_id,actor_id,state,sql_text,statement_count,preview_counts,preview_rows,expires_at)
            VALUES(@id,@CompanyId,@actor,'previewed',@sql,@count,@counts,@total,now()+make_interval(mins=>@minutes))
            RETURNING created_at,expires_at
            """, new { id, a.CompanyId, actor = a.Id, sql, count = statements.Count, counts, total, minutes = previewMinutes })
            ?? throw new RuleViolation("预览记录保存失败，请重试。", "sql_preview_failed");
        await Audit(a, "maintenance.sql.preview", id, JsonSerializer.Serialize(new { statements = statements.Count, rows = total }));
        return new(id, statements.Select((s, i) => new SqlMaintenanceStatementPreview(s.Index, s.Kind, s.Table, counts[i])).ToArray(), total, row.CreatedAt, row.ExpiresAt);
    }

    public async Task<SqlMaintenanceRun> ExecuteSqlMaintenanceAsync(Actor a, Guid id, Guid backupId)
    {
        a.Require("system.sqlfix");
        await Execute("SELECT set_config('lock_timeout','5s',true)");
        var job = await One<JobRow>("SELECT id,state,actor_id,sql_text,preview_counts,preview_rows,created_at,expires_at,now() AS db_now FROM maintenance_sql_jobs WHERE company_id=@CompanyId AND id=@id FOR UPDATE", new { a.CompanyId, id })
            ?? throw new RuleViolation("预览记录不存在，请重新预览。", "sql_preview_missing");
        if (job.State == "committed") return await RunRowAsync(a.CompanyId, id) ?? throw new RuleViolation("预览记录不存在，请重新预览。", "sql_preview_missing");
        if (job.State != "previewed") throw new RuleViolation("该预览已失效，请重新预览。", "sql_preview_invalid");
        if (job.ActorId != a.Id) throw new RuleViolation("只能执行本人预览的语句。", "access_denied");
        if (job.ExpiresAt <= job.DbNow) throw new RuleViolation("预览已过期，请重新预览。", "sql_preview_expired");
        var backup = await One<BackupStamp>("SELECT completed_at FROM backup_sets WHERE company_id=@CompanyId AND id=@backupId AND state='ready'", new { a.CompanyId, backupId })
            ?? throw new RuleViolation("请选择已生成完成的备份。", "sql_backup_missing");
        if (backup.CompletedAt < job.CreatedAt) throw new RuleViolation("所选备份早于本次预览，请先创建新备份。", "sql_backup_stale");
        var statements = SqlMaintenanceGuard.Parse(job.SqlText);
        if (statements.Count != job.PreviewCounts.Length) throw new RuleViolation("预览记录与语句数量不一致，请重新预览。", "sql_preview_invalid");
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < statements.Count; i++)
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(TotalTimeoutSeconds)) throw new RuleViolation("整段执行超过时间上限，已全部回滚。", "sql_timeout");
            var rows = await RunStatementAsync(statements[i]);
            if (rows != job.PreviewCounts[i]) throw new RuleViolation($"第 {i + 1} 条语句影响行数已变化（预览 {job.PreviewCounts[i]}，当前 {rows}），整段已回滚，请重新预览。", "sql_rows_changed");
        }
        await CheckDeferredConstraintsAsync();
        var total = job.PreviewCounts.Sum();
        Changed(await Execute("UPDATE maintenance_sql_jobs SET state='committed',affected_rows=@total,backup_set_id=@backupId,executed_at=now() WHERE company_id=@CompanyId AND id=@id AND state='previewed'", new { a.CompanyId, id, total, backupId }));
        await Audit(a, "maintenance.sql.finish", id, JsonSerializer.Serialize(new { statements = statements.Count, rows = total, backup = backupId }));
        return new() { Id = id, State = "committed", StatementCount = statements.Count, Rows = total, Sql = job.SqlText, CreatedAt = job.CreatedAt, ExecutedAt = DateTimeOffset.UtcNow, BackupId = backupId };
    }

    public Task<IReadOnlyList<SqlMaintenanceRun>> SqlMaintenanceRunsAsync(Actor a, int limit)
    {
        a.Require("system.sqlfix");
        if (limit is < 1 or > 100) throw new RuleViolation("查询条数须为 1–100。");
        return Query<SqlMaintenanceRun>("SELECT id,state,statement_count,coalesce(affected_rows,preview_rows) AS rows,sql_text AS sql,created_at,executed_at,backup_set_id AS backup_id,error_code FROM maintenance_sql_jobs WHERE company_id=@CompanyId ORDER BY created_at DESC,id DESC LIMIT @limit", new { a.CompanyId, limit });
    }

    public async Task MarkSqlMaintenanceFailedAsync(Actor a, Guid id, string errorCode)
    {
        a.Require("system.sqlfix");
        await Execute("SELECT set_config('lock_timeout','5s',true)");
        var job = await One<JobRow>("SELECT id,state,actor_id,sql_text,preview_counts,preview_rows,created_at,expires_at FROM maintenance_sql_jobs WHERE company_id=@CompanyId AND id=@id", new { a.CompanyId, id });
        if (job is null || job.ActorId != a.Id || job.State != "previewed") return;
        var code = new string((errorCode ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-').Take(80).ToArray());
        if (code.Length == 0) code = "sql_failed";
        var changed = await Execute("UPDATE maintenance_sql_jobs SET state='failed',error_code=@code,executed_at=now() WHERE company_id=@CompanyId AND id=@id AND actor_id=@actor AND state='previewed'", new { a.CompanyId, actor = a.Id, id, code });
        if (changed == 1) await Audit(a, "maintenance.sql.failed", id, JsonSerializer.Serialize(new { statements = job.PreviewCounts.Length, rows = job.PreviewRows }));
    }

    private Task<SqlMaintenanceRun?> RunRowAsync(Guid companyId, Guid id)
        => One<SqlMaintenanceRun>("SELECT id,state,statement_count,coalesce(affected_rows,preview_rows) AS rows,sql_text AS sql,created_at,executed_at,backup_set_id AS backup_id,error_code FROM maintenance_sql_jobs WHERE company_id=@companyId AND id=@id", new { companyId, id });

    private async Task<long> RunStatementAsync(SqlMaintenanceStatement statement)
    {
        await Execute("SELECT set_config('statement_timeout',@timeout,true)", new { timeout = $"{StatementTimeoutSeconds}s" });
        await Execute("SELECT set_config('lock_timeout',@timeout,true)", new { timeout = $"{StatementTimeoutSeconds}s" });
        long rows;
        try
        {
            rows = await connection.ExecuteAsync(new CommandDefinition(statement.Sql, transaction: transaction, commandTimeout: StatementTimeoutSeconds + 5));
        }
        catch (PostgresException ex)
        {
            throw new RuleViolation($"SQL 执行失败：{ex.SqlState} {ex.MessageText}", "sql_statement_failed");
        }
        // 会话设置、DDL 和 SELECT 不返回可核对的行数；预览与执行都按 0 记录。
        return rows < 0 ? 0 : rows;
    }

    // 脚本里的 SET CONSTRAINTS 可能把外键检查推迟到提交；在预览和执行结束前立即校验，
    // 让错误在窗口内出现，而不是在事务提交时才发现。
    private async Task CheckDeferredConstraintsAsync()
    {
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("SET CONSTRAINTS ALL IMMEDIATE", transaction: transaction, commandTimeout: StatementTimeoutSeconds + 5));
        }
        catch (PostgresException ex)
        {
            throw new RuleViolation($"约束校验失败：{ex.SqlState} {ex.MessageText}", "sql_statement_failed");
        }
    }

    private sealed class PreviewRow
    {
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private sealed class JobRow
    {
        public Guid Id { get; set; }
        public string State { get; set; } = "";
        public Guid ActorId { get; set; }
        public string SqlText { get; set; } = "";
        public long[] PreviewCounts { get; set; } = [];
        public long PreviewRows { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset DbNow { get; set; }
    }

    private sealed class BackupStamp
    {
        public DateTimeOffset CompletedAt { get; set; }
    }
}
