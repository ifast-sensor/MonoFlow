using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MonoFlow.Infrastructure;

// Linux server recovery runs privileged. Pin every path component and file before reading it.
// Checking FileAttributes and then reopening by path would leave a symlink replacement race.
internal static class RecoverySnapshot
{
 const int DirectoryFlag=0x10000,NoFollow=0x20000,NonBlock=0x800,CloseOnExec=0x80000;
 [DllImport("libc",SetLastError=true)]static extern int openat(int dir,string name,int flags);
 [DllImport("libc",SetLastError=true)]static extern int statx(int dir,string name,int flags,uint mask,out FileStat stat);
 [StructLayout(LayoutKind.Explicit,Size=256)]struct FileStat
 {
  [FieldOffset(16)]public uint Links;
  [FieldOffset(28)]public ushort Mode;
  [FieldOffset(40)]public ulong Size;
  [FieldOffset(136)]public uint DeviceMajor;
  [FieldOffset(140)]public uint DeviceMinor;
 }
 static SafeFileHandle Open(int parent,string name,bool directory)
 {
  var fd=openat(parent,name,NoFollow|NonBlock|CloseOnExec|(directory?DirectoryFlag:0));
  if(fd<0)throw new IOException("Cannot safely open recovery input ("+Marshal.GetLastPInvokeError()+").");
  return new SafeFileHandle(fd,true);
 }
 static FileStat Stat(SafeFileHandle file)
 {
  if(statx(file.DangerousGetHandle().ToInt32(),"",0x1000|0x100,0x7ff,out var stat)!=0)throw new IOException("Cannot inspect recovery input.");
  return stat;
 }
 static SafeFileHandle OpenDirectory(string path)
 {
  if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException("Server recovery requires Linux.");
  var handle=Open(-100,"/",true);
  try
  {
   foreach(var name in Path.GetFullPath(path).Split('/',StringSplitOptions.RemoveEmptyEntries))
   {var child=Open(handle.DangerousGetHandle().ToInt32(),name,true);handle.Dispose();handle=child;}
   return handle;
  }
  catch{handle.Dispose();throw;}
 }
 internal static void ValidateDirectory(string path){using var directory=OpenDirectory(path);}
 internal static async Task CopyAsync(string source,string destination,CancellationToken token,bool extras=false)
 {
  if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException();
  using var root=OpenDirectory(source);
  Directory.CreateDirectory(destination,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
  await CopyFileAsync(root,"manifest.json",Path.Combine(destination,"manifest.json"),token,64*1024*1024);
  await CopyFileAsync(root,"database.dump",Path.Combine(destination,"database.dump"),token);
  using(var files=Open(root.DangerousGetHandle().ToInt32(),"files",true))
   await CopyDirectoryAsync(files,Path.Combine(destination,"files"),token,objectsOnly:true);
  if(extras)
  {
   using var keys=Open(root.DangerousGetHandle().ToInt32(),"keys",true);
   await CopyDirectoryAsync(keys,Path.Combine(destination,"keys"),token);
   await CopyFileAsync(root,"monoflow.env",Path.Combine(destination,"monoflow.env"),token,1024*1024);
   await CopyFileAsync(root,"keys.sha256",Path.Combine(destination,"keys.sha256"),token,4*1024*1024);
   if((await File.ReadAllLinesAsync(Path.Combine(destination,"keys.sha256"),token)).Any(line=>line.Length>=67&&line[66..]==ProductionSettings.FileName))
    await CopyFileAsync(root,ProductionSettings.FileName,Path.Combine(destination,ProductionSettings.FileName),token,1024*1024);
  }
 }
 internal static async Task CopyTreeAsync(string source,string destination,CancellationToken token)
 {using var root=OpenDirectory(source);await CopyDirectoryAsync(root,destination,token);}
 static async Task CopyDirectoryAsync(SafeFileHandle source,string destination,CancellationToken token,bool objectsOnly=false)
 {
  if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException();
  Directory.CreateDirectory(destination,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
  foreach(var path in Directory.EnumerateFileSystemEntries("/proc/self/fd/"+source.DangerousGetHandle().ToInt32()))
  {
   token.ThrowIfCancellationRequested();var name=Path.GetFileName(path);
   if(objectsOnly&&!System.Text.RegularExpressions.Regex.IsMatch(name,@"\A[a-f0-9]{32}\.bin\z"))throw new InvalidDataException("Invalid backup object.");
   using var child=Open(source.DangerousGetHandle().ToInt32(),name,false);
   if((Stat(child).Mode&0xf000)==0x4000&&!objectsOnly)await CopyDirectoryAsync(child,Path.Combine(destination,name),token);
   else await CopyFileAsync(source,name,Path.Combine(destination,name),token);
  }
 }
 static async Task CopyFileAsync(SafeFileHandle parent,string name,string destination,CancellationToken token,long maximum=long.MaxValue)
 {
  using var file=Open(parent.DangerousGetHandle().ToInt32(),name,false);var info=Stat(file);
  if((info.Mode&0xf000)!=0x8000||info.Links!=1||info.Size>(ulong)maximum)throw new InvalidDataException("Invalid backup file.");
  await using var input=new FileStream(file,FileAccess.Read);await using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
  var buffer=new byte[1024*1024];long copied=0;
  for(int count;(count=await input.ReadAsync(buffer,token))>0;)
  {
   copied=checked(copied+count);if((ulong)copied>info.Size)throw new InvalidDataException("Backup changed during snapshot.");
   EnsureSpace([(Path.GetDirectoryName(destination)!,count)]);await output.WriteAsync(buffer.AsMemory(0,count),token);
  }
  if((ulong)copied!=info.Size)throw new InvalidDataException("Backup changed during snapshot.");
  output.Flush(true);
 }
 internal static long TreeBytes(string path)
 {
  if(!Directory.Exists(path))return 0;
  using var root=OpenDirectory(path);return Measure(root);
 }
 static long Measure(SafeFileHandle directory)
 {
  long bytes=0;
  foreach(var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd/"+directory.DangerousGetHandle().ToInt32()))
  {
   using var file=Open(directory.DangerousGetHandle().ToInt32(),Path.GetFileName(entry),false);var info=Stat(file);
   bytes=checked(bytes+((info.Mode&0xf000)==0x4000?Measure(file):(info.Mode&0xf000)==0x8000?checked((long)info.Size):throw new InvalidDataException("Unsupported storage file.")));
  }
  return bytes;
 }
 internal static long Reserve(long total)=>Math.Max(2L*1024*1024*1024,total/10);
 internal static void EnsureSpace(IEnumerable<(string Path,long Bytes)> requirements,Func<string,(string Id,long Total,long Free)>? inspect=null)
 {
  inspect??=InspectVolume;
  var volumes=new Dictionary<string,(long Need,long Total,long Free)>();
  foreach(var (requested,bytes) in requirements)
  {
   if(bytes<0)throw new InvalidDataException("Invalid space estimate.");
   var volume=inspect(requested);var old=volumes.GetValueOrDefault(volume.Id,(0,volume.Total,volume.Free));
   volumes[volume.Id]=(checked(old.Need+bytes),Math.Min(old.Total,volume.Total),Math.Min(old.Free,volume.Free));
  }
  foreach(var value in volumes.Values)if(value.Free<checked(value.Need+Reserve(value.Total)))throw new RecoverySpaceException();
 }
 static (string Id,long Total,long Free) InspectVolume(string path)
 {
  while(!Directory.Exists(path))path=Path.GetDirectoryName(path)??throw new IOException("Storage unavailable.");
  using var file=OpenDirectory(path);var stat=Stat(file);
  var drive=DriveInfo.GetDrives().Where(d=>path==d.Name.TrimEnd('/')||path.StartsWith(d.Name.TrimEnd('/')+"/",StringComparison.Ordinal)).OrderByDescending(d=>d.Name.Length).First();
  return(stat.DeviceMajor+":"+stat.DeviceMinor,drive.TotalSize,drive.AvailableFreeSpace);
 }
}
internal sealed class RecoverySpaceException():IOException("Insufficient recovery space; reserve would be consumed.");
