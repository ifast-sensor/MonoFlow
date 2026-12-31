using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed class SqlMaintenanceService(ICurrentUser current, IUnitOfWork database) : ISqlMaintenanceService
{
    public const string Confirmation = "确认执行数据修复";
    const int PreviewMinutes = 30;
    readonly BusinessExecutor run = new(current, database);

    static void Require(Actor a) => a.Require("system.sqlfix");

    public async Task<bool> AllowedAsync()
    {
        try { return await run.Read((_, a) => { Require(a); return Task.FromResult(true); }); }
        catch (RuleViolation ex) when (ex.Code == "access_denied") { return false; }
    }

    public Task<SqlMaintenancePreview> PreviewAsync(string sql)
    {
        var statements = SqlMaintenanceGuard.Parse(sql);
        return run.Write((db, a) => { Require(a); return db.PreviewSqlMaintenanceAsync(a, Guid.NewGuid(), sql, statements, PreviewMinutes); });
    }

    public async Task<SqlMaintenanceRun> ExecuteAsync(Guid previewId, Guid backupId, string confirmation)
    {
        if (confirmation != Confirmation) throw new RuleViolation($"请输入“{Confirmation}”确认执行。", "sql_confirmation");
        if (backupId == Guid.Empty) throw new RuleViolation("请选择预览后生成的备份。", "sql_backup_missing");
        try { return await run.Write((db, a) => { Require(a); return db.ExecuteSqlMaintenanceAsync(a, previewId, backupId); }); }
        catch (RuleViolation ex)
        {
            if (ex.Code != "access_denied")
            {
                try { await run.Write<bool>(async (db, a) => { Require(a); await db.MarkSqlMaintenanceFailedAsync(a, previewId, ex.Code); return true; }); }
                catch { /* 失败标记不能覆盖原始错误。 */ }
            }
            throw;
        }
    }

    public Task<IReadOnlyList<SqlMaintenanceRun>> HistoryAsync(int limit = 20)
        => run.Read((db, a) => { Require(a); return db.SqlMaintenanceRunsAsync(a, Math.Clamp(limit, 1, 100)); });
}
