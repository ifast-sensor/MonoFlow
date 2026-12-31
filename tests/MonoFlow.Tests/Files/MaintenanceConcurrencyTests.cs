using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class MaintenanceConcurrencyTests
{
 [PostgreSqlFact]
 public Task Queries_bypass_file_cleanup_but_not_upgrade_and_cannot_write()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","admin","long-test-password");
  await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users");
  await using var fileLock=await sql.BeginTransactionAsync();
  await sql.ExecuteAsync("SELECT pg_advisory_xact_lock(723628152)",transaction:fileLock);
  Assert.Equal(user,(await db.QueryAsync(w=>w.ActorAsync(user)).WaitAsync(TimeSpan.FromSeconds(2))).Id);
  var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var write=db.RunBusinessAsync(w=>{entered.SetResult();return Task.FromResult(true);});
  await Task.Delay(100);Assert.False(entered.Task.IsCompleted);
  await fileLock.RollbackAsync();Assert.True(await write.WaitAsync(TimeSpan.FromSeconds(2)));
  var error=await Assert.ThrowsAsync<PostgresException>(()=>db.QueryAsync(async w=>{var actor=await w.ActorAsync(user);await w.ResetUserQuotaAsync(actor,user);return true;}));
  Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction,error.SqlState);
  await using var upgrade=await sql.BeginTransactionAsync();
  await sql.ExecuteAsync("SELECT pg_advisory_xact_lock(723628155)",transaction:upgrade);
  var query=db.QueryAsync(w=>w.ActorAsync(user));await Task.Delay(100);Assert.False(query.IsCompleted);
  await upgrade.RollbackAsync();Assert.Equal(user,(await query.WaitAsync(TimeSpan.FromSeconds(2))).Id);
 });

 [PostgreSqlFact]
 public Task File_open_is_protected_and_stream_does_not_hold_database_gate()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","admin","long-test-password");
  await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users");
  var file=await db.Files.WriteAsync(new MemoryStream("download survives cleanup"u8.ToArray()));
  File.SetLastWriteTimeUtc(db.Files.PathFor(file.Id),DateTime.UtcNow.AddDays(-2));
  var authorized=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var opening=db.OpenFileAsync(async unit=>{
   await unit.RunBusinessAsync(async w=>{var actor=await w.ActorAsync(user);await w.RecordMaintenanceAsync(actor,file.Id,"test.file.open",0,0);return true;});authorized.SetResult();await resume.Task;return file;
  },f=>f.Id);
  await authorized.Task.WaitAsync(TimeSpan.FromSeconds(2));
  try{Assert.Equal(0,(await new FileCleanupService(db).SweepAsync()).Removed);}
  finally{resume.SetResult();}
  var opened=await opening;await using var stream=opened.Content;
  Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE resource_id=@Id AND action='test.file.open'",file));
  await using(var tx=await sql.BeginTransactionAsync()){
   Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_xact_lock(723628152)",transaction:tx));await tx.RollbackAsync();
  }
  var cleanup=await new FileCleanupService(db).SweepAsync();
  using var buffer=new MemoryStream();await stream.CopyToAsync(buffer);
  Assert.Equal("download survives cleanup"u8.ToArray(),buffer.ToArray());
  // Unix keeps an unlinked open file readable; Windows refuses deletion until its handle closes.
  Assert.Equal(1,cleanup.Removed+cleanup.Failed);
 });

 [PostgreSqlFact]
 public Task Slow_cleanup_rolls_back_and_yields_the_gate_without_deleting_files()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","admin","long-test-password");
  await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  var company=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM companies");
  var file=await db.Files.WriteAsync(new MemoryStream("retained on timeout"u8.ToArray()));
  await sql.ExecuteAsync("INSERT INTO stored_files(id,company_id,name,content_type,size,sha256) VALUES(@Id,@company,'test.txt','text/plain',@Size,@Sha256)",new{file.Id,company,file.Size,file.Sha256});
  File.SetLastWriteTimeUtc(db.Files.PathFor(file.Id),DateTime.UtcNow.AddDays(-2));
  await using var blocking=await sql.BeginTransactionAsync();
  await sql.ExecuteAsync("SELECT id FROM stored_files WHERE id=@Id FOR UPDATE",file,blocking);
  var cleanup=await new FileCleanupService(db).SweepAsync().WaitAsync(TimeSpan.FromSeconds(4));
  Assert.Equal(0,cleanup.Removed);Assert.True(File.Exists(db.Files.PathFor(file.Id)));
  Assert.Null(await sql.ExecuteScalarAsync<DateTime?>("SELECT cleanup_after FROM stored_files WHERE id=@Id",file,blocking));
  await blocking.RollbackAsync();
  Assert.True(await db.RunBusinessAsync(w=>Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(2)));
 });
}
