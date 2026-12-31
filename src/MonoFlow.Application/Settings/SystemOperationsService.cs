using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class SystemHealth
{
 public DateTimeOffset SampledAt{get;set;}public long ExtractionQueued{get;set;}public long ExtractionRunning{get;set;}public long IndexQueued{get;set;}public long VectorQueued{get;set;}public long OutputsRunning{get;set;}public long OutboxPending{get;set;}public long OutboxFailed{get;set;}public DateTimeOffset? LastModelAt{get;set;}public string LastModelState{get;set;}="unknown";public long CacheBytes{get;set;}
}
public sealed class MaintenanceEstimate
{
 public Guid Id{get;set;}public long Rows{get;set;}public long Bytes{get;set;}public DateTimeOffset Cutoff{get;set;}public string State{get;set;}="estimated";public long Removed{get;set;}public DateTimeOffset CreatedAt{get;set;}
}
public partial interface IWorkspace
{
 Task<SystemHealth> SystemHealthAsync(Actor a);
 Task<MaintenanceEstimate> EstimatePageCacheAsync(Actor a,Guid id,DateTimeOffset cutoff);
 Task<MaintenanceEstimate?> MaintenanceEstimateAsync(Actor a,Guid id);
 Task ExecutePageCacheMaintenanceAsync(Actor a,MaintenanceEstimate estimate);
 Task RetryBusinessEventsAsync(Actor a);
 Task RetryBusinessIndexAsync(Actor a);
}
public sealed class SystemOperationsService(ICurrentUser current,IUnitOfWork database,ISystemRuntimeProbe? probe=null,IKnowledgeEmbedding? embedding=null)
{
 readonly BusinessExecutor run=new(current,database);
 static void Require(Actor a,string permission){a.Require(permission);if(a.IsCustomer)throw new RuleViolation("仅内部账号可使用系统运维。");}
 public async Task<SystemOverview> OverviewAsync()=>new(await GetAsync(),probe?.Get(),await TasksAsync());
 public Task<IReadOnlyList<TaskHealthRow>> TasksAsync()=>run.Read(async(db,a)=>
 {
  Require(a,"system.info");var rows=await db.TaskHealthAsync(a);
  // Error codes are operational hints, never raw exceptions or document contents.
  foreach(var row in rows)if(row.ErrorCode.Length>80||row.ErrorCode.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='_'&&c!='-'))row.ErrorCode="processing_failed";
  return rows;
 });
 public async Task<StorageOverview> StorageAsync()
 {
  var usage=await run.Read((db,a)=>{Require(a,"system.info");return db.StorageUsageAsync(a);});
  return new(usage,probe is null?null:await probe.StorageAsync());
 }
 public async Task<(EmbeddingRuntimeState Runtime,KnowledgeEmbeddingStatus Coverage)> SearchAsync()
 {
  var coverage=await run.Read((db,a)=>{Require(a,"system.model");return db.KnowledgeEmbeddingStatusAsync(a,embedding?.Profile.Id??"");});
  return(embedding?.State??new("not_configured","",0,""),coverage);
 }
 public Task<BackupHealth> BackupAsync()=>run.Read((db,a)=>{Require(a,"system.backup");return db.BackupHealthAsync(a);});
 public Task<SystemHealth> GetAsync()=>run.Read((db,a)=>{Require(a,"system.info");return db.SystemHealthAsync(a);});
 public Task<MaintenanceEstimate> EstimateAsync(int retentionDays)=>run.Write((db,a)=>{Require(a,"system.maintenance");if(retentionDays is <1 or >365)throw new RuleViolation("保留天数须为 1～365。");return db.EstimatePageCacheAsync(a,Guid.NewGuid(),DateTimeOffset.UtcNow.AddDays(-retentionDays));});
 public Task<MaintenanceEstimate> ExecuteAsync(Guid id)=>run.Write(async(db,a)=>{Require(a,"system.maintenance");var estimate=await db.MaintenanceEstimateAsync(a,id)??throw new RuleViolation("估算不存在或不属于当前操作者。");if(estimate.State=="completed")return estimate;if(estimate.CreatedAt<DateTimeOffset.UtcNow.AddMinutes(-15))throw new RuleViolation("估算已过期，请重新估算。");await db.ExecutePageCacheMaintenanceAsync(a,estimate);return(await db.MaintenanceEstimateAsync(a,id))!;});
 public Task RetryBusinessIndexAsync()=>run.Write(async(db,a)=>{Require(a,"system.maintenance");await db.RetryBusinessIndexAsync(a);return true;});
 public Task RetryEventsAsync()=>run.Write(async(db,a)=>{Require(a,"system.maintenance");await db.RetryBusinessEventsAsync(a);return true;});
}
