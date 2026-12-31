using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task<IReadOnlyList<DeletePreview>> PreviewBackupCleanupAsync(Actor a,IReadOnlyList<DeleteItem> items)
 {
  a.Require("system.backup");if(a.IsCustomer)throw new RuleViolation("仅内部账号可使用系统运维。");
  if(items.Count is <1 or >100||items.Any(i=>i.Id==Guid.Empty||i.Version<1)||items.Select(i=>i.Id).Distinct().Count()!=items.Count)throw new RuleViolation("请选择当前页的 1–100 条记录。");
  var result=new List<DeletePreview>();
  foreach(var item in items)
  {
   var row=await BackupSetAsync(a,item.Id);
   var running=row is not null&&await One<bool>("SELECT EXISTS(SELECT 1 FROM restore_drills WHERE backup_id=@id AND state='running')",new{id=item.Id});
   var reason=row is null?"备份记录不存在，请刷新列表。":row.State=="running"||running?"运行中的备份或恢复验证不能清理。":row.CleanupVersion!=item.Version?"记录已变化，请刷新列表后重新选择。":"";
   result.Add(new(item.Id,row?.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")??"记录不可访问",reason){Action="clear_record",Explanation="只清理列表及关联的已结束验证记录，服务器备份文件保留。"});
  }
  return result;
 }
 public async Task CleanupBackupSetsAsync(Actor a,IReadOnlyList<DeleteItem> items)
 {
  var preview=await PreviewBackupCleanupAsync(a,items);
  if(preview.Any(p=>!p.Allowed))throw new RuleViolation("所选记录中有不可清理项，本次未清理任何记录。");
  foreach(var item in items)
  {
   await Execute("DELETE FROM restore_drills WHERE backup_id=@id AND state<>'running'",new{id=item.Id});
   Changed(await Execute("DELETE FROM backup_sets WHERE id=@id AND state<>'running'",new{id=item.Id}));
   await Audit(a,"backup.record.delete",item.Id,System.Text.Json.JsonSerializer.Serialize(new{filesRetained=true,batchCount=items.Count}));
  }
 }
 public async Task RecordScheduledBackupCleanupAsync(Actor a,IReadOnlyList<DeleteItem> items)
 {
  a.Require("system.backup");if(a.IsCustomer)throw new RuleViolation("仅内部账号可使用系统运维。");
  foreach(var item in items)await Audit(a,"backup.archive.delete",item.Id,System.Text.Json.JsonSerializer.Serialize(new{source="scheduled",item.Version,filesRemoved=true}));
 }
 public async Task RecoverInterruptedBackupJobsAsync(Actor a)
 {
  var count=await Execute("UPDATE backup_sets SET state='failed',error_code='interrupted',completed_at=now() WHERE state='running'; UPDATE restore_drills SET state='failed',error_code='interrupted',completed_at=now() WHERE state='running'",new{a.CompanyId});
  if(count>0)await Audit(a,"backup.interrupted",a.CompanyId,"已将失去执行进程的备份或演练任务标记为中断，可重新执行");
 }
 public Task<IReadOnlyList<BackupSet>> BackupSetsAsync(Actor a)=>Query<BackupSet>("SELECT id,state,error_code,created_at,completed_at FROM backup_sets ORDER BY created_at DESC LIMIT 100",new{a.CompanyId});
 public Task<BackupSet?> BackupSetAsync(Actor a,Guid id)=>One<BackupSet>("SELECT * FROM backup_sets WHERE id=@id",new{a.CompanyId,id});
 public async Task AddBackupSetAsync(Actor a,Guid id){await Execute("INSERT INTO backup_sets(id,company_id,created_by,state) VALUES(@id,@CompanyId,@actor,'running')",new{id,a.CompanyId,actor=a.Id});await Audit(a,"backup.start",id,"开始数据库与统一文件存储一致快照备份");}
 public async Task FinishBackupSetAsync(Actor a,Guid id,string bundle,string error){Changed(await Execute("UPDATE backup_sets SET state=@state,bundle=@bundle,error_code=@error,completed_at=now() WHERE company_id=@CompanyId AND id=@id AND state='running'",new{a.CompanyId,id,state=error.Length==0?"ready":"failed",bundle,error}));await Audit(a,"backup.finish",id,error.Length==0?"备份生成，尚未等同于恢复验证":"备份失败");}
 public Task<IReadOnlyList<RestoreDrill>> RestoreDrillsAsync(Actor a)=>Query<RestoreDrill>("SELECT id,backup_id,state,error_code,result,created_at FROM restore_drills ORDER BY created_at DESC LIMIT 100",new{a.CompanyId});
 public async Task AddRestoreDrillAsync(Actor a,Guid id,Guid backup){await Execute("INSERT INTO restore_drills(id,company_id,backup_id,created_by,state) VALUES(@id,@CompanyId,@backup,@actor,'running')",new{id,a.CompanyId,backup,actor=a.Id});await Audit(a,"backup.restore.start",id,"启动独立数据库与目录恢复，不覆盖当前库");}
 public async Task FinishRestoreDrillAsync(Actor a,Guid id,string result,string error){Changed(await Execute("UPDATE restore_drills SET state=@state,result=@result,error_code=@error,completed_at=now() WHERE company_id=@CompanyId AND id=@id AND state='running'",new{a.CompanyId,id,state=error.Length==0?"verified":"failed",result,error}));await Audit(a,"backup.restore.finish",id,error.Length==0?"独立恢复及哈希校验完成；仍须人工验收登录、业务与密钥":"独立恢复验证失败");}
}
