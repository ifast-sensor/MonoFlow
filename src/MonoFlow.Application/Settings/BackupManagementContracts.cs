using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class BackupSet
{
 public Guid Id{get;set;}public string Bundle{get;set;}="";public string State{get;set;}="running";public string ErrorCode{get;set;}="";public DateTimeOffset CreatedAt{get;set;}public DateTimeOffset? CompletedAt{get;set;}
 public string Source{get;set;}="manual";
 public long CleanupVersion => (CompletedAt ?? CreatedAt).UtcTicks;
}
public sealed class RestoreDrill
{
 public Guid Id{get;set;}public Guid BackupId{get;set;}public string State{get;set;}="running";public string Result{get;set;}="";public string ErrorCode{get;set;}="";public DateTimeOffset CreatedAt{get;set;}
}
public sealed record RestoreReadiness(bool Ready,string Message);
public sealed record BackupStorageInfo(string Directory);
public sealed record ScheduledBackupRecord(string Name,DateTimeOffset CompletedAt)
{
 public Guid Id=>BackupBundle.ScheduledId(Name);
 public long Version=>CompletedAt.UtcTicks;
 public string State{get;init;}="ready";
 public BackupSet ToBackupSet()=>new(){Id=Id,Source="scheduled",State=State,CreatedAt=CompletedAt,CompletedAt=CompletedAt};
}
public sealed record ScheduledBackupStatus(bool Available,string Message)
{
 public bool CanManage{get;init;}
 public bool Installed{get;init;}public bool Enabled{get;init;}public bool TimerActive{get;init;}public bool Running{get;init;}
 public string Schedule{get;init;}="";public DateTimeOffset? NextRunAt{get;init;}public DateTimeOffset? LastAttemptAt{get;init;}
 public string Result{get;init;}="";public int ExitCode{get;init;}public string Directory{get;init;}="";
 public int RetentionDays{get;init;}public bool MirrorConfigured{get;init;}public IReadOnlyList<ScheduledBackupRecord> Records{get;init;}=[];
}
public sealed record BackupDetails(Guid Id,string Directory,long? DatabaseBytes,long? FileCount,string Notice){public string Source{get;init;}="manual";}
public sealed record ServerRecoveryJob(Guid Id,Guid BackupId,string State,DateTimeOffset CreatedAt,DateTimeOffset? CompletedAt,string ErrorCode)
{
 public bool IsActive=>State is "queued" or "running";
}
public sealed record ServerRecoveryStatus(bool Available,string Message,ServerRecoveryJob? Job);
public interface IBackupManagementService
{
 Task<ScheduledBackupStatus> ScheduledStatusAsync();
 Task<ServerRecoveryStatus> RecoveryStatusAsync();
 Task<ServerRecoveryStatus> SubmitRecoveryAsync(Guid backup,Guid key,string confirmation);
 Task<BackupStorageInfo> StorageAsync();
 Task<BackupDetails> DetailsAsync(Guid id);
 Task<RestoreReadiness> RestoreStatusAsync();
 Task<IReadOnlyList<BackupSet>> ListAsync();Task<IReadOnlyList<RestoreDrill>> DrillsAsync();Task<Guid> CreateAsync(Guid key);Task<Guid> VerifyRestoreAsync(Guid backup,Guid key);
 Task<IReadOnlyList<DeletePreview>> PreviewCleanupAsync(IReadOnlyList<DeleteItem> items);
 Task<int> CleanupAsync(IReadOnlyList<DeleteItem> items,IReadOnlyDictionary<Guid,string> expectedActions);
}
public partial interface IWorkspace
{
 Task<IReadOnlyList<BackupSet>> BackupSetsAsync(Actor a);Task<BackupSet?> BackupSetAsync(Actor a,Guid id);
 Task RecoverInterruptedBackupJobsAsync(Actor a);
 Task AddBackupSetAsync(Actor a,Guid id);Task FinishBackupSetAsync(Actor a,Guid id,string bundle,string error);
 Task<IReadOnlyList<RestoreDrill>> RestoreDrillsAsync(Actor a);Task AddRestoreDrillAsync(Actor a,Guid id,Guid backup);Task FinishRestoreDrillAsync(Actor a,Guid id,string result,string error);
 Task<IReadOnlyList<DeletePreview>> PreviewBackupCleanupAsync(Actor actor,IReadOnlyList<DeleteItem> items);
 Task CleanupBackupSetsAsync(Actor actor,IReadOnlyList<DeleteItem> items);
 Task RecordScheduledBackupCleanupAsync(Actor actor,IReadOnlyList<DeleteItem> items);
}
// 可恢复的备份包：应用生成的目录名，且本机确实含 manifest.json、database.dump 与 files/。
// 页面按钮与提交校验共用这一条规则，避免出现"能点但必然失败"。
public static class BackupBundle
{
 static readonly System.Text.RegularExpressions.Regex Name=new(@"\Amonoflow-[0-9]{8}T[0-9]{6}-[0-9a-f]{8}\z");
 // 定时包不依赖业务库登记；恢复数据库后仍能用同一标识找到原归档。
 public static Guid ScheduledId(string name)=>new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("scheduled:"+name)).AsSpan(0,16));
 public static bool ValidName(string name)=>Name.IsMatch(name);
 public static bool ShapeMatches(string bundle)=>!string.IsNullOrEmpty(bundle)&&bundle[0]=='/'&&!bundle.Contains("..")&&!bundle.Contains('\\')&&!bundle.Any(char.IsControl)&&Name.IsMatch(Path.GetFileName(bundle.TrimEnd('/')));
 public static bool Restorable(string bundle)=>ShapeMatches(bundle)&&Directory.Exists(bundle)&&File.Exists(Path.Combine(bundle,"manifest.json"))&&File.Exists(Path.Combine(bundle,"database.dump"))&&Directory.Exists(Path.Combine(bundle,"files"));
}
