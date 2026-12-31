using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class BackupManagementTests
{
    [PostgreSqlFact] public Task Backup_record_cleanup_retains_files_and_removes_only_selected_finished_history() => WithFixture(async f =>
    {
        var id = Guid.NewGuid(); var other = Guid.NewGuid(); var drill = Guid.NewGuid();
        var bundle = Path.Combine(f.Root, "retained-backup"); Directory.CreateDirectory(bundle);
        var file = Path.Combine(bundle, "database.dump"); await File.WriteAllTextAsync(file, "backup file must remain");
        await f.Sql.ExecuteAsync("INSERT INTO backup_sets(id,company_id,created_by,state,bundle,completed_at) VALUES(@id,@CompanyId,@UserId,'ready',@bundle,now()),(@other,@CompanyId,@UserId,'failed','',now()); INSERT INTO restore_drills(id,company_id,backup_id,created_by,state,completed_at) VALUES(@drill,@CompanyId,@id,@UserId,'verified',now())", new { id, other, drill, f.CompanyId, f.UserId, bundle });
        var row = (await f.Service.ListAsync()).Single(x => x.Id == id); var items = new[] { new DeleteItem(id, row.CleanupVersion) };
        var preview = Assert.Single(await f.Service.PreviewCleanupAsync(items)); Assert.True(preview.Allowed); Assert.Contains("文件保留", preview.Explanation);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Service.CleanupAsync([items[0], new(other, 1)], new Dictionary<Guid, string> { [id] = "clear_record", [other] = "clear_record" }));
        Assert.Equal(2, (await f.Service.ListAsync()).Count);
        await using (var lease = await BackupOperationLease.TryAcquireAsync(f.Connection))
        {
            Assert.NotNull(lease);
            await Assert.ThrowsAsync<RuleViolation>(() => f.Service.CleanupAsync(items, new Dictionary<Guid, string> { [id] = "clear_record" }));
        }
        Assert.Equal(1, await f.Service.CleanupAsync(items, new Dictionary<Guid, string> { [id] = "clear_record" }));
        Assert.Equal(other, Assert.Single(await f.Service.ListAsync()).Id); Assert.Empty(await f.Service.DrillsAsync());
        Assert.Equal("backup file must remain", await File.ReadAllTextAsync(file));
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='backup.record.delete'"));
    });

    [PostgreSqlFact] public Task Running_backups_and_active_restore_drills_cannot_be_selected_for_cleanup() => WithFixture(async f =>
    {
        var id = await f.SeedRunning();
        var row = await f.Sql.QuerySingleAsync<BackupSet>("SELECT * FROM backup_sets WHERE id=@id", new { id });
        Assert.False(Assert.Single(await f.Service.PreviewCleanupAsync([new(id, row.CleanupVersion)])).Allowed);
        await f.Sql.ExecuteAsync("UPDATE backup_sets SET state='ready',completed_at=now() WHERE id=@id", new { id });
        row = await f.Sql.QuerySingleAsync<BackupSet>("SELECT * FROM backup_sets WHERE id=@id", new { id });
        Assert.False(Assert.Single(await f.Service.PreviewCleanupAsync([new(id, row.CleanupVersion)])).Allowed);
        Assert.False(Assert.Single(await f.Service.PreviewCleanupAsync([new(Guid.NewGuid(), 1)])).Allowed);
    });
}
