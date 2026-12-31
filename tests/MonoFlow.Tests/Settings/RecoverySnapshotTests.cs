using System.Runtime.InteropServices;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class LinuxRecoveryFactAttribute:FactAttribute
{public LinuxRecoveryFactAttribute(){if(!OperatingSystem.IsLinux())Skip="Requires Linux openat/statx and /proc file descriptors.";}}

public sealed class RecoverySnapshotTests
{
 [Fact]public void Capacity_sums_shared_volumes_and_keeps_independent_volume_budgets()
 {
  const long gib=1024L*1024*1024;
  Assert.Throws<RecoverySpaceException>(()=>RecoverySnapshot.EnsureSpace([("db",2*gib),("files",2*gib)],_ =>("same",20*gib,5*gib)));
  RecoverySnapshot.EnsureSpace([("db",2*gib),("files",2*gib)],path=>(path,20*gib,5*gib));
  RecoverySnapshot.EnsureSpace([("db",gib)],_=>("same",20*gib,3*gib));
  Assert.Throws<RecoverySpaceException>(()=>RecoverySnapshot.EnsureSpace([("db",gib+1)],_=>("same",20*gib,3*gib)));
  Assert.Equal(2*gib,RecoverySnapshot.Reserve(5*gib));Assert.Equal(10*gib,RecoverySnapshot.Reserve(100*gib));
 }
 [LinuxRecoveryFact]public async Task Snapshot_is_independent_and_rejects_symlink_hardlink_fifo_and_ancestor_replacement()
 {
  var root=Directory.CreateTempSubdirectory("recovery-snapshot-");var source=Path.Combine(root.FullName,"bundle");Directory.CreateDirectory(Path.Combine(source,"files"));
  var dump=Path.Combine(source,"database.dump");await File.WriteAllTextAsync(Path.Combine(source,"manifest.json"),"{}");await File.WriteAllTextAsync(dump,"archive");
  await File.WriteAllTextAsync(Path.Combine(source,"files",new string('a',32)+".bin"),"bytes");
  try
  {
   var snapshot=Path.Combine(root.FullName,"snapshot");await RecoverySnapshot.CopyAsync(source,snapshot,default);
   await File.WriteAllTextAsync(dump,"changed");Assert.Equal("archive",await File.ReadAllTextAsync(Path.Combine(snapshot,"database.dump")));
   File.Delete(dump);var secret=Path.Combine(root.FullName,"secret");await File.WriteAllTextAsync(secret,"do not read");
   File.CreateSymbolicLink(dump,secret);
   await Assert.ThrowsAnyAsync<Exception>(()=>RecoverySnapshot.CopyAsync(source,Path.Combine(root.FullName,"symlink"),default));File.Delete(dump);
   Assert.Equal(0,link(secret,dump));await Assert.ThrowsAnyAsync<Exception>(()=>RecoverySnapshot.CopyAsync(source,Path.Combine(root.FullName,"hardlink"),default));File.Delete(dump);
   Assert.Equal(0,mkfifo(dump,0x180));await Assert.ThrowsAnyAsync<Exception>(()=>RecoverySnapshot.CopyAsync(source,Path.Combine(root.FullName,"fifo"),default));File.Delete(dump);
   await File.WriteAllTextAsync(dump,"archive");var alias=Path.Combine(root.FullName,"alias");Directory.CreateSymbolicLink(alias,source);
   await Assert.ThrowsAnyAsync<Exception>(()=>RecoverySnapshot.CopyAsync(alias,Path.Combine(root.FullName,"ancestor"),default));
  }
  finally{root.Delete(true);}
 }
 [DllImport("libc",SetLastError=true)]static extern int link(string oldpath,string newpath);
 [DllImport("libc",SetLastError=true)]static extern int mkfifo(string path,uint mode);
}
