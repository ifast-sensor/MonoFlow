using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;

namespace MonoFlow.Tests;

public sealed class SqlMaintenanceTests
{
    [PostgreSqlFact]
    public Task Preview_rolls_back_and_execute_commits_every_statement() => WithFixture(async f =>
    {
        var first = await f.Role("before1");
        var second = await f.Role("before2");
        var sql = $"UPDATE roles SET name='after1' WHERE id='{first}'; UPDATE roles SET name='after2' WHERE id='{second}';";
        var preview = await f.Service.PreviewAsync(sql);
        Assert.Equal(2, preview.Statements.Count);
        Assert.All(preview.Statements, s => Assert.Equal(1L, s.Rows));
        Assert.Equal("before1", await f.Name(first));
        Assert.Equal("before2", await f.Name(second));
        var backup = await f.ReadyBackup();
        var run = await f.Service.ExecuteAsync(preview.Id, backup, SqlMaintenanceService.Confirmation);
        Assert.Equal("committed", run.State);
        Assert.Equal(2L, run.Rows);
        Assert.Equal("after1", await f.Name(first));
        Assert.Equal("after2", await f.Name(second));
    });

    [PostgreSqlFact]
    public Task Row_count_change_rolls_back_every_statement() => WithFixture(async f =>
    {
        var first = await f.Role("before1");
        var second = await f.Role("before2");
        var sql = $"UPDATE roles SET name='after1' WHERE id='{first}'; UPDATE roles SET name='after2' WHERE id='{second}';";
        var preview = await f.Service.PreviewAsync(sql);
        var backup = await f.ReadyBackup();
        await f.Sql.ExecuteAsync("DELETE FROM roles WHERE id=@second", new { second });
        var error = await Assert.ThrowsAsync<RuleViolation>(() => f.Service.ExecuteAsync(preview.Id, backup, SqlMaintenanceService.Confirmation));
        Assert.Equal("sql_rows_changed", error.Code);
        Assert.Equal("before1", await f.Name(first));
        Assert.Equal("failed", await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM maintenance_sql_jobs WHERE id=@id", new { id = preview.Id }));
    });

    [PostgreSqlFact]
    public Task Execution_requires_a_ready_backup_created_after_the_preview() => WithFixture(async f =>
    {
        var role = await f.Role("before");
        var sql = $"UPDATE roles SET name='after' WHERE id='{role}'";
        var stale = await f.ReadyBackup(DateTimeOffset.UtcNow.AddHours(-1));
        var preview = await f.Service.PreviewAsync(sql);
        var error = await Assert.ThrowsAsync<RuleViolation>(() => f.Service.ExecuteAsync(preview.Id, stale, SqlMaintenanceService.Confirmation));
        Assert.Equal("sql_backup_stale", error.Code);
        Assert.Equal("before", await f.Name(role));
        var again = await f.Service.PreviewAsync(sql);
        var fresh = await f.ReadyBackup();
        await f.Service.ExecuteAsync(again.Id, fresh, SqlMaintenanceService.Confirmation);
        Assert.Equal("after", await f.Name(role));
    });

    [PostgreSqlFact]
    public Task Update_and_delete_require_where_while_other_statements_are_allowed() => WithFixture(async f =>
    {
        var missing = await Assert.ThrowsAsync<RuleViolation>(() => f.Service.PreviewAsync("UPDATE roles SET name='x'"));
        Assert.Equal("sql_where_required", missing.Code);
        var other = await f.Service.PreviewAsync("SELECT 1");
        Assert.Single(other.Statements);
        Assert.Equal(SqlMaintenanceKind.Other, other.Statements[0].Kind);
        Assert.Equal(0L, other.TotalRows);
    });

    [PostgreSqlFact]
    public Task Set_constraints_is_executed_inside_the_preview_transaction() => WithFixture(async f =>
    {
        var preview = await f.Service.PreviewAsync("SET CONSTRAINTS ALL IMMEDIATE; SELECT 1");
        Assert.Equal(2, preview.Statements.Count);
        Assert.All(preview.Statements, s => Assert.Equal(SqlMaintenanceKind.Other, s.Kind));
        Assert.Equal(0L, preview.TotalRows);
    });

    [PostgreSqlFact]
    public Task Deferred_foreign_key_allows_remapping_parent_and_child_in_one_preview() => WithFixture(async f =>
    {
        await f.Sql.ExecuteAsync("CREATE TABLE probe_parent(company_id uuid NOT NULL,id uuid NOT NULL,product_id uuid NOT NULL,PRIMARY KEY(company_id,id),UNIQUE(company_id,id,product_id))");
        await f.Sql.ExecuteAsync("CREATE TABLE probe_child(company_id uuid NOT NULL,parent_id uuid NOT NULL,product_id uuid NOT NULL,CONSTRAINT probe_child_parent_fk FOREIGN KEY(company_id,parent_id,product_id) REFERENCES probe_parent(company_id,id,product_id) DEFERRABLE INITIALLY IMMEDIATE)");
        var parent = Guid.NewGuid();
        var oldProduct = Guid.NewGuid();
        var newProduct = Guid.NewGuid();
        await f.Sql.ExecuteAsync("INSERT INTO probe_parent VALUES(@CompanyId,@parent,@oldProduct)", new { f.CompanyId, parent, oldProduct });
        await f.Sql.ExecuteAsync("INSERT INTO probe_child VALUES(@CompanyId,@parent,@oldProduct)", new { f.CompanyId, parent, oldProduct });

        var sql = $"""
            SET CONSTRAINTS probe_child_parent_fk DEFERRED;
            UPDATE probe_parent SET product_id='{newProduct}' WHERE id='{parent}';
            UPDATE probe_child SET product_id='{newProduct}' WHERE parent_id='{parent}';
            """;
        var preview = await f.Service.PreviewAsync(sql);
        Assert.Equal(2L, preview.TotalRows);
        Assert.Equal(oldProduct, await f.Sql.ExecuteScalarAsync<Guid>("SELECT product_id FROM probe_parent WHERE id=@parent", new { parent }));

        var mismatch = await Assert.ThrowsAsync<RuleViolation>(() => f.Service.PreviewAsync($"""
            SET CONSTRAINTS probe_child_parent_fk DEFERRED;
            UPDATE probe_parent SET product_id='{newProduct}' WHERE id='{parent}';
            """));
        Assert.Equal("sql_statement_failed", mismatch.Code);
        Assert.Contains("23503", mismatch.Message);
    });

    static Task WithFixture(Func<Fixture, Task> test) => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = new Fixture(cs);
        await f.Db.MigrateAsync();
        await f.Db.BootstrapAsync("admin", "管理员", "long-test-password");
        f.UserId = await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM users");
        f.CompanyId = await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM companies");
        await test(f);
    });

    sealed class Fixture(string cs) : IAsyncDisposable
    {
        public Database Db = new(cs);
        public NpgsqlConnection Sql = new(cs);
        public Guid UserId, CompanyId;
        public SqlMaintenanceService Service => new(new User(UserId), Db);

        public async Task<Guid> Role(string name)
        {
            var id = Guid.NewGuid();
            await Sql.ExecuteAsync("INSERT INTO roles(id,company_id,name) VALUES(@id,@CompanyId,@name)", new { id, CompanyId, name });
            return id;
        }

        public Task<string?> Name(Guid id) => Sql.ExecuteScalarAsync<string>("SELECT name FROM roles WHERE id=@id", new { id });

        public async Task<Guid> ReadyBackup(DateTimeOffset? completedAt = null)
        {
            var id = Guid.NewGuid();
            await Sql.ExecuteAsync("INSERT INTO backup_sets(id,company_id,created_by,state,completed_at) VALUES(@id,@CompanyId,@UserId,'ready',@completedAt)", new { id, CompanyId, UserId, completedAt = completedAt ?? DateTimeOffset.UtcNow });
            return id;
        }

        public async ValueTask DisposeAsync()
        {
            await Sql.DisposeAsync();
            await Db.DisposeAsync();
        }
    }

    sealed class User(Guid id) : ICurrentUser { public Task<Guid> GetIdAsync() => Task.FromResult(id); }
}
