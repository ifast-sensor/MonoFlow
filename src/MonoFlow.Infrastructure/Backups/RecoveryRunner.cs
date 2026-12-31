using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace MonoFlow.Infrastructure;

internal sealed class RecoveryRunner(IConfiguration configuration,string assembly,RecoveryStateStore store)
{
 readonly LinuxInstallationPaths paths=new(configuration);
 string Data=>paths.Data;
 string Config=>paths.Config+"/monoflow.env";
 readonly string runtime=File.ReadAllText(new LinuxInstallationPaths(configuration).Config+"/dotnet").Trim();
 readonly string connection=configuration.GetConnectionString("MonoFlow")??throw new InvalidOperationException("Runtime connection missing.");
 readonly string storage=configuration["Storage:Root"]??throw new InvalidOperationException("Storage root missing.");
 public string Backups=>Path.GetFullPath(configuration["Backup:Directory"]??paths.Backups,AppContext.BaseDirectory);
 static Task<string> Command(string executable,string[] args,CancellationToken token,TimeSpan? timeout=null)=>RecoveryProcess.RunAsync(executable,args,token,timeout);
 async Task<string> Application(string user,string mode,Dictionary<string,string> settings,CancellationToken token)
 {
  settings["PATH"]=paths.Root+"/postgresql-18/bin:/usr/bin:/bin";
  settings["ConnectionStrings__MonoFlow"]=connection;
  return await RecoveryProcess.RunAsync("/usr/sbin/runuser",["-u",user,"--preserve-environment","--",runtime,assembly,mode],token,TimeSpan.FromHours(5),settings,Path.GetDirectoryName(assembly));
 }
 async Task<string> Admin(string sql,CancellationToken token)
 {
  var cs=new NpgsqlConnectionStringBuilder(connection);
  return await Command("/usr/sbin/runuser",["-u","monoflowpg","--",paths.Root+"/postgresql-18/bin/psql","-X","-Atq","-v","ON_ERROR_STOP=1","-h",cs.Host!,"-p",cs.Port.ToString(),"-d","postgres","-c",sql],token);
 }
 internal async Task RunAsync(RecoveryJob job,CancellationToken token,bool drill=false,bool keep=false,bool withKeys=false,bool withConfig=false)
 {
  if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException();
  using var worker=store.Lock("worker");
  var working=Path.Combine(store.Root,job.Id+".work");
  var snapshot=Path.Combine(working,"bundle");
  var output=Path.Combine(working,"output");
  RecoveryMaintenance? maintenance=null;
  try
  {
   store.Save(job=job with{State="running"});
   var catalog=job.Source=="scheduled"?new ScheduledBackupCatalog(paths.ScheduledBackups):null;
   using var archiveLease=catalog?.Lock();
   using var deployment=RecoveryFileLock.Acquire(paths.Config+"/deploy.lock");
   ValidateInstallation();
   Directory.CreateDirectory(working,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
   if(job.Source=="scheduled")
   {
    // 在锁内核对确认时的包版本并制作恢复副本；自动留存清理不能删除正在复制的源包。
    await RecoverySnapshot.CopyAsync(catalog!.Resolve(job.Bundle,job.BackupVersion),snapshot,token,withKeys||withConfig);
   }
   else
   {
    var source=Path.IsPathRooted(job.Bundle)?job.Bundle:Path.Combine(Backups,job.Bundle);
    await RecoverySnapshot.CopyAsync(source,snapshot,token,withKeys||withConfig);
   }
   await BackupService.ValidateRecoveryBundleAsync(snapshot);
   if(withKeys||withConfig)await VerifyExtrasAsync(snapshot,token);
   await CheckSpaceAsync(snapshot,output,token);
   if(!drill)
   {
    // Preserve the original environment before any switch. Original database and files remain intact.
    File.Copy(Config,Path.Combine(working,"monoflow.env.before"));
    if(File.Exists(Path.Combine(paths.App,ProductionSettings.FileName)))File.Copy(Path.Combine(paths.App,ProductionSettings.FileName),Path.Combine(working,ProductionSettings.FileName+".before"));
    if(withKeys)await RecoverySnapshot.CopyTreeAsync(Data+"/keys",Path.Combine(working,"keys.before"),token);
    maintenance=new(job.Id,"draining",Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),0);
    store.Maintain(maintenance);
    var active=await Command("/usr/bin/systemctl",["show","monoflow.service","--property=ActiveState","--value"],token);
    if(active is "inactive" or "failed")await Command("/usr/bin/systemctl",["start","monoflow.service"],token,TimeSpan.FromMinutes(2));
    var status=await WaitForWebAsync(maintenance,ready:false,token);
    maintenance=maintenance with{Phase="restoring",PreviousPid=status.Pid};store.Maintain(maintenance);
   }
   await CheckSpaceAsync(snapshot,output,token);
   // The private PostgreSQL installation uses peer authentication. Prepare as its OS administrator,
   // then verify as the application's actual OS identity, never SET ROLE as a substitute for login.
   await Command("/usr/bin/chmod",["711",working],token);
   await Command("/usr/bin/chown",["-R","monoflowpg:monoflow",snapshot],token);
   await Command("/usr/bin/chmod",["-R","u=rwX,g=rX,o=",snapshot],token);
   Directory.CreateDirectory(Path.GetDirectoryName(output)!,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupExecute|UnixFileMode.OtherExecute);
   Directory.CreateDirectory(output,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
   await Command("/usr/bin/chown",["monoflowpg:monoflowpg",output],token);
   var admin=new NpgsqlConnectionStringBuilder(connection){Database="postgres",Username="monoflowpg",Password=null,Pooling=false};
   var resultPath=await Application("monoflowpg","--prepare-server-recovery",new()
   {
    ["Recovery__Bundle"]=snapshot,["Recovery__Directory"]=output,["Recovery__AdminConnection"]=admin.ConnectionString
   },token);
   var prepared=BackupService.ReadRecoveryResult(resultPath);
   if(Path.GetDirectoryName(prepared.FilesRoot)!=output||Path.GetDirectoryName(resultPath)!=prepared.FilesRoot)throw new InvalidDataException("Unexpected recovery output.");
   await Command("/usr/bin/chown",["-R","monoflow:monoflow",output],token);
   await Application("monoflow","--verify-recovery-result",new(){["Recovery__Bundle"]=snapshot,["Recovery__Result"]=resultPath,["Recovery__AdminConnection"]=""},token);
   var result=BackupService.ReadRecoveryResult(resultPath);
   if(result!=prepared with{Status="ready_for_manual_switch"})throw new InvalidDataException("Recovery verification did not finish or changed its target.");
   if(drill)
   {
    if(!keep){await Admin("DROP DATABASE "+new NpgsqlCommandBuilder().QuoteIdentifier(result.Database),token);Directory.Delete(output,true);}
    else Console.WriteLine(resultPath);
   }
   else
   {
    // A single atomic env-file replacement selects the database AND matching files together.
    // Keep the HTTP listener configuration exactly as deployed.
    var current=await File.ReadAllTextAsync(Config,token);
    var selected=withConfig?await File.ReadAllTextAsync(Path.Combine(snapshot,"monoflow.env"),token):current;
    ValidateListenerUnchanged(current,selected);
    var target=new NpgsqlConnectionStringBuilder(connection){Database=result.Database};
    selected=SetEnvironment(selected,"ConnectionStrings__MonoFlow",target.ConnectionString);
    selected=SetEnvironment(selected,"Storage__Root",result.FilesRoot);
    selected=PreserveInstallationSettings(selected,configuration);
    if(withKeys)await ReplaceKeysAsync(snapshot,working,token);
    WriteEnvironment(Config,selected);
    RecoveryStateStore.Write(Path.Combine(working,"switch.json"),new{oldDatabase=new NpgsqlConnectionStringBuilder(connection).Database,oldFiles=storage,newDatabase=result.Database,newFiles=result.FilesRoot});
    maintenance=maintenance! with{Phase="starting"};store.Maintain(maintenance);
    await Command("/usr/bin/systemctl",["restart","monoflow.service"],token,TimeSpan.FromMinutes(3));
    await WaitForWebAsync(maintenance,ready:true,token);
    // Opening business is the final commit. Workers in the new host wait for this file to disappear.
    store.Save(job with{State="succeeded",CompletedAt=DateTimeOffset.UtcNow});
    store.CompleteMaintenance(job.Id);
   }
   store.Save(job with{State="succeeded",CompletedAt=DateTimeOffset.UtcNow});
   Console.WriteLine(drill?"恢复演练通过。":"恢复完成。恢复前数据库、文件和配置现场已保留："+working);
  }
  catch(Exception error)
  {
   if(maintenance is not null)store.Maintain(maintenance with{Phase="failed"});
   store.Save(job with{State="failed",CompletedAt=DateTimeOffset.UtcNow,ErrorCode=error is RecoverySpaceException?"insufficient_space":"restore_failed"});
   throw;
  }
  finally
  {
   // Never remove output/old data automatically: either may be needed to recover a failed switch.
   if(Directory.Exists(snapshot))Directory.Delete(snapshot,true);
  }
 }
 internal async Task ResumeAsync(CancellationToken token)
 {
  using var worker=store.Lock("worker");using var deployment=RecoveryFileLock.Acquire(paths.Config+"/deploy.lock");
  var state=RecoveryStateStore.ReadMaintenance(store.MaintenancePath)??throw new InvalidOperationException("No recovery maintenance is active.");
  if(state.JobId==Guid.Empty)throw new InvalidDataException("Repair the recovery state before resuming.");
  var pid=await Command("/usr/bin/systemctl",["show","monoflow.service","--property=MainPID","--value"],token);
  state=state with{Phase="starting",PreviousPid=int.TryParse(pid,out var old)?old:0};store.Maintain(state);
  try
  {
   await Command("/usr/bin/systemctl",["restart","monoflow.service"],token,TimeSpan.FromMinutes(3));
   await WaitForWebAsync(state,ready:true,token);store.CompleteMaintenance(state.JobId);
   Console.WriteLine("当前配置通过检查，维护已解除。原恢复任务结果保留。");
  }
  catch{store.Maintain(state with{Phase="failed"});throw;}
 }
 void ValidateInstallation()
 {
  var settings=new NpgsqlConnectionStringBuilder(connection);
  if(settings.Host!=Data+"/pg-run"||settings.Username!="monoflow"||string.IsNullOrWhiteSpace(settings.Database))throw new InvalidOperationException("This controller requires the standard Linux PostgreSQL installation; use manual recovery.");
  foreach(var path in new[]{store.Root,storage,Data+"/postgresql-18",Data+"/postgresql-18/pg_wal"})RecoverySnapshot.ValidateDirectory(path);
  var tablespaces=Data+"/postgresql-18/pg_tblspc";RecoverySnapshot.ValidateDirectory(tablespaces);
  if(Directory.EnumerateFileSystemEntries(tablespaces).Any())throw new InvalidOperationException("Custom tablespaces require manual recovery.");
  if(!File.Exists(runtime)||!Path.IsPathRooted(runtime))throw new InvalidOperationException("Configured dotnet runtime unavailable.");
 }
 async Task CheckSpaceAsync(string snapshot,string output,CancellationToken token)
 {
  using var manifest=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(snapshot,"manifest.json"),token));
  var recorded=manifest.RootElement.TryGetProperty("databaseBytes",out var value)?value.GetInt64():0;
  if(recorded<0)throw new InvalidDataException("Invalid database size.");
  long current;
  try
  {
   var database=new NpgsqlConnectionStringBuilder(connection).Database!.Replace("'","''");
   current=long.Parse(await Admin("SELECT coalesce((SELECT pg_database_size(oid) FROM pg_database WHERE datname='"+database+"'),0)",token),System.Globalization.CultureInfo.InvariantCulture);
  }
  catch(InvalidOperationException){current=RecoverySnapshot.TreeBytes(Data+"/postgresql-18");}
  var dump=new FileInfo(Path.Combine(snapshot,"database.dump")).Length;
  var restored=Math.Max(current,Math.Max(recorded,checked(dump*(recorded==0?8:2))));
  RecoverySnapshot.EnsureSpace([(Data+"/postgresql-18",checked(2*restored)),(output,RecoverySnapshot.TreeBytes(Path.Combine(snapshot,"files")))]);
 }
 sealed record WebStatus(int Pid,bool Quiesced,bool Ready);
 async Task<WebStatus> WaitForWebAsync(RecoveryMaintenance state,bool ready,CancellationToken token)
 {
  var ports=(await File.ReadAllTextAsync(paths.Config+"/ports",token)).Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
  if(ports.Length!=2||!int.TryParse(ports[1],out var port)||port is <1 or >65535)throw new InvalidDataException("Invalid application port.");
  using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromMinutes(3));
  using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromSeconds(4)};
  http.DefaultRequestHeaders.Add("X-MonoFlow-Recovery",state.Token);
  while(true)
  {
   timeout.Token.ThrowIfCancellationRequested();
   try
   {
    using var response=await http.GetAsync($"http://127.0.0.1:{port}/internal/recovery-status",timeout.Token);
    if(response.IsSuccessStatusCode)
    {
     var result=JsonSerializer.Deserialize<WebStatus>(await response.Content.ReadAsStringAsync(timeout.Token),RecoveryStateStore.Json);
     if(result is not null&&(ready?result.Ready&&result.Pid!=state.PreviousPid:result.Quiesced))return result;
    }
   }
   catch(Exception e)when(e is HttpRequestException or TaskCanceledException or JsonException){}
   await Task.Delay(500,timeout.Token);
  }
 }
 internal static async Task VerifyExtrasAsync(string snapshot,CancellationToken token)
 {
  var expected=new HashSet<string>(StringComparer.Ordinal);
  foreach(var line in await File.ReadAllLinesAsync(Path.Combine(snapshot,"keys.sha256"),token))
  {
   if(line.Length<67||!System.Text.RegularExpressions.Regex.IsMatch(line[..64],"^[a-fA-F0-9]{64}$"))throw new InvalidDataException("Invalid key manifest.");
   var name=line[66..];if(name!="monoflow.env"&&name!=ProductionSettings.FileName&&(!name.StartsWith("keys/",StringComparison.Ordinal)||name.Split('/').Any(p=>p is ".." or "." or "")))throw new InvalidDataException("Invalid key manifest path.");
   if(!expected.Add(name))throw new InvalidDataException("Duplicate key manifest entry.");
   await using var input=File.OpenRead(Path.Combine(snapshot,name));
   if(!Convert.ToHexString(await SHA256.HashDataAsync(input,token)).Equals(line[..64],StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Key/config checksum mismatch.");
  }
  var actual=Directory.GetFiles(Path.Combine(snapshot,"keys"),"*",SearchOption.AllDirectories).Select(p=>Path.GetRelativePath(snapshot,p)).Append("monoflow.env").ToHashSet();
  if(File.Exists(Path.Combine(snapshot,ProductionSettings.FileName)))actual.Add(ProductionSettings.FileName);
  if(!actual.SetEquals(expected))throw new InvalidDataException("Incomplete key/config manifest.");
 }
 async Task ReplaceKeysAsync(string snapshot,string working,CancellationToken token)
 {
  if(configuration["Security:CookieKeyRing"]!=Data+"/keys/cookies"||configuration["Security:ModelKeyRing"]!=Data+"/keys/models")throw new InvalidOperationException("Custom key paths require manual recovery.");
  var replacement=Data+"/keys.recovery-"+Guid.NewGuid().ToString("N");
  await RecoverySnapshot.CopyTreeAsync(Path.Combine(snapshot,"keys"),replacement,token);
  await Command("/usr/bin/chown",["-R","monoflow:monoflow",replacement],token);
  var previous=Data+"/keys.before-"+Guid.NewGuid().ToString("N");
  RecoveryStateStore.Write(Path.Combine(working,"keys-switch.json"),new{previous,replacement});
  Directory.Move(Data+"/keys",previous);Directory.Move(replacement,Data+"/keys");
 }
 internal static string PreserveInstallationSettings(string selected,IConfiguration configuration)
 {
  // A foreign backup must not relocate recovery, credentials, runtime or backup paths.
  foreach(var name in new[]{"Security__CookieKeyRing","Security__ModelKeyRing","DOTNET_ROOT","PATH","Backup__Directory","Recovery__MaintenancePath","Deployment__Root"})
  {
   selected=string.Join('\n',selected.Split('\n').Where(line=>!line.Split('=',2)[0].Trim().Equals(name,StringComparison.OrdinalIgnoreCase)));
   if(configuration[name.Replace("__",":")] is { } value)selected=SetEnvironment(selected,name,value);
  }
  return selected;
 }
 internal static string SetEnvironment(string text,string key,string value)
 {
  if(value.Any(c=>c is '\n' or '\r' or '\0'))throw new InvalidDataException("Invalid environment value.");
  var lines=text.Split('\n').Where(line=>!line.Split('=',2)[0].Trim().Equals(key,StringComparison.OrdinalIgnoreCase));
  return string.Join('\n',lines).TrimEnd()+"\n"+key+"=\""+value.Replace("\\","\\\\").Replace("\"","\\\"")+"\"\n";
 }
 internal static void ValidateListenerUnchanged(string current,string selected)
 {
  static string[] Listener(string text)=>text.Split('\n').Select(l=>l.Trim()).Where(l=>
  {
   var name=l.Split('=',2)[0].Trim();
   return name.Equals("Urls",StringComparison.OrdinalIgnoreCase)||name.Equals("HTTP_PORTS",StringComparison.OrdinalIgnoreCase)||name.Equals("HTTPS_PORTS",StringComparison.OrdinalIgnoreCase)||name.Equals("PreferHostingUrls",StringComparison.OrdinalIgnoreCase)
    ||name.StartsWith("ASPNETCORE_",StringComparison.OrdinalIgnoreCase)||name.StartsWith("DOTNET_",StringComparison.OrdinalIgnoreCase)||name.StartsWith("Kestrel__",StringComparison.OrdinalIgnoreCase);
  }).OrderBy(l=>l,StringComparer.Ordinal).ToArray();
  if(!Listener(current).SequenceEqual(Listener(selected)))throw new InvalidOperationException("Restored configuration changes the HTTP listener; nginx must remain unchanged.");
 }
 static void WriteEnvironment(string path,string text)
 {
  if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException();
  var temporary=path+".recovery-"+Guid.NewGuid().ToString("N");
  try{using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite);output.Write(System.Text.Encoding.UTF8.GetBytes(text));output.Flush(true);}File.Move(temporary,path,true);}
  finally{if(File.Exists(temporary))File.Delete(temporary);}
 }
}
