using System.Diagnostics;
using System.Reflection;
using MonoFlow.Application;
namespace MonoFlow.Infrastructure;

// Instance-only, path-free snapshots. No model inference or recursive scan on the runtime refresh path.
public sealed class SystemRuntimeProbe(LocalFileStorage files,string backupDirectory,DocumentResourceRuntime resources,IKnowledgeEmbedding embedding):ISystemRuntimeProbe
{
 readonly object sync=new();
 readonly SemaphoreSlim scanGate=new(1,1);
 DateTimeOffset? sampled;TimeSpan previousCpu;StorageScan? storage;
 public RuntimeSnapshot Get()
 {
  lock(sync)
  {
   using var process=Process.GetCurrentProcess();var now=DateTimeOffset.UtcNow;var cpuTime=process.TotalProcessorTime;
   var cpu=sampled is null?null:(double?)Math.Clamp((cpuTime-previousCpu).TotalMilliseconds/Math.Max(1,(now-sampled.Value).TotalMilliseconds)/Environment.ProcessorCount*100,0,100);
   sampled=now;previousCpu=cpuTime;
   long? free=null,total=null;var writable=false;
   try
   {
    // Use the containing mount, not '/' (storage may live on a separate volume).
    var path=Path.GetFullPath(files.Root);
    var drive=DriveInfo.GetDrives().Where(d=>path==d.Name.TrimEnd(Path.DirectorySeparatorChar)||path.StartsWith(d.Name.EndsWith(Path.DirectorySeparatorChar)?d.Name:d.Name+Path.DirectorySeparatorChar,StringComparison.Ordinal)).OrderByDescending(d=>d.Name.Length).FirstOrDefault();
    if(drive is not null&&drive.IsReady){free=drive.AvailableFreeSpace;total=drive.TotalSize;}
    using var probe=new FileStream(Path.Combine(path,".ops-"+Guid.NewGuid().ToString("N")),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);probe.WriteByte(1);probe.Flush();probe.Position=0;writable=probe.ReadByte()==1;
   }
   catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException){}
   return new(now,typeof(SystemRuntimeProbe).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion??"unknown",now-process.StartTime.ToUniversalTime(),Environment.ProcessorCount,cpu,process.WorkingSet64,GC.GetTotalMemory(false),resources.Hardware.MemoryBytes,writable,free,total,resources.Effective,resources.PdfStatus,resources.OfficeStatus,(embedding as IEmbeddingWorkStatus)?.WorkStatus);
  }
 }
 public async Task<StorageScan> StorageAsync()
 {
  await scanGate.WaitAsync();try
  {
   if(storage is not null&&DateTimeOffset.UtcNow-storage.SampledAt<TimeSpan.FromSeconds(60))return storage;
   return storage=await Task.Run(()=>{var a=Measure(files.Root);var b=Measure(backupDirectory);return new StorageScan(DateTimeOffset.UtcNow,a.Bytes,b.Bytes,a.Complete&&b.Complete);});
  }finally{scanGate.Release();}
 }
 public static (long Bytes,bool Complete) Measure(string root)
 {
  long bytes=0;var count=0;var watch=Stopwatch.StartNew();
  try
  {
   if(!Directory.Exists(root))return(0,true);
   if((File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0)return(0,false);
   var pending=new Stack<DirectoryInfo>();pending.Push(new(root));
   while(pending.TryPop(out var directory))foreach(var entry in directory.EnumerateFileSystemInfos())
   {
    if(++count>100000||watch.Elapsed>TimeSpan.FromSeconds(3))return(bytes,false);
    if((entry.Attributes&FileAttributes.ReparsePoint)!=0)continue;
    if(entry is DirectoryInfo child)pending.Push(child);else if(entry is FileInfo file)bytes+=file.Length;
   }
   return(bytes,true);
  }
  catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException){return(bytes,false);}
 }
}
