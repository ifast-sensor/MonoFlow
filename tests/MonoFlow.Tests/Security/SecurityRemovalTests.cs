using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SecurityRemovalTests
{
    private sealed class User(Guid id) : ICurrentUser { public Task<Guid> GetIdAsync() => Task.FromResult(id); }

    [PostgreSqlFact]
    public async Task Removal_preserves_history_revokes_access_checks_versions_and_does_not_reseed_roles()
    {
        await WithDatabase(async (db, sql, ws, admin) =>
        {
            var role = new RoleInfo { Name = "Test editor", Grants = [new("customer.write", DataScope.All), new("customer.view", DataScope.All)] };
            await ws.SaveRoleAsync(role);
            var user = new UserEdit { Login = "editor", Name = "Historical editor", Password = "long-test-password", Roles = [role.Id] };
            await ws.SaveUserAsync(user);
            var managerRole = new RoleInfo { Name = "User manager", Grants = [new("system.user", DataScope.All)] };
            await ws.SaveRoleAsync(managerRole);
            var manager = new UserEdit { Login = "manager", Name = "Manager", Password = "long-test-password", Roles = [managerRole.Id] };
            await ws.SaveUserAsync(manager);
            var limitedManager = new WorkspaceService(new User(manager.Id), db);
            var lastAdmin = await Assert.ThrowsAsync<RuleViolation>(() => limitedManager.DeleteUserAsync(admin, 1));
            Assert.Contains("至少一个", lastAdmin.Message);
            Assert.True((await ws.MeAsync()).Has("system.role"));
            await Assert.ThrowsAsync<RuleViolation>(() => limitedManager.DeleteRoleAsync(role.Id, 1));
            var editor = new WorkspaceService(new User(user.Id), db);
            var customer = new Customer { Code = "HISTORY", Name = "History" };
            await editor.SaveCustomerAsync(customer);
            var auth = new AuthenticationService(db);
            var login = await auth.LoginAsync(user.Login, user.Password);
            Assert.NotNull(login);
            await Assert.ThrowsAsync<RuleViolation>(() => editor.DeleteUserAsync(admin, 1));
            await Assert.ThrowsAsync<RuleViolation>(() => ws.DeleteUserAsync(admin, 1));
            await Assert.ThrowsAsync<RuleViolation>(() => ws.DeleteRoleAsync(role.Id, 1));
            await Assert.ThrowsAsync<RuleViolation>(() => ws.DeleteUserAsync(user.Id, 99));
            Assert.NotNull(await auth.LoginAsync(user.Login, user.Password));
            await ws.DeleteUserAsync(user.Id, 1);
            Assert.DoesNotContain(await ws.UsersAsync(), x => x.Id == user.Id);
            Assert.Null(await auth.LoginAsync(user.Login, user.Password));
            Assert.False(await auth.IsActiveAsync(user.Id, login!.Value.Version));
            await Assert.ThrowsAsync<RuleViolation>(() => editor.MeAsync());
            user.Version = 2;
            await Assert.ThrowsAsync<RuleViolation>(() => ws.SaveUserAsync(user));
            Assert.Equal(user.Id, (await ws.CustomerAsync(customer.Id)).OwnerId);
            Assert.Contains(await ws.AuditAsync(), x => x.Actor == user.Name && x.Action == "customer.create");
            Assert.Equal(0, await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM user_roles WHERE user_id=@Id", user));
            await Assert.ThrowsAsync<RuleViolation>(() => ws.DeleteRoleAsync(role.Id, 99));
            Assert.NotEmpty((await ws.RolesAsync()).Single(x => x.Id == role.Id).Grants);
            await ws.DeleteRoleAsync(role.Id, 1);
            Assert.DoesNotContain(await ws.RolesAsync(), x => x.Id == role.Id);
            role.Version = 2;
            await Assert.ThrowsAsync<RuleViolation>(() => ws.SaveRoleAsync(role));
            var presets = (await ws.RolesAsync()).Where(x => x.Name is "系统管理员" or "业务数据管理员").ToList();
            Assert.Equal(2, presets.Count);
            Assert.Equal(PermissionCatalog.All.Count(p => !p.Code.StartsWith("system.") && p.Code != "business.setting"), presets.Single(x => x.Name == "业务数据管理员").Grants.Count);
            var presetIds = presets.Select(x => x.Id).OrderBy(x => x).ToArray();
            await db.MigrateAsync();
            Assert.Equal(presetIds, (await ws.RolesAsync()).Where(x => x.Name is "系统管理员" or "业务数据管理员").Select(x => x.Id).OrderBy(x => x).ToArray()); // 迁移不再补建预置角色。
            Assert.Contains(await ws.AuditAsync(), x => x.Action == "user.delete");
            Assert.Contains(await ws.AuditAsync(), x => x.Action == "role.delete");

            var company = Guid.NewGuid(); var foreignUser = Guid.NewGuid(); var foreignRole = Guid.NewGuid();
            await sql.ExecuteAsync("INSERT INTO companies VALUES(@company,'Other'); INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@foreignUser,@company,'foreign','Other','unused'); INSERT INTO roles(id,company_id,name) VALUES(@foreignRole,@company,'Other')", new { company, foreignUser, foreignRole });
            await Assert.ThrowsAsync<RuleViolation>(() => ws.DeleteUserAsync(foreignUser, 1));
            await Assert.ThrowsAsync<RuleViolation>(() => ws.DeleteRoleAsync(foreignRole, 1));
        });
    }

    [PostgreSqlFact]
    public async Task Audit_cleanup_requires_maintenance_permission_preview_and_preserves_recent_other_company_and_cleanup_records()
    {
        await WithDatabase(async (db, sql, ws, admin) =>
        {
            var role = new RoleInfo { Name = "Auditor", Grants = [new("system.audit", DataScope.All)] };
            await ws.SaveRoleAsync(role);
            var user = new UserEdit { Login = "auditor", Name = "Auditor", Password = "long-test-password", Roles = [role.Id] };
            await ws.SaveUserAsync(user);
            var auditor = new WorkspaceService(new User(user.Id), db);
            await Assert.ThrowsAsync<RuleViolation>(() => auditor.PreviewAuditCleanupAsync(365));
            await Assert.ThrowsAsync<RuleViolation>(() => ws.PreviewAuditCleanupAsync(29));
            var actor = await ws.MeAsync();
            var preview = await ws.PreviewAuditCleanupAsync(365);
            var cutoff = preview.Cutoff;
            await sql.ExecuteAsync("""
                INSERT INTO audit_log(company_id,actor_id,at,action,details) VALUES
                (@CompanyId,@Id,@cutoff-interval '1 second','old','{}'),
                (@CompanyId,@Id,@cutoff,'boundary','{}'),
                (@CompanyId,@Id,@cutoff-interval '1 year','audit.cleanup','{}');
                """, new { actor.CompanyId, actor.Id, cutoff });
            await Assert.ThrowsAsync<RuleViolation>(() => ws.CleanupAuditAsync(preview));
            preview = await ws.PreviewAuditCleanupAsync(365);
            Assert.Equal(1, preview.Rows);
            await Assert.ThrowsAsync<RuleViolation>(() => auditor.CleanupAuditAsync(preview));
            await Assert.ThrowsAsync<RuleViolation>(() => ws.CleanupAuditAsync(preview with { Cutoff = cutoff.AddDays(1) }));
            var company = Guid.NewGuid();
            await sql.ExecuteAsync("INSERT INTO companies VALUES(@company,'Other'); INSERT INTO audit_log(company_id,actor_id,at,action,details) VALUES(@company,@admin,@cutoff-interval '1 year','foreign','{}')", new { company, admin, cutoff });
            Assert.Equal(1, await ws.CleanupAuditAsync(preview));
            Assert.Equal(0, (await ws.PreviewAuditCleanupAsync(365)).Rows);
            Assert.Equal(1, await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='boundary'"));
            Assert.Equal(1, await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='foreign'"));
            Assert.Equal(2, await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='audit.cleanup'"));
            Assert.Contains(await ws.AuditAsync(), x => x.Action == "audit.cleanup" && x.Details.Contains("removed"));
            await Assert.ThrowsAsync<RuleViolation>(() => ws.CleanupAuditAsync(preview));
        });
    }

    private static async Task WithDatabase(Func<Database, NpgsqlConnection, WorkspaceService, Guid, Task> run)
    {
        var name = "monoflow_test_" + Guid.NewGuid().ToString("N");
        await using var root = new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));
        await root.OpenAsync(); await root.ExecuteAsync($"CREATE DATABASE {name}");
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(root.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
            await using var db = new Database(cs); await db.MigrateAsync(); await db.BootstrapAsync("admin", "Admin", "long-test-password");
            await using var sql = new NpgsqlConnection(cs); await sql.OpenAsync();
            var id = await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");
            await run(db, sql, new WorkspaceService(new User(id), db), id);
        }
        finally { NpgsqlConnection.ClearAllPools(); if (!TestDatabaseRetention.Enabled) await root.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)"); }
    }
}
