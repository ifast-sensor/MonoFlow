using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record WorkQueueSnapshot(int Capacity,int Running,int Waiting,int WaitingUsers,DateTimeOffset? OldestWaitingAt);
public sealed record RuntimeSnapshot(DateTimeOffset SampledAt,string Version,TimeSpan Uptime,int CpuCores,double? CpuPercent,long WorkingSetBytes,long ManagedHeapBytes,long MemoryBudgetBytes,bool StorageWritable,long? DiskFreeBytes,long? DiskTotalBytes,DocumentResourcePolicy Resources,WorkQueueSnapshot Pdf,WorkQueueSnapshot Office,WorkQueueSnapshot? Embedding);
public sealed record StorageScan(DateTimeOffset SampledAt,long FileBytes,long BackupBytes,bool Complete);
public interface ISystemRuntimeProbe
{
 RuntimeSnapshot Get();
 Task<StorageScan> StorageAsync();
}
public interface IEmbeddingWorkStatus { WorkQueueSnapshot WorkStatus {get;} }
public sealed class StorageUsage
{
 public DateTimeOffset SampledAt{get;set;}
 public long RegisteredBytes{get;set;}public long RegisteredFiles{get;set;}
 public long AttachmentBytes{get;set;}public long KnowledgeBytes{get;set;}public long OutputBytes{get;set;}public long CacheBytes{get;set;}public long? DatabaseBytes{get;set;}
}
public sealed record SystemOverview(SystemHealth Tasks,RuntimeSnapshot? Runtime,IReadOnlyList<TaskHealthRow> Jobs);
public sealed record StorageOverview(StorageUsage Usage,StorageScan? Instance);
public sealed class TaskHealthRow
{
 public string Kind{get;set;}="";public long Queued{get;set;}public long Running{get;set;}public long Failed{get;set;}
 public DateTimeOffset? OldestWaitingAt{get;set;}public string ErrorCode{get;set;}="";
}
public sealed class BackupHealth
{
 public DateTimeOffset? LastSuccessAt{get;set;}public DateTimeOffset? LastVerifiedAt{get;set;}public Guid? VerifiedBackupId{get;set;}
 public long Failed{get;set;}public long Running{get;set;}
 public double? LastDurationSeconds{get;set;}
}
public sealed record FileCleanupPreview(Guid Id,DateTimeOffset ExpiresAt,long Files,long Bytes);
public sealed record FileCleanupResult(long Removed,long Failed,long Bytes=0);
public interface IFileMaintenance
{
 Task<FileCleanupPreview> EstimateAsync();
 Task<FileCleanupResult> ExecuteAsync(Guid id);
}
public partial interface IWorkspace
{
 Task<IReadOnlyList<TaskHealthRow>> TaskHealthAsync(Actor actor);
 Task<StorageUsage> StorageUsageAsync(Actor actor);
 Task<BackupHealth> BackupHealthAsync(Actor actor);
 Task RecordMaintenanceAsync(Actor actor,Guid id,string action,long files,long bytes);
}
