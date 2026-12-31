using System.Reflection;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed class SqlMaintenanceServiceTests
{
    [Fact]
    public async Task Confirmation_is_required_before_database_work()
    {
        var service = new SqlMaintenanceService(new Current(Guid.NewGuid()), new Unit(Workspace(null)));
        var error = await Assert.ThrowsAsync<RuleViolation>(() => service.ExecuteAsync(Guid.NewGuid(), Guid.NewGuid(), "wrong"));
        Assert.Equal("sql_confirmation", error.Code);
    }

    [Fact]
    public async Task Invalid_statement_is_rejected_before_database_work()
    {
        var service = new SqlMaintenanceService(new Current(Guid.NewGuid()), new Unit(Workspace(null)));
        var error = await Assert.ThrowsAsync<RuleViolation>(() => service.PreviewAsync("DELETE FROM roles"));
        Assert.Equal("sql_where_required", error.Code);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Status_requires_an_internal_account_with_the_sql_permission(bool permission, bool customer)
    {
        var actor = new Actor(Guid.NewGuid(), Guid.NewGuid(), "operator", true, permission ? [new("system.sqlfix", DataScope.All)] : [])
        {
            CustomerId = customer ? Guid.NewGuid() : null
        };
        var service = new SqlMaintenanceService(new Current(actor.Id), new Unit(Workspace(actor)));
        Assert.Equal(permission && !customer, await service.AllowedAsync());
    }

    [Fact]
    public void Audit_projection_keeps_counts_and_drops_statement_text()
    {
        var backup = Guid.NewGuid();
        var json = AuditSummaries.Create("maintenance.sql.finish", $"{{\"statements\":2,\"rows\":5,\"backup\":\"{backup}\"}}");
        Assert.Contains("完成数据修复语句", json);
        Assert.Contains("\"statements\":2", json);
        Assert.Contains("\"rows\":5", json);
        Assert.Contains(backup.ToString(), json);
        Assert.DoesNotContain("UPDATE", json);
        Assert.DoesNotContain("DELETE", json);
    }

    static IWorkspace Workspace(Actor? actor)
    {
        var workspace = DispatchProxy.Create<IWorkspace, AgentOptionalReadToolTests.ReadWorkspace>();
        ((AgentOptionalReadToolTests.ReadWorkspace)workspace).Read = (name, _) => name switch
        {
            "ActorAsync" => Task.FromResult(actor!),
            _ => throw new InvalidOperationException(name)
        };
        return workspace;
    }

    sealed class Current(Guid id) : ICurrentUser { public Task<Guid> GetIdAsync() => Task.FromResult(id); }
    sealed class Unit(IWorkspace db) : IUnitOfWork
    {
        public Task<T> RunAsync<T>(Func<IWorkspace, Task<T>> action) => action(db);
        public Task<T> RunBusinessAsync<T>(Func<IWorkspace, Task<T>> action) => action(db);
    }
}
