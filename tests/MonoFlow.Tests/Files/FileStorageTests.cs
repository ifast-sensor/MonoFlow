using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Infrastructure;
using MonoFlow.Application;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed class FileStorageTests
{
 [PostgreSqlFact]
 public Task Automatic_cleanup_skips_busy_database_without_blocking_history_reads()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","admin","long-test-password");
  await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");
  var agent=new AgentService(new StorageUser(user),db,new ProposalRequestModel(new UnusedModel()));var chat=await agent.CreateAsync();
  await using var busy=await sql.BeginTransactionAsync();
  await sql.ExecuteAsync("SELECT pg_advisory_xact_lock_shared(723628152)",transaction:busy);
  // 清理必须在其他事务结束前返回，不能让等待的独占锁堵住新的历史查询。
  using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
  var result=await new FileCleanupService(db).SweepAsync(timeout.Token);
  Assert.Equal(0,result.Removed);
  Assert.NotNull(await agent.GetAsync(chat).WaitAsync(TimeSpan.FromSeconds(3)));
  await busy.RollbackAsync();
  Assert.Equal(0,(await new FileCleanupService(db).SweepAsync()).Removed);
 });
 [PostgreSqlFact]
 public Task Baseline_install_supports_file_access_under_non_admin_runtime_owner()=>DbUpMigrationTests.InEmptyDatabase(async cs=>
 {
  var role="file_runtime_"+Guid.NewGuid().ToString("N");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  var database=new NpgsqlConnectionStringBuilder(cs).Database!;var admin=await sql.ExecuteScalarAsync<string>("SELECT current_user");
  await sql.ExecuteAsync($"CREATE ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE; ALTER DATABASE {database} OWNER TO {role}; GRANT USAGE,CREATE ON SCHEMA public TO {role}");
  try
  {
   await sql.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS vector");
   var runtimeCs=new NpgsqlConnectionStringBuilder(cs){Username=role,Password=null}.ConnectionString;
   await using var db=new Database(cs);await using var runtime=new Database(runtimeCs,db.Files);
   await runtime.MigrateAsync();await runtime.BootstrapAsync("admin","admin","long-test-password");await runtime.MigrateAsync();
   string[] tables=["document_attachments","knowledge_versions","conversation_files","print_template_revisions","print_template_trial_files","product_images"];
   await using var limited=new NpgsqlConnection(runtimeCs);await limited.OpenAsync();
   Assert.False(await limited.ExecuteScalarAsync<bool>("SELECT rolsuper FROM pg_roles WHERE rolname=current_user"));
   foreach(var table in tables)Assert.Equal(0,await limited.ExecuteScalarAsync<int>($"SELECT count(*) FROM {table}_read"));
   var user=await limited.ExecuteScalarAsync<Guid>("SELECT id FROM users");var current=new StorageUser(user);var agent=new AgentService(current,runtime,new ProposalRequestModel(new UnusedModel()));
   var chat=await agent.CreateAsync();await agent.RenameAsync(chat,"普通运行账号验收");
   var files=new ConversationAttachmentService(current,runtime);var bytes=Encoding.UTF8.GetBytes("普通账号上传原件");var file=await files.UploadAsync(chat,Guid.NewGuid(),"check.txt",new MemoryStream(bytes));
   Assert.Equal(bytes,(await files.DownloadAsync(file)).Data);await agent.GetAsync(chat);await agent.ArchiveAsync(chat);await agent.RestoreAsync(chat);await agent.DeleteAsync(chat);
   Assert.Empty(await agent.ListAsync());Assert.Equal(0,await limited.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files_read"));
  }
  finally{await sql.ExecuteAsync($"REASSIGN OWNED BY {role} TO \"{admin}\"; DROP OWNED BY {role}; DROP ROLE {role}");}
 });
 sealed record StorageUser(Guid Id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(Id);}
 sealed class UnusedModel:IAgentModel
 {public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>throw new InvalidOperationException("No model call is needed for conversation management");}
 [PostgreSqlFact]
 public Task Cleanup_keeps_references_and_recent_uploads_and_removes_only_old_orphans()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","admin","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  var company=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM companies");var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users");var chat=Guid.NewGuid();await sql.ExecuteAsync("INSERT INTO agent_conversations(id,company_id,owner_id,title,security_stamp) VALUES(@chat,@company,@user,'cleanup','test')",new{chat,company,user});
  var bytes=Encoding.UTF8.GetBytes("kept history");var linked=Guid.NewGuid();await db.RunAsync(async w=>{var a=await w.ActorAsync(user);await w.AddConversationFileAsync(a,new(){Id=linked,ConversationId=chat,Sequence=1,Name="history.txt",ContentType="text/plain",Data=bytes,Sha256=Convert.ToHexString(SHA256.HashData(bytes)),Size=bytes.Length});return true;});
  var kept=await sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM conversation_files WHERE id=@linked",new{linked});var orphan=await db.Files.WriteAsync(new MemoryStream(bytes));var recent=await db.Files.WriteAsync(new MemoryStream(bytes));var registered=await db.Files.WriteAsync(new MemoryStream(bytes));
  await sql.ExecuteAsync("INSERT INTO stored_files(id,company_id,name,content_type,size,sha256) VALUES(@Id,@company,'orphan','text/plain',@Size,@Sha256);UPDATE stored_files SET created_at=now()-interval '2 days'",new{registered.Id,company,registered.Size,registered.Sha256});
  foreach(var id in new[]{kept,orphan.Id,registered.Id})File.SetLastWriteTimeUtc(db.Files.PathFor(id),DateTime.UtcNow.AddDays(-2));
  var temporary=db.Files.PathFor(Guid.NewGuid())+".upload";await File.WriteAllTextAsync(temporary,"interrupted");File.SetLastWriteTimeUtc(temporary,DateTime.UtcNow.AddDays(-2));
  var cleanup=new FileCleanupService(db);
  var actor=await db.RunAsync(w=>w.ActorAsync(user));
  // A previously registered orphan must not be offered by preview before its first full grace period.
  var estimate=await cleanup.EstimateAsync(actor);Assert.Equal(2,estimate.Files);
  Assert.Equal(2,await cleanup.CleanUnreferencedAsync());
  Assert.True(File.Exists(db.Files.PathFor(registered.Id)));
  Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT cleanup_after>now()+interval '23 hours' FROM stored_files WHERE id=@Id",registered));
  await sql.ExecuteAsync("UPDATE stored_files SET cleanup_after=now()-interval '1 second' WHERE id=@Id",registered);
  Assert.Equal(1,await cleanup.CleanUnreferencedAsync());Assert.True(File.Exists(db.Files.PathFor(kept)));Assert.True(File.Exists(db.Files.PathFor(recent.Id)));Assert.False(File.Exists(temporary));Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM stored_files"));
  Assert.Equal(bytes,await StoredFileTest.Read(db,sql,"conversation_files",linked));
  // Reattaching an old file after a manual preview invalidates its cleanup eligibility.
  await sql.ExecuteAsync("CREATE TEMP TABLE saved_reference AS SELECT * FROM conversation_files WHERE id=@linked; DELETE FROM conversation_files WHERE id=@linked",new{linked});
  Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT cleanup_after>now()+interval '23 hours' FROM stored_files WHERE id=@kept",new{kept}));
  Assert.Equal(0,await cleanup.CleanUnreferencedAsync());
  await sql.ExecuteAsync("UPDATE stored_files SET cleanup_after=now()-interval '1 second' WHERE id=@kept",new{kept});
  var stale=await cleanup.EstimateAsync(actor);Assert.Equal(1,stale.Files);
  await sql.ExecuteAsync("INSERT INTO conversation_files SELECT * FROM saved_reference");
  Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT cleanup_after IS NULL FROM stored_files WHERE id=@kept",new{kept}));
  Assert.Equal(0,(await cleanup.ExecuteAsync(actor,stale.Id)).Removed);
  Assert.Equal(bytes,await StoredFileTest.Read(db,sql,"conversation_files",linked));
 });
 [PostgreSqlFact]
 public Task Closed_conversation_cleanup_keeps_files_referenced_by_its_own_confirmed_proposal()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","admin","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  var company=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM companies");var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users");var chat=Guid.NewGuid();
  await sql.ExecuteAsync("INSERT INTO agent_conversations(id,company_id,owner_id,title,security_stamp) VALUES(@chat,@company,@user,'closed','test')",new{chat,company,user});
  var bytes=Encoding.UTF8.GetBytes("conversation evidence");var referenced=Guid.NewGuid();var unreferenced=Guid.NewGuid();
  await db.RunAsync(async w=>{var a=await w.ActorAsync(user);await w.AddConversationFileAsync(a,new(){Id=referenced,ConversationId=chat,Sequence=1,Name="referenced.txt",ContentType="text/plain",Data=bytes,Sha256=Convert.ToHexString(SHA256.HashData(bytes)),Size=bytes.Length});await w.AddConversationFileAsync(a,new(){Id=unreferenced,ConversationId=chat,Sequence=2,Name="unreferenced.txt",ContentType="text/plain",Data=bytes,Sha256=Convert.ToHexString(SHA256.HashData(bytes)),Size=bytes.Length});return true;});
  var referencedFile=await sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM conversation_files WHERE id=@referenced",new{referenced});var unreferencedFile=await sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM conversation_files WHERE id=@unreferenced",new{unreferenced});
  await sql.ExecuteAsync("""
   INSERT INTO agent_turns(id,company_id,conversation_id,input,state,policy_json,deadline,author_id,executor_user_id,sequence)
   VALUES(@turn,@company,@chat,'保留来源','ready','{}',now()+interval '1 hour',@user,@user,1);
   INSERT INTO agent_proposals(id,company_id,conversation_id,turn_id,kind,operation,payload_json,preview_json,hash,state,result_id,expires_at)
   VALUES(@proposal,@company,@chat,@turn,'quotation','create',@payload,'{}','hash','confirmed',@result,now()+interval '1 hour');
   UPDATE agent_conversations SET closed=true WHERE id=@chat;
   """,new{turn=Guid.NewGuid(),proposal=Guid.NewGuid(),result=Guid.NewGuid(),payload=JsonSerializer.Serialize(new{FileId=referenced}),company,chat,user});
  var result=await new FileCleanupService(db).SweepAsync();
  Assert.Equal(0,result.Removed);
  Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files WHERE id=@referenced",new{referenced}));
  Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files WHERE id=@unreferenced",new{unreferenced}));
  Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT cleanup_after IS NULL FROM stored_files WHERE id=@file",new{file=referencedFile}));
  Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT cleanup_after>now()+interval '23 hours' FROM stored_files WHERE id=@file",new{file=unreferencedFile}));
 });
 [Fact]
 public async Task Failed_write_never_publishes_a_partial_file()
 {
  var root=Directory.CreateTempSubdirectory("monoflow-file-write-").FullName;
  try{var storage=new LocalFileStorage(root);using var token=new CancellationTokenSource();token.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>storage.WriteAsync(new MemoryStream(new byte[100]),token.Token));Assert.Empty(Directory.EnumerateFiles(root));}
  finally{Directory.Delete(root,true);}
 }
}
