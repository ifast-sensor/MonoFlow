using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace(NpgsqlConnection connection, NpgsqlTransaction transaction,LocalFileStorage files,NpgsqlDataSource source,bool readOnly=false) : IWorkspace
{
    private Task<int> Execute(string sql, object? args = null) => connection.ExecuteAsync(sql, args, transaction);
    private async Task<IReadOnlyList<T>> Query<T>(string sql, object? args = null) => (await connection.QueryAsync<T>(sql, args, transaction)).AsList();
    private Task<T?> One<T>(string sql, object? args = null) => connection.QuerySingleOrDefaultAsync<T>(sql, args, transaction);
    private Task Audit(Actor actor, string action, Guid id, string details) => Execute("INSERT INTO audit_log(company_id,actor_id,action,resource_id,details,safe_details) VALUES(@CompanyId,@Id,@action,@resource,@details,@safe)", new { actor.CompanyId, actor.Id, action, resource = id, details, safe=AuditSummaries.Create(action,details) });
    private static void Changed(int rows) { if (rows != 1) throw new RuleViolation("记录已变化，请刷新后重试；此次修改未保存。"); }
    private static string Pattern(string input) => "%" + input.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
}
