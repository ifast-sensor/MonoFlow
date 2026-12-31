using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record SqlMaintenanceStatementPreview(int Index, SqlMaintenanceKind Kind, string Table, long Rows);
public sealed record SqlMaintenancePreview(Guid Id, IReadOnlyList<SqlMaintenanceStatementPreview> Statements, long TotalRows, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

public sealed class SqlMaintenanceRun
{
    public Guid Id { get; set; }
    public string State { get; set; } = "";
    public int StatementCount { get; set; }
    public long Rows { get; set; }
    public string Sql { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExecutedAt { get; set; }
    public Guid? BackupId { get; set; }
    public string ErrorCode { get; set; } = "";
}

public interface ISqlMaintenanceService
{
    Task<bool> AllowedAsync();
    Task<SqlMaintenancePreview> PreviewAsync(string sql);
    Task<SqlMaintenanceRun> ExecuteAsync(Guid previewId, Guid backupId, string confirmation);
    Task<IReadOnlyList<SqlMaintenanceRun>> HistoryAsync(int limit = 20);
}

public partial interface IWorkspace
{
    Task<SqlMaintenancePreview> PreviewSqlMaintenanceAsync(Actor a, Guid id, string sql, IReadOnlyList<SqlMaintenanceStatement> statements, int previewMinutes);
    Task<SqlMaintenanceRun> ExecuteSqlMaintenanceAsync(Actor a, Guid id, Guid backupId);
    Task<IReadOnlyList<SqlMaintenanceRun>> SqlMaintenanceRunsAsync(Actor a, int limit);
    Task MarkSqlMaintenanceFailedAsync(Actor a, Guid id, string errorCode);
}
