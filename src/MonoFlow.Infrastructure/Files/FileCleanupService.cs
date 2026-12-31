using System.Collections.Concurrent;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// 统一物理回收：经过 24 小时保护期且无业务引用才可删除；执行时重新核对引用并避让业务锁。
public sealed class FileCleanupService(Database database):IFileCleanupBackend
{
 const string Unreferenced="NOT EXISTS(SELECT 1 FROM document_deletion_files r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM agent_access_uploads r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM document_attachments r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM knowledge_versions r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM conversation_files r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM print_template_revisions r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM print_template_trial_files r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM product_images r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM agent_artifact_files r WHERE r.file_id=f.id) AND NOT EXISTS(SELECT 1 FROM document_outputs o WHERE o.office_file_id=f.id OR o.pdf_file_id=f.id)";
 public sealed record Candidate(string Path,Guid Id,long Size,DateTime Modified);
 sealed record Ticket(Actor Actor,DateTimeOffset Expires,Candidate[] Files);
 readonly ConcurrentDictionary<Guid,Ticket> tickets=new();
 public static bool IsCandidate(string path,DateTime cutoff,IReadOnlySet<Guid> retained,out Guid id)
 {
  id=default;var name=Path.GetFileName(path);
  if(!(name.EndsWith(".bin",StringComparison.Ordinal)||name.EndsWith(".bin.upload",StringComparison.Ordinal))||!Guid.TryParseExact(name.Split('.')[0],"N",out id)||retained.Contains(id))return false;
  if(name!=id.ToString("N")+".bin"&&name!=id.ToString("N")+".bin.upload")return false;
  var info=new FileInfo(path);return info.Exists&&(info.Attributes&FileAttributes.ReparsePoint)==0&&info.LastWriteTimeUtc<cutoff;
 }
 Candidate[] Candidates(IReadOnlySet<Guid> retained)
 {
  if(!Directory.Exists(database.Files.Root))return [];
  var result=new List<Candidate>();var cutoff=DateTime.UtcNow.AddHours(-24);var scanned=0;var watch=System.Diagnostics.Stopwatch.StartNew();
  foreach(var path in Directory.EnumerateFiles(database.Files.Root))
  {
   if(result.Count>=10000||++scanned>100000||watch.Elapsed>TimeSpan.FromSeconds(3))break; // bounded batch; subsequent estimates handle the remainder
   if(IsCandidate(path,cutoff,retained,out var id)){var info=new FileInfo(path);result.Add(new(path,id,info.Length,info.LastWriteTimeUtc));}
  }
  return result.ToArray();
 }
 public async Task<FileCleanupPreview> EstimateAsync(Actor actor)
 {
  using var operation=database.EnterOperation();
  await using var connection=await database.Source.OpenConnectionAsync();
  var retained=(await connection.QueryAsync<Guid>("SELECT f.id FROM stored_files f WHERE NOT(coalesce(f.cleanup_after<=now(),false) AND "+Unreferenced+")")).ToHashSet();
  var candidates=Candidates(retained);var now=DateTimeOffset.UtcNow;
  foreach(var pair in tickets)if(pair.Value.Expires<=now||pair.Value.Actor.Id==actor.Id)tickets.TryRemove(pair.Key,out _);
  if(tickets.Count>=256)throw new RuleViolation("维护预估较多，请稍后重试。");
  var id=Guid.NewGuid();tickets[id]=new(actor,now.AddMinutes(15),candidates);
  return new(id,now.AddMinutes(15),candidates.Length,candidates.Sum(c=>c.Size));
 }
 public async Task<FileCleanupResult> ExecuteAsync(Actor actor,Guid id)
 {
  if(!tickets.TryGetValue(id,out var ticket)||ticket.Actor.Id!=actor.Id||ticket.Actor.CompanyId!=actor.CompanyId||ticket.Expires<=DateTimeOffset.UtcNow)throw new RuleViolation("清理预估已过期或不属于当前操作者，请重新预估。");
  if(!tickets.TryRemove(id,out _))throw new RuleViolation("清理预估已执行，请重新预估。");
  return await CleanAsync(ticket.Files);
 }
 public Task<FileCleanupResult> SweepAsync(CancellationToken token=default)=>CleanAsync(null,token);
 public async Task<int> CleanUnreferencedAsync(CancellationToken token=default)=>checked((int)(await SweepAsync(token)).Removed);
 async Task<FileCleanupResult> CleanAsync(Candidate[]? approved,CancellationToken token=default)
 {
  using var operation=database.EnterOperation();
  var watch=System.Diagnostics.Stopwatch.StartNew();
  var ids=approved?.Select(c=>c.Id).Distinct().ToArray();
  var completed=await CleanRegistrationsAsync(ids,approved is not null,token);
  if(!completed)return new(0,0);
  // Directory traversal and physical I/O never hold the database-wide file gate.
  await using var connection=await database.Source.OpenConnectionAsync(token);
  var retained=(await connection.QueryAsync<Guid>(new CommandDefinition(
   "SELECT id FROM stored_files",cancellationToken:token))).ToHashSet();
  var candidates=approved??Candidates(retained);
  // 引用集合已固化，锁在删除前释放：待删文件已满 24 小时且按 id 命名，新上传既不在候选里也过不了时间闸门。
  long removed=0,failed=0,bytes=0;
  foreach(var candidate in candidates)
  {
   token.ThrowIfCancellationRequested();
   try
   {
    if(!IsCandidate(candidate.Path,DateTime.UtcNow.AddHours(-24),retained,out _))continue;
    var file=new FileInfo(candidate.Path);if(file.Length!=candidate.Size||file.LastWriteTimeUtc!=candidate.Modified)continue;
    file.Delete();removed++;bytes+=candidate.Size;
   }
   catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){failed++;}
  }
  Console.Error.WriteLine($"[file-cleanup] phase=files elapsed_ms={watch.ElapsedMilliseconds} candidates={candidates.Length} removed={removed} failed={failed}");
  return new(removed,failed,bytes);
 }
 // A sweep is a small transaction, with one deadline for the entire critical section.
 // Cancellation rolls back metadata and releases the gate before returning; no files are removed on timeout.
 async Task<bool> CleanRegistrationsAsync(Guid[]? ids,bool manual,CancellationToken token)
 {
  await using var connection=new Npgsql.NpgsqlConnection(new Npgsql.NpgsqlConnectionStringBuilder(database.ConnectionString){Pooling=false}.ConnectionString);
  await connection.OpenAsync(token);
  await using var tx=await connection.BeginTransactionAsync(token);
  if(!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
   $"SELECT pg_try_advisory_xact_lock_shared({DatabaseLocks.Upgrade})",transaction:tx,cancellationToken:token)))
  {
   if(manual)throw new RuleViolation("系统正在升级维护，请稍后重试。","maintenance_busy");
   return false;
  }
  // Find work before taking the exclusive gate; under the gate only recheck this bounded batch.
  CommandDefinition Plan(string sql,object? args=null)=>new(sql,args,tx,cancellationToken:token);
  var uploads=manual?Array.Empty<Guid>():(await connection.QueryAsync<Guid>(Plan("SELECT id FROM agent_access_uploads WHERE expires_at<=now() ORDER BY expires_at LIMIT 100"))).ToArray();
  var conversations=manual?Array.Empty<Guid>():(await connection.QueryAsync<Guid>(Plan(
   "SELECT c.id FROM agent_conversations c WHERE c.closed AND (EXISTS(SELECT 1 FROM agent_artifacts a WHERE a.conversation_id=c.id) OR EXISTS(SELECT 1 FROM conversation_files f WHERE f.conversation_id=c.id AND "+DisposableConversationFile+")) ORDER BY c.id LIMIT 10"))).ToArray();
  var mark=(await connection.QueryAsync<Guid>(Plan("SELECT f.id FROM stored_files f WHERE cleanup_after IS NULL AND "+Unreferenced+" ORDER BY f.id LIMIT 100"))).ToArray();
  var remove=(await connection.QueryAsync<Guid>(Plan("SELECT f.id FROM stored_files f WHERE f.cleanup_after<=now() AND "+Unreferenced+
   (ids is null?"":" AND f.id=ANY(@ids)")+" ORDER BY f.id LIMIT 100",new{ids}))).ToArray();
  if(!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
   $"SELECT pg_try_advisory_xact_lock({DatabaseLocks.Files})",transaction:tx,cancellationToken:token)))
  {
   if(manual)throw new RuleViolation("系统正在处理其他操作，请稍后重新预估清理。","maintenance_busy");
   return false;
  }
  using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
  budget.CancelAfter(TimeSpan.FromSeconds(1));
  var watch=System.Diagnostics.Stopwatch.StartNew();
  try
  {
   CommandDefinition Command(string sql,object? args=null)=>new(sql,args,tx,cancellationToken:budget.Token);
   if(!manual)
   {
    await connection.ExecuteAsync(Command("DELETE FROM agent_access_uploads WHERE expires_at<=now() AND id=ANY(@uploads)",new{uploads}));
    await PurgeClosedConversationsAsync(connection,tx,conversations,budget.Token);
   }
   await connection.ExecuteAsync(Command(
    "UPDATE stored_files f SET cleanup_after=clock_timestamp()+interval '24 hours' WHERE f.id=ANY(@mark) AND cleanup_after IS NULL AND "+Unreferenced,new{mark}));
   await connection.ExecuteAsync(Command(
    "DELETE FROM stored_files f WHERE f.id=ANY(@remove) AND f.cleanup_after<=now() AND "+Unreferenced,new{remove}));
   await tx.CommitAsync(budget.Token);
   Console.Error.WriteLine($"[file-cleanup] phase=metadata elapsed_ms={watch.ElapsedMilliseconds}");
   return true;
  }
  catch(Exception ex)when(budget.IsCancellationRequested && !token.IsCancellationRequested && ex is OperationCanceledException or Npgsql.NpgsqlException)
  {
   await tx.RollbackAsync(CancellationToken.None);
   Console.Error.WriteLine($"[file-cleanup] phase=metadata deferred=true elapsed_ms={watch.ElapsedMilliseconds}");
   if(manual)throw new RuleViolation("本次清理已让出业务资源，请稍后重新预估。","maintenance_busy");
   return false;
  }
 }
 // A conversation file can only be referenced by its own conversation. Scoping both checks keeps
 // the sweep off the company-wide JSON scan; GUIDs are serialized lowercase, so no lower() is needed.
 const string DisposableConversationFile="""
   NOT EXISTS(SELECT 1 FROM agent_proposals p WHERE p.company_id=f.company_id AND p.conversation_id=f.conversation_id
     AND p.state='confirmed' AND NOT(p.kind='artifact' AND p.operation='create')
     AND (strpos(p.payload_json,f.id::text)>0 OR strpos(p.preview_json,f.id::text)>0))
   AND NOT EXISTS(SELECT 1 FROM knowledge_versions v WHERE v.company_id=f.company_id
     AND v.origin_json->>'ConversationId'=f.conversation_id::text
     AND jsonb_path_exists(v.origin_json,'$.** ? (@ == $file)',jsonb_build_object('file',f.id::text)))
   """;
 static async Task PurgeClosedConversationsAsync(Npgsql.NpgsqlConnection connection,Npgsql.NpgsqlTransaction tx,Guid[] candidates,CancellationToken token)
 {
  if(candidates.Length==0)return;
  CommandDefinition Command(string sql,object? args=null)=>new(sql,args,tx,cancellationToken:token);
  var ids=(await connection.QueryAsync<Guid>(Command("SELECT c.id FROM agent_conversations c WHERE c.closed AND c.id=ANY(@candidates)",new{candidates}))).ToArray();
  if(ids.Length==0)return;
  await connection.ExecuteAsync(Command("DELETE FROM agent_artifact_files WHERE conversation_id=ANY(@ids); DELETE FROM agent_artifacts WHERE conversation_id=ANY(@ids)",new{ids}));
  var files=(await connection.QueryAsync<Guid>(Command("SELECT f.id FROM conversation_files f WHERE f.conversation_id=ANY(@ids) AND "+DisposableConversationFile,new{ids}))).ToArray();
  await connection.ExecuteAsync(Command("DELETE FROM agent_turn_files WHERE file_id=ANY(@files); DELETE FROM conversation_files WHERE id=ANY(@files)",new{files}));
 }

}
