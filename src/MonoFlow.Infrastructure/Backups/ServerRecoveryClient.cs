using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Infrastructure;

// The common contract does not expose a shell, administrator connection, or platform-specific command.
// Linux uses a socket-activated, root-owned controller; Windows remains an explicit manual fallback.
public sealed class ServerRecoveryClient
{
 internal const string SocketPath="/run/monoflow-recovery.sock";
 internal const string DefaultBackupRoot="/var/lib/monoflow/backups";
 readonly Func<string,Task<string>> send;
 readonly string backupRoot;
 readonly bool supported;
 static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
 // 备份目录由应用自己的配置决定；控制器在同一配置下按名字取包，所以这里不再要求路径等于默认值。
 public ServerRecoveryClient(string? backupRoot=null,bool enabled=true):this(Root(backupRoot),enabled&&OperatingSystem.IsLinux()&&File.Exists(SocketPath),ExchangeAsync){}
 internal ServerRecoveryClient(string backupRoot,bool supported,Func<string,Task<string>> send){this.backupRoot=backupRoot;this.supported=supported;this.send=send;}
 static string Root(string? value)=>string.IsNullOrWhiteSpace(value)?DefaultBackupRoot:Path.GetFullPath(value);
 public async Task<ScheduledBackupStatus> ScheduledStatusAsync()
 {
  if(!supported)return new(false,"当前环境未接入服务器定时备份状态，请由管理员检查部署。");
  try
  {
   using var response=JsonDocument.Parse(await send("{\"operation\":\"backup_status\"}"));
   if(response.RootElement.TryGetProperty("error",out _))return new(false,"定时备份状态暂不可用，请检查服务器控制服务是否已升级。");
   return response.RootElement.Deserialize<ScheduledBackupStatus>(Json)??throw new JsonException();
  }
  catch(Exception ex)when(ex is IOException or SocketException or OperationCanceledException or JsonException or InvalidOperationException)
  {return new(false,"定时备份状态暂不可用，请检查服务器控制服务是否已升级。");}
 }
 public async Task<BackupDetails> ScheduledDetailsAsync(Guid id)
 {
  using var response=await ArchiveCallAsync(new{operation="backup_details",id});
  return response.RootElement.Deserialize<BackupDetails>(Json)??throw new JsonException();
 }
 public async Task<int> CleanupScheduledAsync(IReadOnlyList<DeleteItem> items,Guid actorId)
 {
  using var response=await ArchiveCallAsync(new{operation="backup_cleanup",items,actorId});
  return response.RootElement.GetProperty("removed").GetInt32();
 }
 public Task<ServerRecoveryStatus> SubmitScheduledAsync(Guid id,Guid backupId,Guid actorId,ScheduledBackupRecord backup)
 {
  if(!supported||id==Guid.Empty||actorId==Guid.Empty||backup.Id!=backupId||!BackupBundle.ValidName(backup.Name))throw new RuleViolation("定时备份恢复参数无效，请刷新列表。");
  return CallAsync(new{operation="submit",id,backupId,actorId,bundle=backup.Name,source="scheduled",version=backup.Version});
 }
 async Task<JsonDocument> ArchiveCallAsync(object request)
 {
  if(!supported)throw new RuleViolation("当前环境未接入定时备份管理，请检查服务器控制服务。");
  try
  {
   var response=JsonDocument.Parse(await send(JsonSerializer.Serialize(request,Json)));
   if(response.RootElement.TryGetProperty("error",out var error)){var message=ArchiveError(error.GetString());response.Dispose();throw new RuleViolation(message);}
   return response;
  }
  catch(Exception ex)when(ex is IOException or SocketException or OperationCanceledException or JsonException)
  {throw new RuleViolation("定时备份操作结果尚未确认，请刷新列表核对后再操作。");}
 }
 static string ArchiveError(string? code)=>code switch{
  "backup_busy"=>"定时备份或备份清理正在运行，请等待完成后刷新。",
  "control_busy"=>"服务器正在处理其他备份或恢复操作，请稍后刷新。",
  "control_storage_denied" or "control_storage_failed"=>"控制服务无法访问备份目录或锁文件，请检查服务日志、目录权限和 ReadWritePaths 配置。",
  "invalid_operation" or "not_configured"=>"当前控制服务尚未支持定时备份管理，请更新完整部署配置。",
  "control_failed"=>"控制服务处理失败，请检查服务器控制服务日志；刷新核对删除结果后再操作。",
  "backup_missing"=>"定时备份已被清理或不存在，请刷新列表。",
  "backup_changed"=>"备份包已变化，请重新检查后确认。",
  "backup_incomplete"=>"备份包不完整，无法恢复。",
  "recovery_busy"=>"已有恢复任务正在执行，请等待完成后刷新。",
  "maintenance_active"=>"服务器仍处于维护状态，请联系管理员。",
  "cleanup_incomplete"=>"部分文件未能清理，请刷新列表核对实际结果，并检查服务器日志。",
  _=>"定时备份操作未能确认，请刷新核对；若备份任务正在运行，请等待完成，或检查控制服务是否已升级。"};
 public async Task<ServerRecoveryStatus> StatusAsync()
 {
  if(!supported)return new(false,OperatingSystem.IsWindows()?"当前服务器为 Windows，请使用 PowerShell 恢复脚本并手动停启。":OperatingSystem.IsLinux()?"当前 Linux 部署未配置页面恢复，请按备份详情中的手动恢复说明操作。":OperatingSystem.IsMacOS()?"当前服务器为 macOS 开发环境，请在目标 Windows 或 Linux 部署服务器执行恢复。":"当前服务器系统没有配套恢复入口，请联系部署管理员。",null);
  try{return await CallAsync(new{operation="status"});}
  catch(Exception ex)when(ex is IOException or SocketException or OperationCanceledException or JsonException or RuleViolation or InvalidOperationException or KeyNotFoundException)
  {return new(false,"恢复任务入口暂不可用，请联系部署管理员；不要重复提交恢复。",null);}
 }
 public Task<ServerRecoveryStatus> SubmitAsync(Guid id,Guid backupId,Guid actorId,string bundle)
 {
  if(!supported)throw new RuleViolation("当前环境未配置页面恢复，请使用服务器恢复说明。");
  if(id==Guid.Empty||backupId==Guid.Empty||actorId==Guid.Empty)throw new RuleViolation("缺少恢复提交标识。");
  var name=BundleName(bundle,backupRoot);
  return CallAsync(new{operation="submit",id,backupId,actorId,bundle=name});
 }
 internal static string BundleName(string bundle,string backupRoot)=>BundleProbe(bundle,backupRoot)??throw new RuleViolation("这个备份当前不能在页面恢复：目录不是应用生成的完整备份包、本机已不存在，或不在应用的备份目录里。");
 // 返回包名表示可以提交；null 表示不合格。页面按钮与提交共用同一判断，避免出现"能点但必然失败"。
 internal static string? BundleProbe(string bundle,string backupRoot)
 {
  if(!BackupBundle.Restorable(bundle))return null;
  var full=Path.GetFullPath(bundle);
  if(Path.GetDirectoryName(full)!=backupRoot)return null;
  return Path.GetFileName(full);
 }
 async Task<ServerRecoveryStatus> CallAsync(object request)
 {
  using var response=JsonDocument.Parse(await send(JsonSerializer.Serialize(request,Json)));
  var root=response.RootElement;
  if(root.TryGetProperty("error",out var error))throw new RuleViolation(error.GetString() switch{
   "recovery_busy"=>"已有恢复任务正在执行，请等待完成后刷新。",
   "maintenance_active"=>"服务器仍处于维护状态，请联系部署管理员检查上次恢复。",
   "request_conflict"=>"恢复提交标识已被使用，请刷新后核对任务。",
   "backup_missing" or "backup_changed" or "backup_incomplete"=>ArchiveError(error.GetString()),
   _=>"恢复任务未能确认，请刷新查询任务状态；不要重复提交。"});
  var available=root.GetProperty("available").GetBoolean();
  var job=root.GetProperty("job").Deserialize<ServerRecoveryJob>(Json);
  return new(available,available?"页面恢复已就绪":"当前环境未配置页面恢复，请使用服务器恢复说明。",job);
 }
 static async Task<string> ExchangeAsync(string request)
 {
  using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
  using var socket=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
  await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath),timeout.Token);
  await using var stream=new NetworkStream(socket,ownsSocket:false);
  await stream.WriteAsync(Encoding.UTF8.GetBytes(request+"\n"),timeout.Token);
  var bytes=new byte[128*1024];var length=0;
  while(length<bytes.Length)
  {
   var count=await stream.ReadAsync(bytes.AsMemory(length),timeout.Token);
   if(count==0)break;
   length+=count;
   if(Array.IndexOf(bytes,(byte)'\n',0,length)>=0)return Encoding.UTF8.GetString(bytes,0,length);
  }
  throw new IOException("Invalid recovery controller response");
 }
}
