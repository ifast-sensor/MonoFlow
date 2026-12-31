using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class UserContactTests
{
    [PostgreSqlFact]
    public Task Contact_details_survive_partial_updates_and_can_be_cleared() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await RemainingRolloutTests.Fixture.Create(cs);
        var user = Assert.Single(await f.Workspace.UsersAsync(), u => u.Login == "admin");
        await f.Workspace.SaveUserAsync(new() { Id = user.Id, Version = user.Version, Login = user.Login, Name = user.Name, Roles = user.Roles, Phone = "13800000000", Email = "owner@example.test" });
        var saved = Assert.Single(await f.Workspace.UsersAsync(), u => u.Id == user.Id);
        Assert.Equal("13800000000", saved.Phone);
        Assert.Equal("owner@example.test", saved.Email);
        // 只带必要字段的更新（如停用账号）不能清空已填联系方式。
        await f.Workspace.SaveUserAsync(new() { Id = saved.Id, Version = saved.Version, Login = saved.Login, Name = saved.Name, Roles = saved.Roles });
        var kept = Assert.Single(await f.Workspace.UsersAsync(), u => u.Id == user.Id);
        Assert.Equal("13800000000", kept.Phone);
        Assert.Equal("owner@example.test", kept.Email);
        await f.Workspace.SaveUserAsync(new() { Id = kept.Id, Version = kept.Version, Login = kept.Login, Name = kept.Name, Roles = kept.Roles, Phone = "", Email = "" });
        var cleared = Assert.Single(await f.Workspace.UsersAsync(), u => u.Id == user.Id);
        Assert.Equal("", cleared.Phone);
        Assert.Equal("", cleared.Email);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.SaveUserAsync(new() { Id = cleared.Id, Version = cleared.Version, Login = cleared.Login, Name = cleared.Name, Roles = cleared.Roles, Phone = new string('1', 51) }));
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.SaveUserAsync(new() { Id = cleared.Id, Version = cleared.Version, Login = cleared.Login, Name = cleared.Name, Roles = cleared.Roles, Email = new string('a', 161) }));
    });
}