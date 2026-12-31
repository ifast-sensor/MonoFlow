using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Infrastructure;

// 仅由 root 控制服务访问定时归档：对外返回元数据，密钥和配置不复制给 Web。
// 与备份脚本共用 flock；列表来自磁盘，因此历史定时包和恢复数据库后留下的包也能管理。
internal sealed class ScheduledBackupCatalog(string archive,string lockPath="/run/lock/monoflow-backup.lock")
{
 internal IDisposable Lock()
 {
  try{return RecoveryFileLock.Acquire(lockPath);}
  catch(RecoveryLockBusyException){throw new InvalidDataException("backup_busy");}
 }
 void ValidateRoot()
 {
  var root=new DirectoryInfo(archive);
  for(var current=root;current is not null;current=current.Parent)
   if((OperatingSystem.IsLinux()||current.FullName==root.FullName)&&current.Exists&&current.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("invalid_archive");
 }
 IEnumerable<string> Directories()
 {
  ValidateRoot();
  return Directory.Exists(archive)?Directory.EnumerateDirectories(archive).Where(d=>BackupBundle.ValidName(Path.GetFileName(d))&&!File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint)):[];
 }
 static bool Regular(string path)=>File.Exists(path)&&!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
 static ScheduledBackupRecord? Read(string directory)
 {
  var marker=Path.Combine(directory,".complete");
  if(!Regular(marker))return null;
  var files=Path.Combine(directory,"files");
  return new(Path.GetFileName(directory),File.GetLastWriteTimeUtc(marker))
  {State=Regular(Path.Combine(directory,"manifest.json"))&&Regular(Path.Combine(directory,"database.dump"))&&Directory.Exists(files)&&!File.GetAttributes(files).HasFlag(FileAttributes.ReparsePoint)?"ready":"incomplete"};
 }
 internal IReadOnlyList<ScheduledBackupRecord> List(int limit=100)
 {
  var records=new List<ScheduledBackupRecord>();
  foreach(var directory in Directories().OrderByDescending(Path.GetFileName,StringComparer.Ordinal))
  {
   try{if(Read(directory) is {} row)records.Add(row);}
   catch(FileNotFoundException){}catch(DirectoryNotFoundException){} // 定时留存清理可与只读列表相遇。
   if(records.Count>=limit)break;
  }
  return records;
 }
 internal ScheduledBackupRecord Find(Guid id)
 {
  var path=Directories().FirstOrDefault(d=>BackupBundle.ScheduledId(Path.GetFileName(d))==id);
  return path is not null&&Read(path) is {} record?record:throw new InvalidDataException("backup_missing");
 }
 internal string Resolve(string name,long version)
 {
  if(!BackupBundle.ValidName(name))throw new InvalidDataException("invalid_bundle");
  var record=Find(BackupBundle.ScheduledId(name));
  if(record.Name!=name||record.Version!=version)throw new InvalidDataException("backup_changed");
  if(record.State!="ready")throw new InvalidDataException("backup_incomplete");
  return Path.Combine(archive,name);
 }
 internal async Task<BackupDetails> DetailsAsync(Guid id)
 {
  using var held=Lock();var record=Find(id);
  var result=await BackupManagementService.ReadDetailsAsync(new(){Id=id,Bundle=Path.Combine(archive,record.Name)});
  return result with{Source="scheduled",Notice=record.State=="ready"?result.Notice:"备份目录不完整，无法恢复；可清理后重新生成备份。"};
 }
 internal int Cleanup(IReadOnlyList<DeleteItem> items,Guid actor,RecoveryStateStore store)
 {
  if(items.Count is <1 or >100||items.Any(x=>x.Id==Guid.Empty||x.Version<1)||items.Select(x=>x.Id).Distinct().Count()!=items.Count)throw new InvalidDataException("invalid_request");
  using var held=Lock();
  var records=items.Select(item=>{var row=Find(item.Id);if(row.Version!=item.Version)throw new InvalidDataException("backup_changed");return row;}).ToArray();
  // 先核对整组选项，再记录删除意图；磁盘删除失败时保留日志，刷新列表可确认实际结果。
  var audit=Path.Combine(store.Root,"backup-cleanup-"+Guid.NewGuid()+".json");
  RecoveryStateStore.Write(audit,new{actor,at=DateTimeOffset.UtcNow,state="started",records});
  var removed=0;
  try
  {
   foreach(var row in records){Directory.Delete(Path.Combine(archive,row.Name),true);removed++;}
   RecoveryStateStore.Write(audit,new{actor,at=DateTimeOffset.UtcNow,state="completed",records,removed});
   return removed;
  }
  catch(IOException){throw new InvalidDataException("cleanup_incomplete");}
  catch(UnauthorizedAccessException){throw new InvalidDataException("cleanup_incomplete");}
 }
}
