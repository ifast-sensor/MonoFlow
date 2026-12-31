using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact] public Task Customer_activity_cleanup_rechecks_owner_version_and_entire_selection() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs); var service = new CustomerActivityService(new FixedUser(f.User), f.Db);
        var first = new CustomerActivityDraft { CustomerId = f.Customer, Title = "较早交流", Body = "应保留", OccurredOn = BusinessDate.Today.AddDays(-2) };
        var latest = new CustomerActivityDraft { CustomerId = f.Customer, Title = "误录交流", Body = "待清理" };
        await service.SaveAsync(first, Guid.NewGuid()); await service.SaveAsync(latest, Guid.NewGuid());
        var selected = new DeleteItem(latest.Id, 1); var preview = Assert.Single(await f.Workspace.PreviewDeleteAsync("customer_activity", [selected])); Assert.True(preview.Allowed);
        await service.SaveAsync(latest with { Version = 1, Body = "已修改" }, Guid.NewGuid());
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("customer_activity", [new(first.Id, 1), selected]));
        Assert.Equal(2, (await service.PageAsync(new() { CustomerId = f.Customer })).Total);
        var colleague = await GroupUser(f, "cleanup-colleague", [new("customer.view", DataScope.All), new("customer.write", DataScope.All)]);
        var other = new WorkspaceService(new FixedUser(colleague.Id), f.Db);
        Assert.False(Assert.Single(await other.PreviewDeleteAsync("customer_activity", [new(latest.Id, 2)])).Allowed);
        await Assert.ThrowsAsync<RuleViolation>(() => other.DeleteAsync("customer_activity", [new(latest.Id, 2)]));
        Assert.Equal(1, await f.Workspace.DeleteAsync("customer_activity", [new(latest.Id, 2)], new Dictionary<Guid, string> { [latest.Id] = "delete" }));
        Assert.Equal(first.Id, Assert.Single((await service.PageAsync(new() { CustomerId = f.Customer })).Items).Id);
        Assert.Equal(first.Title, Assert.Single((await service.CheckAsync(new())).Items).Title);
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='customer.activity.delete'"));
        await f.Workspace.DeleteAsync("customer_activity", [new(first.Id, 1)]);
        Assert.Null(Assert.Single((await service.CheckAsync(new())).Items).LastContactOn);
    });
}
