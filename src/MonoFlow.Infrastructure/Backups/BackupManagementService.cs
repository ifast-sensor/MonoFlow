using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Npgsql;
namespace MonoFlow.Infrastructure;
// 手动作业读业务库，定时归档经受保护的控制服务读取；统一列表和恢复入口，保留各自来源及清理语义。
public sealed class BackupManagementService(ICurrentUser current,Database database,LocalFileStorage storage,string directory,string? restoreAdmin=null,ILogger<BackupManagementService>? logger=null,ServerRecoveryClient? recovery=null):IBackupManagementService
{
 readonly ServerRecoveryClient serverRecovery=recovery??new(directory);
 readonly ILogger<BackupManagementService> log=logger??NullLogger<BackupManagementService>.Instance;
 async Task<T> Run<T>(Func<IWorkspace,Actor,Task<T>> work){var user=await current.GetIdAsync();return await database.RunBusinessAsync(async db=>{var actor=await db.ActorAsync(user);actor.Require("system.backup");if(actor.IsCustomer)throw new RuleViolation("仅内部账号可使用系统运维。");await db.LockSalesAsync(actor.CompanyId);return await work(db,actor);});}
 Task Authorize()=>Run((_,_)=>Task.FromResult(true));
 public async Task<ScheduledBackupStatus> ScheduledStatusAsync(){await Authorize();return await serverRecovery.ScheduledStatusAsync();}
 public async Task<BackupStorageInfo> StorageAsync()
 {
  await Authorize();
  return new(Path.GetFullPath(directory));
 }
 public async Task<BackupDetails> DetailsAsync(Guid id)
 {
  var backup=await Run((db,a)=>db.BackupSetAsync(a,id));
  return backup is null?await serverRecovery.ScheduledDetailsAsync(id):await ReadDetailsAsync(backup);
 }
 internal static async Task<BackupDetails> ReadDetailsAsync(BackupSet backup)
 {
  if(string.IsNullOrWhiteSpace(backup.Bundle))return new(backup.Id,"",null,null,"该备份尚未生成完整目录。");
  long? bytes=null;
  try
  {
   var root=Path.GetFullPath(backup.Bundle);
   var dump=new FileInfo(Path.Combine(root,"database.dump"));
   if(!dump.Exists||dump.Attributes.HasFlag(FileAttributes.ReparsePoint))return new(backup.Id,root,null,null,"备份归档不存在或不可读取，请检查服务器目录。");
   bytes=dump.Length;
   var manifest=new FileInfo(Path.Combine(root,"manifest.json"));
   if(!manifest.Exists||manifest.Length>64*1024*1024||manifest.Attributes.HasFlag(FileAttributes.ReparsePoint))return new(backup.Id,root,bytes,null,"备份清单不存在或无法读取，请检查服务器目录。");
   await using var input=manifest.OpenRead();using var json=await JsonDocument.ParseAsync(input);
   if(!json.RootElement.TryGetProperty("schemaVersion",out var version)||!version.TryGetInt32(out var number)||number!=2||!json.RootElement.TryGetProperty("files",out var files)||files.ValueKind!=JsonValueKind.Array)
    return new(backup.Id,root,bytes,null,"备份清单格式无法识别，请检查备份完整性。");
   return new(backup.Id,root,bytes,files.GetArrayLength(),"");
  }
  catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
  {
   return new(backup.Id,backup.Bundle,bytes,null,"备份目录或清单无法读取，请检查服务器目录和权限。");
  }
 }
 public async Task<ServerRecoveryStatus> RecoveryStatusAsync(){await Authorize();return await serverRecovery.StatusAsync();}
 public async Task<ServerRecoveryStatus> SubmitRecoveryAsync(Guid backup,Guid key,string confirmation)
 {
  await Authorize();
  if(confirmation!="覆盖线上数据")throw new RuleViolation("请输入“覆盖线上数据”确认恢复。");
  if(key==Guid.Empty)throw new RuleViolation("缺少恢复提交标识。");
  // Keep the same key after an uncertain response. The external controller owns durable idempotency.
  var status=await serverRecovery.StatusAsync();
  if(status.Job is { } prior&&prior.Id==key&&prior.BackupId==backup)return status;
  if(!status.Available)throw new RuleViolation(status.Message);
  await using var lease=await BeginOperation();
  var source=await Run(async(db,a)=>{
   var row=await db.BackupSetAsync(a,backup);
   if(row is not null&&row.State!="ready")throw new RuleViolation("只能恢复已生成的完整备份。");
   return (Backup:row,Actor:a.Id);
  });
  if(source.Backup is not null)return await serverRecovery.SubmitAsync(key,backup,source.Actor,source.Backup.Bundle);
  var scheduled=await ScheduledRecord(backup);
  if(scheduled.State!="ready")throw new RuleViolation("只能恢复已生成的完整备份。");
  return await serverRecovery.SubmitScheduledAsync(key,backup,source.Actor,scheduled);
 }
 Task Recover()=>Run(async(db,a)=>{await db.RecoverInterruptedBackupJobsAsync(a);return true;});
 async Task<NpgsqlConnection> BeginOperation()
 {
  await Authorize();
  if((await serverRecovery.StatusAsync()).Job is { IsActive:true })throw new RuleViolation("已有恢复任务正在执行，请等待完成后刷新。");
  var lease=await BackupOperationLease.TryAcquireAsync(database.ConnectionString)??throw new RuleViolation("已有备份或恢复演练运行中，请稍后刷新。");
  try{await Recover();return lease;}catch{await lease.DisposeAsync();throw;}
 }
 public async Task<IReadOnlyList<BackupSet>> ListAsync()
 {
  await Authorize();
  await using(var lease=await BackupOperationLease.TryAcquireAsync(database.ConnectionString))if(lease is not null)await Recover();
  var rows=await Run((db,a)=>db.BackupSetsAsync(a));foreach(var row in rows)row.Bundle="";
  var scheduled=await serverRecovery.ScheduledStatusAsync();
  return rows.Concat(scheduled is {Available:true,CanManage:true}?scheduled.Records.Select(x=>x.ToBackupSet()):[]).OrderByDescending(x=>x.CreatedAt).Take(100).ToArray();
 }
 public Task<IReadOnlyList<RestoreDrill>> DrillsAsync()=>Run((db,a)=>db.RestoreDrillsAsync(a));
 async Task<ScheduledBackupRecord> ScheduledRecord(Guid id)
 {
  var status=await serverRecovery.ScheduledStatusAsync();
  if(!status.Available||!status.CanManage)throw new RuleViolation("定时备份管理暂不可用，请检查服务器控制服务是否已升级。");
  return status.Records.SingleOrDefault(x=>x.Id==id)??throw new RuleViolation("定时备份已不在当前列表，请刷新后重新选择。");
 }
 public async Task<IReadOnlyList<DeletePreview>> PreviewCleanupAsync(IReadOnlyList<DeleteItem> items)
 {
  var manual=await Run((db,a)=>db.PreviewBackupCleanupAsync(a,items));
  var scheduled=await serverRecovery.ScheduledStatusAsync();
  var matches=scheduled is {Available:true,CanManage:true}?scheduled.Records.Where(x=>items.Any(i=>i.Id==x.Id)).ToDictionary(x=>x.Id):[];
  if(matches.Count==0)return manual;
  if(matches.Count!=items.Count)return items.Select(x=>new DeletePreview(x.Id,"备份","定时备份删除文件，手动备份清理记录，请分别选择同一来源。" )).ToArray();
  var active=(await serverRecovery.StatusAsync()).Job?.IsActive==true;
  return items.Select(item=>{
   var row=matches[item.Id];
   return new DeletePreview(item.Id,row.Name,active?"恢复任务正在运行，不能清理备份。":scheduled.Running?"定时备份正在运行，请等待完成。":row.Version!=item.Version?"备份包已变化，请刷新后重新选择。":"")
   {Action="delete_scheduled_bundle",Explanation="删除服务器上的这份定时备份文件（含数据库、附件、配置和密钥），清理后不可用它恢复；不会删除第二存储镜像。"};
  }).ToArray();
 }
 public async Task<int> CleanupAsync(IReadOnlyList<DeleteItem> items,IReadOnlyDictionary<Guid,string> expectedActions)
 {
  await using var lease=await BeginOperation();
  var plan=await PreviewCleanupAsync(items);
  if(plan.Any(p=>!p.Allowed)||expectedActions.Count!=items.Count||plan.Any(p=>!expectedActions.TryGetValue(p.Id,out var action)||action!=p.Action))throw new RuleViolation("记录状态已变化，请重新检查后确认；本次未清理任何记录。");
  if(plan.All(p=>p.Action=="delete_scheduled_bundle"))
  {
   var actor=await Run((_,a)=>Task.FromResult(a));
   var removed=await serverRecovery.CleanupScheduledAsync(items,actor.Id);
   await Run(async(db,a)=>{await db.RecordScheduledBackupCleanupAsync(a,items);return true;});
   return removed;
  }
  return await Run(async(db,a)=>{
   var preview=await db.PreviewBackupCleanupAsync(a,items);
   if(preview.Any(p=>!p.Allowed)||expectedActions.Count!=items.Count||preview.Any(p=>!expectedActions.TryGetValue(p.Id,out var action)||action!=p.Action))throw new RuleViolation("记录状态已变化，请重新检查后确认；本次未清理任何记录。");
   await db.CleanupBackupSetsAsync(a,items);return items.Count;
  });
 }
 public async Task<RestoreReadiness> RestoreStatusAsync()
 {
  await Authorize();
  if(string.IsNullOrWhiteSpace(restoreAdmin))return new(false,"未配置隔离恢复连接，请由部署管理员设置 Backup:RestoreAdminConnection。");
  try
  {
   using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
   await using var admin=new NpgsqlConnection(restoreAdmin);await admin.OpenAsync(timeout.Token);
   var canCreate=await admin.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT rolsuper OR rolcreatedb FROM pg_roles WHERE rolname=current_user",cancellationToken:timeout.Token));
   if(!canCreate)return new(false,"恢复连接账号没有创建数据库的权限，请联系部署管理员。");
   await PgTool.CheckAsync("pg_restore",timeout.Token);
   return new(true,"隔离恢复已就绪");
  }
  catch(Exception ex)when(ex is not OutOfMemoryException)
  {
   log.LogWarning(ex,"Backup restore preflight failed");
   return new(false,"隔离恢复检查失败，请检查连接、数据库工具及服务日志。");
  }
 }
 public async Task<Guid> CreateAsync(Guid key)
 {
  await using var lease=await BeginOperation();
  var start=await Run(async(db,a)=>{var prior=await db.SalesResultAsync(a.Id,"backup.create",key,"backup-v1");if(prior is Guid old)return(Id:old,New:false);if(key==Guid.Empty)throw new RuleViolation("缺少提交标识。");var id=Guid.NewGuid();await db.AddBackupSetAsync(a,id);await db.RecordSalesResultAsync(a.Id,"backup.create",key,"backup-v1",id);return(Id:id,New:true);});if(!start.New)return start.Id;
  var bundle="";var error="";
  log.LogInformation("Backup {JobId} started",start.Id);
  try{bundle=await new BackupService(database,storage).CreateAsync(directory,database.ConnectionString);}
  catch(Exception ex)when(ex is not OutOfMemoryException){error=ex.GetType().Name;log.LogError(ex,"Backup {JobId} failed",start.Id);}
  try{await Run(async(db,a)=>{await db.FinishBackupSetAsync(a,start.Id,bundle,error);return true;});}
  catch(Exception ex)when(ex is not OutOfMemoryException){log.LogError(ex,"Backup {JobId} could not persist its final status; bundle {Bundle}",start.Id,bundle);throw new RuleViolation("任务结果未能登记，请刷新记录并检查服务日志。");}
  if(error.Length>0)throw new RuleViolation("备份未完成，失败记录已保留。请检查数据库工具与文件存储。");
  log.LogInformation("Backup {JobId} completed at {Bundle}",start.Id,bundle);return start.Id;
 }
 public async Task<Guid> VerifyRestoreAsync(Guid backup,Guid key)
 {
  var status=await RestoreStatusAsync();if(!status.Ready)throw new RuleViolation(status.Message);
  await using var lease=await BeginOperation();
  var start=await Run(async(db,a)=>{var prior=await db.SalesResultAsync(a.Id,"backup.restore",key,backup.ToString());if(prior is Guid old)return(Id:old,Bundle:"",New:false);if(key==Guid.Empty)throw new RuleViolation("缺少提交标识。");var source=await db.BackupSetAsync(a,backup)??throw new RuleViolation("备份不存在。");if(source.State!="ready")throw new RuleViolation("只能恢复已生成的完整备份。");var id=Guid.NewGuid();await db.AddRestoreDrillAsync(a,id,backup);await db.RecordSalesResultAsync(a.Id,"backup.restore",key,backup.ToString(),id);return(Id:id,Bundle:source.Bundle,New:true);});if(!start.New)return start.Id;
  var result="";var error="";log.LogInformation("Restore drill {JobId} started for backup {BackupId}",start.Id,backup);
  try{result=await new BackupService(database,storage).RestoreIsolatedAsync(start.Bundle,restoreAdmin!);}
  catch(Exception ex)when(ex is not OutOfMemoryException){error=ex.GetType().Name;log.LogError(ex,"Restore drill {JobId} failed for backup {BackupId}",start.Id,backup);}
  try{await Run(async(db,a)=>{await db.FinishRestoreDrillAsync(a,start.Id,result,error);return true;});}
  catch(Exception ex)when(ex is not OutOfMemoryException){log.LogError(ex,"Restore drill {JobId} could not persist its final status; result {Result}",start.Id,result);throw new RuleViolation("任务结果未能登记，请刷新记录并检查服务日志。");}
  if(error.Length>0)throw new RuleViolation("隔离恢复验证失败，原库未覆盖。请检查演练记录与部署日志。");
  log.LogInformation("Restore drill {JobId} completed: {Result}",start.Id,result);return start.Id;
 }
}
