using System.Runtime.InteropServices;
using System.Text.Json;
using MonoFlow.Application;

namespace MonoFlow.Infrastructure;

public sealed record RecoveryMaintenance(Guid JobId,string Phase,string Token,int PreviousPid);
public sealed record RecoveryJob(Guid Id,Guid BackupId,Guid ActorId,string Bundle,string State,DateTimeOffset CreatedAt,DateTimeOffset? CompletedAt=null,string ErrorCode="")
{
 public string Source{get;init;}="manual";
 public long BackupVersion{get;init;}
 public bool IsActive=>State is "queued" or "running";
 public ServerRecoveryJob Public()=>new(Id,BackupId,State,CreatedAt,CompletedAt,ErrorCode);
}

// Jobs survive database replacement. Only the privileged controller writes this directory.
public sealed class RecoveryStateStore(string root=RecoveryStateStore.DefaultRoot)
{
 public const string DefaultRoot="/var/lib/monoflow-recovery";
 public static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true};
 public string Root{get;}=Path.GetFullPath(root);
 public string MaintenancePath=>Path.Combine(Root,"maintenance.json");
 public RecoveryJob? Current()=>Read<RecoveryJob>(Path.Combine(Root,"current.json"));
 public RecoveryJob? Find(Guid id)=>Read<RecoveryJob>(Path.Combine(Root,id+".json"));
 public void Save(RecoveryJob job){Write(Path.Combine(Root,job.Id+".json"),job);Write(Path.Combine(Root,"current.json"),job);}
 public void Maintain(RecoveryMaintenance value)=>Write(MaintenancePath,value,publicRead:true);
 public void CompleteMaintenance(Guid job)
 {
  if(ReadMaintenance(MaintenancePath)?.JobId!=job)throw new InvalidOperationException("Recovery ownership changed.");
  File.Delete(MaintenancePath);
 }
 public static RecoveryMaintenance? ReadMaintenance(string path)
 {
  try
  {
   var state=Read<RecoveryMaintenance>(path);
   if(state is not null&&(state.JobId==Guid.Empty||state.Token is not {Length:64}||state.Phase is not ("draining" or "restoring" or "starting" or "failed")))
    throw new InvalidDataException("Invalid maintenance state.");
   return state;
  }
  catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
  {return new(Guid.Empty,"failed","",0);} // Fail closed; never interpret unreadable state as ready.
 }
 static T? Read<T>(string path)
 {
  try{using var input=File.OpenRead(path);return JsonSerializer.Deserialize<T>(input,Json)??throw new InvalidDataException("Empty recovery state.");}
  catch(FileNotFoundException){return default;}
  catch(DirectoryNotFoundException){return default;}
 }
 public static void Write<T>(string path,T value,bool publicRead=false)
 {
  var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
  try
  {
   using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
   {
    if(!OperatingSystem.IsWindows())File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite|(publicRead?UnixFileMode.GroupRead|UnixFileMode.OtherRead:0));
    JsonSerializer.Serialize(stream,value,Json);stream.Flush(flushToDisk:true);
   }
   File.Move(temporary,path,true);
  }
  finally{if(File.Exists(temporary))File.Delete(temporary);}
 }
 public IDisposable Lock(string name)=>RecoveryFileLock.Acquire(Path.Combine(Root,name+".lock"));
}

internal sealed class RecoveryLockBusyException():IOException("Another maintenance operation holds the lock.");

internal static class RecoveryFileLock
{
 [DllImport("libc",SetLastError=true)]static extern int flock(int fd,int operation);
 static bool Busy(int error)=>error==unchecked((int)0x80070020)||error==(OperatingSystem.IsMacOS()?35:11);
 public static IDisposable Acquire(string path)
 {
  FileStream file;
  try{file=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.ReadWrite);}
  // .NET may detect a held flock during its own sharing check, before our flock call.
  catch(IOException error)when(Busy(error.HResult)){throw new RecoveryLockBusyException();}
  try
  {
   if(OperatingSystem.IsLinux()||OperatingSystem.IsMacOS())
   {
    if(flock(file.SafeFileHandle.DangerousGetHandle().ToInt32(),2|4)!=0)
    {
     var error=Marshal.GetLastPInvokeError();
     if(Busy(error))throw new RecoveryLockBusyException();
     throw new IOException("Cannot acquire the maintenance lock.",new System.ComponentModel.Win32Exception(error));
    }
   }
   else file.Lock(0,1);
   return file; // Closing the descriptor releases flock, including on process death.
  }
  catch{file.Dispose();throw;}
 }
}
