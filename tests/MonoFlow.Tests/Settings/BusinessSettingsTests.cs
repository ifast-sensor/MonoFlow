using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;

namespace MonoFlow.Tests;

public sealed class BusinessSettingsTests
{
    [PostgreSqlFact]
    public Task Business_administrators_manage_parties_and_flows_without_system_display_number_or_shipping_rights() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var db = new Database(cs); await db.MigrateAsync();
        await db.BootstrapAsync("admin", "管理员", "long-test-password");
        await using var sql = new NpgsqlConnection(cs);
        var admin = await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");
        var workspace = new WorkspaceService(new FixedUser(admin), db);
        Assert.True((await workspace.MeAsync()).Has("business.setting"));

        async Task<FixedUser> Create(string code)
        {
            var role = new RoleInfo { Name = code, Grants = [new(code, DataScope.All)] };
            await workspace.SaveRoleAsync(role);
            var user = new UserEdit { Login = code, Name = code, Password = "long-test-password", Roles = [role.Id] };
            await workspace.SaveUserAsync(user);
            return new FixedUser(user.Id);
        }
        var business = await Create("business.setting"); var system = await Create("system.setting");
        var parties = new SigningPartyService(business, db);
        await parties.SaveAsync(new SigningParty { Label = "业务测试主体", Profile = new() { Name = "业务测试公司" } }, Guid.NewGuid());
        Assert.Single(await parties.ListAsync(true));
        var flows = new DocumentFlowService(business, db); var flow = await flows.GetDraftAsync("contract");
        flow.Stages[0].Label = "业务草稿"; await flows.PublishAsync(flow, Guid.NewGuid());
        Assert.Equal("业务草稿", (await flows.GetPublishedAsync("contract")).Stages[0].Label);
        await Assert.ThrowsAsync<RuleViolation>(() => new SigningPartyService(system, db).ListAsync(true));
        await Assert.ThrowsAsync<RuleViolation>(() => new SigningPartyService(system, db).SaveAsync(new(), Guid.NewGuid()));
        await Assert.ThrowsAsync<RuleViolation>(() => new DocumentFlowService(system, db).GetDraftAsync("contract"));
        await Assert.ThrowsAsync<RuleViolation>(() => new DocumentFlowService(system, db).PublishAsync(flow, Guid.NewGuid()));
        await Assert.ThrowsAsync<RuleViolation>(() => new SystemDisplaySettingsService(business, db).SaveLanguageAsync(new("en-US"), Guid.NewGuid()));
        await new SystemDisplaySettingsService(system, db).SaveLanguageAsync(new("en-US"), Guid.NewGuid());
        await Assert.ThrowsAsync<RuleViolation>(() => new DocumentNumberService(business, db).GetAsync());
        await Assert.ThrowsAsync<RuleViolation>(() => new ShipmentService(business, db).PolicyAsync());
        Assert.Equal("business", RoleAuthorization.Module("business.setting"));
        Assert.Equal("business", RoleAuthorization.Module("system.number"));
        Assert.Equal("business", RoleAuthorization.Module("system.delivery"));
    });

}
