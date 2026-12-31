using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class BackupManagementTests
{
 [PostgreSqlFact]
 public Task Restore_resets_snapshot_jobs_preserves_files_and_allows_another_backup()=>WithFixture(async f=>
 {
  var workspace=new WorkspaceService(new User(f.UserId),f.Db);var category=new Category{Name="备份验收"};await workspace.SaveCategoryAsync(category);
  var product=new Product{CategoryId=category.Id,Code="BACKUP-P",Name="备份型号"};await workspace.SaveProductAsync(product);
  var imageBytes=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","product.png"));
  await workspace.UploadImageAsync(product.Id,(await workspace.ProductAsync(product.Id)).Version,new MemoryStream(imageBytes),"backup test");var image=(await workspace.ImagesAsync(product.Id)).Single().FileKey;
  var conversation=Guid.NewGuid();var attachment=Encoding.UTF8.GetBytes("会话资料：含标准规格和定制规格的备份验收");
  await f.Sql.ExecuteAsync("INSERT INTO agent_conversations(id,company_id,owner_id,title,security_stamp) VALUES(@conversation,@company,@user,'backup test','test')",new{conversation,company=f.CompanyId,user=f.UserId});
  await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.UserId);await db.AddConversationFileAsync(actor,new(){Id=Guid.NewGuid(),ConversationId=conversation,Sequence=1,Name="test.txt",ContentType="text/plain",Sha256=Convert.ToHexString(SHA256.HashData(attachment)),Size=attachment.Length,Data=attachment});return true;});
  Assert.True((await f.Service.RestoreStatusAsync()).Ready);
  var key=Guid.NewGuid();var backup=await f.Service.CreateAsync(key);Assert.Equal(backup,await f.Service.CreateAsync(key));Assert.Equal("ready",Assert.Single(await f.Service.ListAsync()).State);
  var drill=await f.Service.VerifyRestoreAsync(backup,Guid.NewGuid());Assert.Equal("verified",Assert.Single(await f.Service.DrillsAsync()).State);
  var resultFile=Assert.Single(Directory.GetFiles(f.Root,"restore-result.json",SearchOption.AllDirectories));using var result=JsonDocument.Parse(await File.ReadAllTextAsync(resultFile));
  var name=result.RootElement.GetProperty("database").GetString()!;f.Restored.Add(name);var files=result.RootElement.GetProperty("filesRoot").GetString()!;
  var cs=new NpgsqlConnectionStringBuilder(f.Connection){Database=name}.ConnectionString;await using var restoredDb=new Database(cs,new LocalFileStorage(files));await using var sql=new NpgsqlConnection(cs);
  Assert.Equal("failed",await sql.ExecuteScalarAsync<string>("SELECT state FROM backup_sets WHERE id=@backup",new{backup}));
  Assert.Equal("interrupted_by_restore",await sql.ExecuteScalarAsync<string>("SELECT error_code FROM backup_sets WHERE id=@backup",new{backup}));
  Assert.Equal(attachment,(await restoredDb.RunAsync(async db=>await db.ConversationFileAsync(await db.ActorAsync(f.UserId),await sql.ExecuteScalarAsync<Guid>("SELECT id FROM conversation_files"))))!.Data);Assert.Equal(imageBytes,await File.ReadAllBytesAsync(Path.Combine(files,image.ToString("N")+".bin")));
  Assert.NotNull(await new AuthenticationService(restoredDb).LoginAsync("admin","long-test-password"));
  var again=new BackupManagementService(new User(f.UserId),restoredDb,new LocalFileStorage(files),Path.Combine(f.Root,"again"));await again.CreateAsync(Guid.NewGuid());Assert.Contains(await again.ListAsync(),b=>b.State=="ready");
  Assert.Equal("ready",(await f.Service.ListAsync()).Single().State);Assert.Contains(f.Log.Entries,x=>x.Message.Contains(backup.ToString())&&x.Level==LogLevel.Information);
 });

 [PostgreSqlFact]
 public Task Live_owner_blocks_duplicate_jobs_and_crashed_owner_is_recovered_on_refresh()=>WithFixture(async f=>
 {
  await using var owner=new NpgsqlConnection(f.Connection);await owner.OpenAsync();await owner.ExecuteAsync("SELECT pg_advisory_lock(723628153)");
  var id=await f.SeedRunning();
  Assert.Equal("running",Assert.Single(await f.Service.ListAsync()).State);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Service.CreateAsync(Guid.NewGuid()));
  var scheduled=new BackupService(f.Db,f.Images);var scheduledRoot=Path.Combine(f.Root,"scheduled");
  await Assert.ThrowsAsync<InvalidOperationException>(()=>scheduled.CreateExclusiveAsync(scheduledRoot,f.Connection));
  Assert.False(Directory.Exists(scheduledRoot));
  // Simulate a process losing its dedicated connection, rather than guessing expiry from job age.
  await f.Sql.ExecuteAsync("SELECT pg_terminate_backend(@pid)",new{pid=owner.ProcessID});
  var row=Assert.Single(await f.Service.ListAsync());Assert.Equal(id,row.Id);Assert.Equal("failed",row.State);Assert.Equal("interrupted",row.ErrorCode);
  Assert.Equal("failed",Assert.Single(await f.Service.DrillsAsync()).State);
  await f.Service.CreateAsync(Guid.NewGuid());Assert.Contains(await f.Service.ListAsync(),b=>b.State=="ready");
  var bundle=await scheduled.CreateExclusiveAsync(scheduledRoot,f.Connection);Assert.True(File.Exists(Path.Combine(bundle,"manifest.json")));
 });

 [PostgreSqlFact]
 public Task Restore_preflight_rejects_missing_invalid_and_underprivileged_configuration_without_jobs()=>WithFixture(async f=>
 {
  var missing=new BackupManagementService(new User(f.UserId),f.Db,f.Images,f.Root);
  Assert.False((await missing.RestoreStatusAsync()).Ready);await Assert.ThrowsAsync<RuleViolation>(()=>missing.VerifyRestoreAsync(Guid.NewGuid(),Guid.NewGuid()));
  var invalid=new BackupManagementService(new User(f.UserId),f.Db,f.Images,f.Root,"not a connection",f.Log);Assert.False((await invalid.RestoreStatusAsync()).Ready);
  var role="backup_probe_"+Guid.NewGuid().ToString("N");
  await f.Sql.ExecuteAsync($"CREATE ROLE {role} LOGIN NOCREATEDB NOSUPERUSER");
  try
  {
   var restricted=new NpgsqlConnectionStringBuilder(f.Connection){Username=role,Database="postgres"}.ConnectionString;
   var service=new BackupManagementService(new User(f.UserId),f.Db,f.Images,f.Root,restricted);
   var status=await service.RestoreStatusAsync();Assert.False(status.Ready);Assert.Contains("创建数据库",status.Message);
  }
  finally{await f.Sql.ExecuteAsync($"DROP ROLE {role}");}
  Assert.Empty(await f.Service.DrillsAsync());Assert.Contains(f.Log.Entries,x=>x.Level==LogLevel.Warning&&x.Error is not null);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='system.backup'");
  await Assert.ThrowsAsync<RuleViolation>(missing.RestoreStatusAsync);
  await Assert.ThrowsAsync<RuleViolation>(missing.ScheduledStatusAsync);
 });

 [PostgreSqlFact]
 public Task Backup_failure_is_logged_recorded_and_does_not_block_retry()=>WithFixture(async f=>
 {
  var blocked=Path.Combine(f.Root,"not-a-directory");await File.WriteAllTextAsync(blocked,"test");
  var service=new BackupManagementService(new User(f.UserId),f.Db,f.Images,blocked,logger:f.Log);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.CreateAsync(Guid.NewGuid()));
  var failed=Assert.Single(await service.ListAsync());Assert.Equal("failed",failed.State);Assert.NotEmpty(failed.ErrorCode);
  Assert.Contains(f.Log.Entries,x=>x.Level==LogLevel.Error&&x.Error is IOException&&x.Message.Contains(failed.Id.ToString()));
  await f.Service.CreateAsync(Guid.NewGuid());Assert.Contains(await f.Service.ListAsync(),b=>b.State=="ready");
 });

 [PostgreSqlFact]
 public Task Corrupt_dump_is_rejected_and_restore_failure_preserves_the_source()=>WithFixture(async f=>
 {
  var backup=await f.Service.CreateAsync(Guid.NewGuid());var bundle=await f.Sql.ExecuteScalarAsync<string>("SELECT bundle FROM backup_sets WHERE id=@backup",new{backup});
  await File.AppendAllTextAsync(Path.Combine(bundle!,"database.dump"),"tamper");
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Service.VerifyRestoreAsync(backup,Guid.NewGuid()));
  Assert.Equal("failed",Assert.Single(await f.Service.DrillsAsync()).State);Assert.Empty(Directory.GetDirectories(f.Root,"restore-*",SearchOption.AllDirectories));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM users"));
  Assert.Contains(f.Log.Entries,x=>x.Level==LogLevel.Error&&x.Error?.Message=="Database checksum mismatch");
 });

 static Task WithFixture(Func<Fixture,Task> test)=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=new Fixture(cs);await f.Db.MigrateAsync();await f.Db.BootstrapAsync("admin","管理员","long-test-password");await f.Sql.OpenAsync();
  f.UserId=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM users");f.CompanyId=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM companies");
  try{await test(f);}finally
  {
   // All restored databases belong exclusively to this test's unique directory.
   foreach(var result in Directory.GetFiles(f.Root,"restore-result.json",SearchOption.AllDirectories))
   {using var json=JsonDocument.Parse(await File.ReadAllTextAsync(result));f.Restored.Add(json.RootElement.GetProperty("database").GetString()!);}
   foreach(var name in f.Restored){Assert.Matches("^monoflow_restore_[0-9a-f]{32}$",name);await f.Sql.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
   Directory.Delete(f.Root,true);
  }
 });
 sealed class Fixture(string cs):IAsyncDisposable
 {
  public string Connection=cs;public Database Db=new(cs);public NpgsqlConnection Sql=new(cs);public Guid UserId,CompanyId;
  public string Root=Directory.CreateTempSubdirectory("monoflow-backup-test-").FullName;
  public HashSet<string> Restored=[];public TestLog Log=new();public LocalFileStorage Images=>Db.Files;
  public BackupManagementService Service=>new(new User(UserId),Db,Images,Path.Combine(Root,"bundles"),Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"),Log);
  public async Task<Guid> SeedRunning()
  {
   var id=Guid.NewGuid();await Sql.ExecuteAsync("INSERT INTO backup_sets(id,company_id,created_by,state) VALUES(@id,@company,@user,'running'); INSERT INTO restore_drills(id,company_id,backup_id,created_by,state) VALUES(@drill,@company,@id,@user,'running')",new{id,company=CompanyId,user=UserId,drill=Guid.NewGuid()});return id;
  }
  public async ValueTask DisposeAsync(){await Sql.DisposeAsync();await Db.DisposeAsync();}
 }
 sealed class User(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
 sealed class TestLog:ILogger<BackupManagementService>
 {
  public List<(LogLevel Level,string Message,Exception? Error)> Entries=[];
  public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
  public bool IsEnabled(LogLevel level)=>true;
  public void Log<TState>(LogLevel level,EventId id,TState state,Exception? exception,Func<TState,Exception?,string> formatter)=>Entries.Add((level,formatter(state,exception),exception));
 }
}
