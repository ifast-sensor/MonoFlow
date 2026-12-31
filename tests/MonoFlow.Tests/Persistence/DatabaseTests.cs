using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

// Integration tests opt in explicitly; they create/drop only a uniquely named test database.
public sealed class DatabaseTests
{
    [Fact]
    public async Task Dedicated_operations_keep_configured_credentials_when_Npgsql_hides_them()
    {
        const string password = "test-only;quoted\"credential";
        var configured = new NpgsqlConnectionStringBuilder { Host = "localhost", Database = "credential_test", Username = "test", Password = password }.ConnectionString;
        await using var db = new Database(configured);
        Assert.True(string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(db.Source.ConnectionString).Password));
        Assert.Equal(password, new NpgsqlConnectionStringBuilder(db.ConnectionString).Password);
    }
    private static readonly string? AdminConnection = Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN");
    [PostgreSqlFact]
    public async Task PostgreSql_workflow_authorization_versions_and_rollback()
    {
        if (string.IsNullOrWhiteSpace(AdminConnection)) return;
        var name = "monoflow_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(AdminConnection); await admin.OpenAsync();
        await admin.ExecuteAsync($"CREATE DATABASE {name}");
        var cs = new NpgsqlConnectionStringBuilder(AdminConnection) { Database = name, Pooling = false }.ConnectionString;
        try
        {
            await using var db = new Database(cs); await db.MigrateAsync(); await db.MigrateAsync(); await db.BootstrapAsync("admin", "管理员", "long-test-password");
            var auth = new AuthenticationService(db); var login = await auth.LoginAsync("admin", "long-test-password"); Assert.NotNull(login);
            var current = new TestUser(login!.Value.Id); var service = new WorkspaceService(current, db);
            var me = await service.MeAsync(); var category = new Category { Name = "仪器" }; await service.SaveCategoryAsync(category);
            var categories = await service.CategoriesAsync(); category = Assert.Single(categories);
            var c = new Customer { Code = "C-001", Name = "客户一", Contacts = [new() { Name = "张工", Primary = true }], Addresses = [new() { Label = "工厂", Line = "上海", DefaultShipping = true }] }; await service.SaveCustomerAsync(c);
            var saved = await service.CustomerAsync(c.Id); Assert.Equal("张工", saved.Contacts[0].Name); Assert.Equal(1, saved.Version);
            var stale = await service.CustomerAsync(c.Id); saved.Name = "已修改"; await service.SaveCustomerAsync(saved);
            await Assert.ThrowsAsync<RuleViolation>(() => service.SaveCustomerAsync(stale));
            await Assert.ThrowsAsync<RuleViolation>(() => service.SaveCustomerAsync(new() { Code = "c-001", Name = "重复" }));
            var p = new Product { CategoryId = category.Id, Code = "USP-100", Name = "测厚仪" }; await service.SaveProductAsync(p);
            var p2 = new Product { CategoryId = category.Id, Code = "USP-200", Name = "测厚仪" }; await service.SaveProductAsync(p2);
            var alias1 = new AliasSubmission { ProductId = p.Id, Term = "USP", Source = "集成测试" };
            await service.SubmitAliasAsync(alias1);
            Assert.Empty(await service.ResolveAsync("USP"));
            await service.ReviewAliasAsync(alias1.Id, 1, p.Id, true, "明确映射", false);
            var alias2 = new AliasSubmission { ProductId = p2.Id, Term = "USP", Source = "集成测试" };
            await service.SubmitAliasAsync(alias2);
            await Assert.ThrowsAsync<RuleViolation>(() => service.ReviewAliasAsync(alias2.Id, 1, p2.Id, true, "泛称", false));
            await service.ReviewAliasAsync(alias2.Id, 1, p2.Id, true, "保留多候选", true);
            Assert.Equal(2, (await service.ResolveAsync("USP")).Count);
            var loaded = await service.ProductAsync(p.Id); await service.SetDefaultSkuPricesAsync(p.Id, loaded.Version, [new() { Minimum = 1, UnitPrice = 12800 }, new() { Minimum = 5, UnitPrice = 12000 }]);
            loaded = await service.ProductAsync(p.Id); Assert.Equal(1, loaded.DefaultSkuPriceVersion); Assert.Equal(12000, loaded.DefaultSkuPrices![1].UnitPrice);
            await service.SetDefaultSkuPricesAsync(p.Id, loaded.Version, [new() { Minimum = 1, UnitPrice = 11000 }]);
            await using var cdb = new NpgsqlConnection(cs); await cdb.OpenAsync();
            Assert.Equal(2, await cdb.ExecuteScalarAsync<int>("SELECT count(*) FROM sku_price_versions WHERE product_id=@Id", new{p.Id}));
            Assert.Equal(12800, await cdb.ExecuteScalarAsync<decimal>("SELECT (tiers_json->0->>'UnitPrice')::numeric FROM sku_price_versions WHERE product_id=@Id AND revision=1", new{p.Id}));
            var reader = new RoleInfo { Name = "仅型号", Grants = [new("product.view", DataScope.All), new("customer.view", DataScope.Owner), new("customer.write", DataScope.Owner)] }; await service.SaveRoleAsync(reader);
            var user = new UserEdit { Login = "reader", Name = "只读成员", Password = "reader-password-123", Roles = [reader.Id] }; await service.SaveUserAsync(user);
            var restricted = new WorkspaceService(new TestUser(user.Id), db); Assert.Empty((await restricted.CustomerPageAsync(new())).Items);
            await Assert.ThrowsAsync<RuleViolation>(() => restricted.CustomerAsync(c.Id));
            Assert.Null((await restricted.ProductAsync(p.Id)).DefaultSkuPrices);
            await Assert.ThrowsAsync<RuleViolation>(() => restricted.SetDefaultSkuPricesAsync(p.Id, 3, [new() { Minimum = 1, UnitPrice = 1 }]));
            var own = new Customer { Code = "C-OWN", Name = "本人负责", CompanyId = Guid.NewGuid(), OwnerId = me.Id }; await restricted.SaveCustomerAsync(own);
            Assert.Equal(user.Id, (await restricted.CustomerAsync(own.Id)).OwnerId);
            var noPrice = await restricted.ProductAsync(p.Id); noPrice.DefaultSkuPrices = [new() { Minimum = 1, UnitPrice = 1 }]; await Assert.ThrowsAsync<RuleViolation>(() => restricted.SaveProductAsync(noPrice));
            var existing = (await service.UsersAsync()).Single(u => u.Id == user.Id); await service.SaveUserAsync(new() { Id = user.Id, Login = user.Login, Name = user.Name, Version = existing.Version, Roles = existing.Roles, Active = false });
            await Assert.ThrowsAsync<RuleViolation>(() => restricted.ProductPageAsync(new())); Assert.Null(await auth.LoginAsync(user.Login, "reader-password-123"));
            var adminUser = (await service.UsersAsync()).Single(u => u.Id == me.Id);
            await Assert.ThrowsAsync<RuleViolation>(() => service.SaveUserAsync(new() { Id = me.Id, Login = adminUser.Login, Name = adminUser.Name, Version = adminUser.Version, Roles = [], Active = false }));
            Assert.True((await service.UsersAsync()).Single(u => u.Id == me.Id).Active);
            var adminRole = (await service.RolesAsync()).Single(r => r.Name == "系统管理员"); adminRole.Grants = [];
            await Assert.ThrowsAsync<RuleViolation>(() => service.SaveRoleAsync(adminRole));
            // Concurrent edits: exactly one update commits against the same version.
            var first = await service.CustomerAsync(c.Id); var second = await service.CustomerAsync(c.Id); first.Name = "A"; second.Name = "B";
            var outcomes = await Task.WhenAll(new[] { first, second }.Select(async item => { try { await service.SaveCustomerAsync(item); return true; } catch (RuleViolation) { return false; } }));
            Assert.Single(outcomes, x => x);
            category.ParentId = category.Id; await Assert.ThrowsAsync<RuleViolation>(() => service.SaveCategoryAsync(category));
            loaded = await service.ProductAsync(p.Id); loaded.Active = false; await service.SaveProductAsync(loaded); Assert.Single(await service.ResolveAsync("USP"));
            var auditor = await service.AuditAsync(); Assert.Contains(auditor, x => x.Action == "product.price.write");
        }
        finally { NpgsqlConnection.ClearAllPools(); if(!TestDatabaseRetention.Enabled)await admin.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)"); }
    }
    private sealed class TestUser(Guid id) : ICurrentUser { public Task<Guid> GetIdAsync() => Task.FromResult(id); }
}

public sealed class PostgreSqlFactAttribute : FactAttribute { public PostgreSqlFactAttribute() { if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"))) Skip = "Set MONOFLOW_TEST_ADMIN to run against a temporary PostgreSQL database."; } }
