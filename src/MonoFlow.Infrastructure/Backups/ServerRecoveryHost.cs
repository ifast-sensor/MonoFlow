using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace MonoFlow.Infrastructure;

// Socket activation runs this entry point in a separate dotnet process, before Web DI or database startup.
public sealed class ServerRecoveryHost(RecoveryStateStore store,Func<string[],Task<string>> systemctl,Func<Task<bool>> available,Func<Task<MonoFlow.Application.ScheduledBackupStatus>>? backupStatus=null)
{
 internal ScheduledBackupCatalog? ScheduledBackups{get;init;}
 [DllImport("libc")]static extern uint geteuid();
 [DllImport("libc")]static extern uint umask(uint value);
 static readonly Regex BundleName=new(@"\Amonoflow-[0-9]{8}T[0-9]{6}-[a-f0-9]{8}\z");
 public async Task<object> HandleControlAsync(string input)
 {
  using var request=JsonDocument.Parse(input);var root=request.RootElement;
  if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("operation",out var action))throw new InvalidDataException("invalid_request");
  if(action.GetString()=="backup_status")
  {
   if(root.EnumerateObject().Count()!=1)throw new InvalidDataException("invalid_request");
   return backupStatus is null?new MonoFlow.Application.ScheduledBackupStatus(false,"当前环境未接入服务器定时备份状态，请由管理员检查部署。"):await backupStatus();
  }
  if(action.GetString()=="backup_details")
  {
   if(!root.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"id","operation"}))throw new InvalidDataException("invalid_request");
   return await (ScheduledBackups??throw new InvalidDataException("not_configured")).DetailsAsync(Id(root,"id"));
  }
  using var control=store.Lock("control");
  var job=store.Current();
  if(job is {IsActive:true}&&DateTimeOffset.UtcNow-job.CreatedAt>TimeSpan.FromSeconds(30))
  {
   // A CLI recovery also owns worker.lock, so it cannot be mistaken for a dead systemd task.
   try
   {
    using var worker=store.Lock("worker");
    if(!Active(await systemctl(["show","monoflow-recovery.service","--property=ActiveState","--value"])))
     store.Save(job=job with{State="failed",CompletedAt=DateTimeOffset.UtcNow,ErrorCode="interrupted"});
   }
   catch(IOException){}
  }
  if(action.GetString()=="status")return new{available=await available(),job=job?.Public()};
  if(action.GetString()=="backup_cleanup")
  {
   if(!root.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"actorId","items","operation"}))throw new InvalidDataException("invalid_request");
   if(job is {IsActive:true}||Active(await systemctl(["show","monoflow-recovery.service","--property=ActiveState","--value"])))throw new InvalidDataException("recovery_busy");
   if(RecoveryStateStore.ReadMaintenance(store.MaintenancePath) is not null)throw new InvalidDataException("maintenance_active");
   var items=root.GetProperty("items");if(items.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("invalid_request");
   var selected=items.EnumerateArray().Select(item=>{
    if(!item.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"id","version"}))throw new InvalidDataException("invalid_request");
    return new MonoFlow.Application.DeleteItem(Id(item,"id"),item.GetProperty("version").GetInt64());
   }).ToArray();
   using var worker=store.Lock("worker");
   return new{removed=(ScheduledBackups??throw new InvalidDataException("not_configured")).Cleanup(selected,Id(root,"actorId"),store)};
  }
  if(action.GetString()!="submit")throw new InvalidDataException("invalid_operation");
  var scheduled=root.TryGetProperty("source",out var source)&&source.GetString()=="scheduled";
  var expected=scheduled?new[]{"actorId","backupId","bundle","id","operation","source","version"}:new[]{"actorId","backupId","bundle","id","operation"};
  if(!root.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(expected))throw new InvalidDataException("invalid_request");
  var version=scheduled?root.GetProperty("version").GetInt64():0;
  var id=Id(root,"id");var backup=Id(root,"backupId");var actor=Id(root,"actorId");var bundle=root.GetProperty("bundle").GetString()??"";
  if(!BundleName.IsMatch(bundle))throw new InvalidDataException("invalid_bundle");
  if(store.Find(id) is { } previous)
  {
   if(previous.BackupId!=backup||previous.ActorId!=actor||previous.Bundle!=bundle||previous.Source!=(scheduled?"scheduled":"manual")||previous.BackupVersion!=version)throw new InvalidDataException("request_conflict");
   return new{available=await available(),job=previous.Public()};
  }
  if(job is {IsActive:true}||Active(await systemctl(["show","monoflow-recovery.service","--property=ActiveState","--value"])))throw new InvalidDataException("recovery_busy");
  if(RecoveryStateStore.ReadMaintenance(store.MaintenancePath) is not null)throw new InvalidDataException("maintenance_active");
  if(!await available())throw new InvalidDataException("not_configured");
  if(scheduled)
  {
   var catalog=ScheduledBackups??throw new InvalidDataException("not_configured");
   using var held=catalog.Lock();catalog.Resolve(bundle,version);
   if(MonoFlow.Application.BackupBundle.ScheduledId(bundle)!=backup)throw new InvalidDataException("invalid_bundle");
   job=new(id,backup,actor,bundle,"queued",DateTimeOffset.UtcNow){Source="scheduled",BackupVersion=version};store.Save(job);
  }
  else{job=new(id,backup,actor,bundle,"queued",DateTimeOffset.UtcNow);store.Save(job);}
  try{await systemctl(["start","--no-block","monoflow-recovery.service"]);}
  catch(Exception){store.Save(job=job with{State="failed",CompletedAt=DateTimeOffset.UtcNow,ErrorCode="dispatch_failed"});}
  return new{available=true,job=job.Public()};
 }
 static bool Active(string state)=>state is "active" or "activating" or "deactivating";
 internal static string ControlError(Exception error)
 {
  var code=error switch
  {
   InvalidDataException invalid=>invalid.Message,
   RecoveryLockBusyException=>"control_busy",
   UnauthorizedAccessException=>"control_storage_denied",
   IOException=>"control_storage_failed",
   JsonException=>"invalid_request",
   _=>"control_failed"
  };
  // Never log request bodies, backup contents or configuration values.
  Console.Error.WriteLine($"[recovery-control] error={code} type={error.GetType().Name} hresult=0x{error.HResult:X8}");
  return code;
 }
 static Guid Id(JsonElement root,string name)
 {
  var value=root.GetProperty(name).GetString();
  if(!Guid.TryParseExact(value,"D",out var id)||id==Guid.Empty||id.ToString()!=value)throw new InvalidDataException("invalid_id");return id;
 }
 public static async Task<int> RunCommandAsync(string[] args,IConfiguration configuration,string assembly)
 {
  if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException("Server recovery requires Linux; use the manual recovery command on Windows.");
  if(geteuid()!=0)throw new UnauthorizedAccessException("Run the server recovery command with sudo.");
  umask(0x3f); // 0077: jobs, configuration snapshots and failure logs stay private.
  var paths=new LinuxInstallationPaths(configuration);
  var store=new RecoveryStateStore(paths.Recovery);Directory.CreateDirectory(store.Root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupExecute|UnixFileMode.OtherExecute);
  RecoverySnapshot.ValidateDirectory(store.Root);
  File.SetUnixFileMode(store.Root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupExecute|UnixFileMode.OtherExecute);
  Task<string> Systemctl(string[] values)=>RecoveryProcess.RunAsync("/usr/bin/systemctl",values,CancellationToken.None);
  var monitor=new ScheduledBackupMonitor(paths,configuration,values=>RecoveryProcess.RunAsync("/usr/bin/systemctl",values,CancellationToken.None,TimeSpan.FromSeconds(5),new Dictionary<string,string>{{"LC_ALL","C"},{"TZ","UTC"}}));
  var host=new ServerRecoveryHost(store,Systemctl,async()=>Directory.Exists(configuration["Backup:Directory"]??paths.Backups)&&await Systemctl(["show","monoflow-recovery.service","--property=LoadState","--value"])=="loaded",monitor.ReadAsync){ScheduledBackups=new(paths.ScheduledBackups)};
  if(args.SequenceEqual(["--control"]))
  {
   object result;
   try
   {
    var input=new System.Text.StringBuilder();
    for(int ch;(ch=Console.Read())>=0&&ch!='\n';){if(input.Length>=16384)throw new InvalidDataException("invalid_request");input.Append((char)ch);}
    result=await host.HandleControlAsync(input.ToString());
   }
   catch(Exception e){result=new{error=ControlError(e)};}
   Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web)));return 0;
  }
  if(args.SequenceEqual(["--interrupted"]))
  {
   using var control=store.Lock("control");
   if(store.Current() is {IsActive:true} interrupted)
   {
    store.Save(interrupted with{State="failed",CompletedAt=DateTimeOffset.UtcNow,ErrorCode="interrupted"});
    if(RecoveryStateStore.ReadMaintenance(store.MaintenancePath) is { } state)store.Maintain(state with{Phase="failed"});
   }
   return 0;
  }
  if(args.Length==0||args.Contains("--help")||args.Contains("-h"))
  {
   Console.WriteLine("""
   用法：restore-linux.sh --check --bundle 完整备份目录
         restore-linux.sh --drill --bundle 完整备份目录 [--keep]
         restore-linux.sh --cutover --bundle 完整备份目录 --yes [--confirm] [--with-keys] [--with-config]
   --check 校验备份；--drill 在新库演练；--cutover 进入维护后恢复并切换，保留原库与原文件。
   不带 --yes 只显示计划。交互执行需输入“覆盖线上数据”；非交互执行需 --confirm。
   --preserve-damaged 兼容旧命令；现在每次恢复都保留原库，不要求原库能备份。
   --with-keys/--with-config 仅供管理员手动使用，要求完整的密钥和配置校验清单；监听配置保持不变。
   修复当前配置后：restore-linux.sh --resume --yes --confirm（重启、检查通过后解除维护）。
   nginx 不修改、不重载。最后重启 Web 时会短暂断连，失败保持维护。
   """);return 0;
  }
  var runner=new RecoveryRunner(configuration,assembly,store);
  if(args.SequenceEqual(["--resume","--yes","--confirm"]))
  {await runner.ResumeAsync(CancellationToken.None);return 0;}
  RecoveryJob job;
  if(args.SequenceEqual(["--run"]))
  {using var control=store.Lock("control");if(store.Current() is not {State:"queued"} queued)return 0;job=queued;}
  else
  {
   var options=ParseOptions(args);var bundle=ResolveBundle(options.Bundle,runner.Backups);
   if(options.Mode=="--check"){await BackupService.ValidateRecoveryBundleAsync(bundle);Console.WriteLine("备份完整性校验通过；未执行恢复。");return 0;}
   if(options.Mode=="--cutover")
   {
    Console.WriteLine("恢复备份："+bundle+"\n将进入维护、生成并验证新库与文件、切换配置并重启 Web；原库与文件保留。");
    if(!options.Yes)return 0;
    if(!options.Confirm){if(Console.IsInputRedirected)throw new InvalidOperationException("Non-interactive recovery requires --confirm.");Console.Write("输入 覆盖线上数据：");if(Console.ReadLine()!="覆盖线上数据")return 2;}
   }
   using(var control=store.Lock("control"))
   {
    if(store.Current() is {IsActive:true}||Active(await Systemctl(["show","monoflow-recovery.service","--property=ActiveState","--value"])))throw new InvalidOperationException("Recovery is already running.");
    job=new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),bundle,"queued",DateTimeOffset.UtcNow);store.Save(job);
   }
   await runner.RunAsync(job,CancellationToken.None,options.Mode=="--drill",options.Keep,options.WithKeys,options.WithConfig);return 0;
  }
  await runner.RunAsync(job,CancellationToken.None);return 0;
 }
 internal sealed record Options(string Mode,string? Bundle,bool Yes,bool Confirm,bool Keep,bool WithKeys,bool WithConfig);
 internal static Options ParseOptions(string[] args)
 {
  string mode="";string? bundle=null;bool yes=false,confirm=false,keep=false,keys=false,config=false;
  for(var i=0;i<args.Length;i++)switch(args[i])
  {
   case "--check":case "--drill":case "--cutover":if(mode.Length>0)throw new InvalidDataException("Choose one recovery mode.");mode=args[i];break;
   case "--bundle":if(++i==args.Length||bundle is not null)throw new InvalidDataException("Missing or duplicate bundle.");bundle=args[i];break;
   case "--yes":yes=true;break;case "--confirm":confirm=true;break;case "--keep":keep=true;break;
   case "--with-keys":keys=true;break;case "--with-config":config=true;break;case "--preserve-damaged":break;
   default:throw new InvalidDataException("Unknown recovery option.");
  }
  if(mode.Length==0||(keys||config)&&mode!="--cutover")throw new InvalidDataException("Invalid recovery mode.");
  return new(mode,bundle,yes,confirm,keep,keys,config);
 }
 internal static string ResolveBundle(string? input,string fallback)
 {
  var root=Path.GetFullPath(input??fallback);
  if(File.Exists(Path.Combine(root,"manifest.json")))return root;
  return Directory.EnumerateDirectories(root).Where(d=>BundleName.IsMatch(Path.GetFileName(d))&&File.Exists(Path.Combine(d,"manifest.json"))).OrderByDescending(Path.GetFileName,StringComparer.Ordinal).FirstOrDefault()??throw new DirectoryNotFoundException("No complete backup bundle found.");
 }
}
