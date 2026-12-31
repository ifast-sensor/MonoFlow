using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record AttachmentCleanupItem(DocumentAttachment File,int Revision,string RetainReason){public bool CanRemove=>RetainReason.Length==0;}
public sealed record AttachmentCleanup(Guid Id,long Version,IReadOnlyList<AttachmentCleanupItem> Items);
public sealed record CleanContractAttachments(Guid Id,long Version,Guid[] FileIds,Guid Key);
public partial interface IWorkspace
{
 Task CleanContractAttachmentsAsync(Actor actor,Contract contract,Guid[] files);
}
// 手动清理合同旧附件前重查权限、版本及证据引用；保留审计，物理文件交给统一回收流程。
public sealed partial class AttachmentService
{
 public Task<AttachmentCleanup> PreviewContractCleanupAsync(Guid id)=>run.Read((db,a)=>ContractCleanupPlan(db,a,id));
 static async Task<AttachmentCleanup> ContractCleanupPlan(IWorkspace db,Actor a,Guid id)
 {
  var c=await ContractService.Load(db,a,id,includeAmounts:false);ResourceAuthorization.For(c).Require(a,"contract.amount.read","contract.attachment.read","contract.attachment.remove");
  var items=new List<AttachmentCleanupItem>();
  foreach(var revision in await db.ContractRevisionsAsync(a.CompanyId,id))
   foreach(var f in await db.AttachmentsAsync(a.CompanyId,new("contract",id,revision.Id),true))
    items.Add(new(f,revision.Revision,f.Evidence?"批准、签署或履约凭证":revision.Id==c.VersionId&&f.RemovedAt is null&&f.ReplacedById is null?"当前版本附件":""));
  return new(id,c.Version,items);
 }
 public Task<Guid> CleanupContractAsync(CleanContractAttachments cmd)=>run.Write(async(db,a)=>
 {
  if(cmd.FileIds.Length is <1 or >100||cmd.FileIds.Distinct().Count()!=cmd.FileIds.Length)throw new RuleViolation("请选择 1～100 个不重复的历史附件。");
  var c=await ContractService.Load(db,a,cmd.Id,includeAmounts:false);ResourceAuthorization.For(c).Require(a,"contract.amount.read","contract.attachment.read","contract.attachment.remove");
  if(c.OrderId is Guid order)await db.LockOrderAsync(a.CompanyId,order);else await db.LockSalesAsync(a.CompanyId);
  return await BusinessExecutor.Once(db,a,"contract.attachments.cleanup",cmd.Key,cmd,async()=>
  {
   var plan=await ContractCleanupPlan(db,a,cmd.Id);BusinessExecutor.Version(plan.Version,cmd.Version);
   if(cmd.FileIds.Any(id=>!plan.Items.Any(i=>i.File.Id==id&&i.CanRemove)))throw new RuleViolation("附件或引用关系已变化，请重新检查清理范围。");
   await db.CleanContractAttachmentsAsync(a,c,cmd.FileIds);return cmd.Id;
  });
 });
}
