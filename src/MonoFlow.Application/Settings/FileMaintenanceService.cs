using MonoFlow.Domain;
namespace MonoFlow.Application;
public interface IFileCleanupBackend
{
 Task<FileCleanupPreview> EstimateAsync(Actor actor);
 Task<FileCleanupResult> ExecuteAsync(Actor actor,Guid id);
}
public sealed class FileMaintenanceService(ICurrentUser current,IUnitOfWork database,IFileCleanupBackend cleanup):IFileMaintenance
{
 readonly BusinessExecutor run=new(current,database);
 static Task Authorize(IWorkspace db,Actor a){a.Require("system.maintenance");a.Require("system.info");if(a.IsCustomer)throw new RuleViolation("仅内部账号可执行系统维护。");return Task.CompletedTask;}
 public async Task<FileCleanupPreview> EstimateAsync()
 {
  var actor=await run.Read(async(db,a)=>{await Authorize(db,a);return a;});
  var preview=await cleanup.EstimateAsync(actor);
  await run.Write(async(db,a)=>{await Authorize(db,a);await db.RecordMaintenanceAsync(a,preview.Id,"maintenance.files.estimate",preview.Files,preview.Bytes);return true;});return preview;
 }
 public async Task<FileCleanupResult> ExecuteAsync(Guid id)
 {
  var actor=await run.Write(async(db,a)=>{await Authorize(db,a);await db.RecordMaintenanceAsync(a,id,"maintenance.files.start",0,0);return a;});
  FileCleanupResult result;
  try{result=await cleanup.ExecuteAsync(actor,id);}
  catch{await run.Write(async(db,a)=>{await db.RecordMaintenanceAsync(a,id,"maintenance.files.failed",0,0);return true;});throw;}
  await run.Write(async(db,a)=>{await db.RecordMaintenanceAsync(a,id,result.Failed>0?"maintenance.files.failed":"maintenance.files.finish",result.Removed,result.Bytes);return true;});return result;
 }
}
