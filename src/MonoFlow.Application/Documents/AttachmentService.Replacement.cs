using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record AttachmentReplacement(Guid AttachmentId,Guid ReplacementId,long Version,Guid Key,string Reason);
public sealed record AttachmentFileReplacement(Guid AttachmentId,long Version,Guid Key,string Reason);
public sealed record ReplacedAttachmentCleanup(AttachmentTarget Target,Guid Id,long Version,Guid Key,string Reason);
public sealed record AttachmentReplacementPreview(DocumentAttachment Before,DocumentAttachment After,long Version,bool Draft=false);
public sealed partial class AttachmentService
{
 public const string ReplacementDescription="替换单据当前版本的文件，填写旧附件和原因。已关联的新附件须为同版本、同类别且未作凭证。正式凭证保留旧件及替换审计。";
 public const string ArchivedContractUploadDescription="已归档合同仅可新增补充协议或其他附件。";
 public const string ContractReplacementDescription="可编辑草稿可替换未被引用的合同正文或双方签署件（双签件），移除旧附件，保留审计，合同仍为草稿。直接归档合同尚未关联为凭证的原正文或签署件也可用新上传文件更正。上传新文件沿用旧件类别，不登记签署。";
 public const string ReplacedCleanupDescription="彻底清理已替换且无凭证引用的旧附件。使用单据当前版本和清理原因；保留文件名、摘要及替换审计，文件无其他引用后由统一回收任务释放空间";
 public Task<AttachmentReplacementPreview> PreviewReplacementAsync(AttachmentReplacement command)=>run.Read((db,a)=>ReplacementPlan(db,a,command));
 public Task<Guid> ReplaceAsync(AttachmentReplacement command)=>run.Write((db,a)=>ReplaceWithinAsync(db,a,command));
 public async Task<Guid> ReplaceWithFileAsync(AttachmentFileReplacement command,string name,Stream input)
 {
  var file=await ReadUploadAsync(name,input,images);
  return await run.Write((db,a)=>ReplaceWithFileWithinAsync(db,a,command,file));
 }
 internal static async Task<AttachmentReplacementPreview> ReplacementFilePlan(IWorkspace db,Actor a,AttachmentFileReplacement command,DocumentAttachment file,bool lockForWrite=false)
 {
  Rules.Required(command.Reason,"替换原因",500);
  var before=await db.AttachmentAsync(a.CompanyId,command.AttachmentId)??throw new RuleViolation("旧凭证不存在或不可访问。");
  if(before.Target.Kind!="contract")throw new RuleViolation("文件更正仅用于合同正文或签署件。");
  var context=await Resolve(db,a,before.Target,"remove");
  if(lockForWrite)context=await LockContext(db,a,context,"remove");
  context.Authorization.Require(a,"contract.attachment.read","contract.attachment.upload");
  Readable(before,context);BusinessExecutor.Version(context.Version,command.Version);
  if(!context.Current||before.ReplacedById.HasValue)throw new RuleViolation("请选择当前有效的旧附件。");
  if(before.Category is not ("合同正文" or "签署件"))throw new RuleViolation("文件更正仅用于合同正文或签署件。");
  await ValidateContractReplacement(db,a,context,before,allowArchiveSource:true);
  if(file.Sha256==before.Sha256)throw new RuleViolation("新凭证与旧凭证相同。");
  if(file.FileId==Guid.Empty&&file.Data.Length==0)throw new RuleViolation("新凭证文件内容不可用。");
  var after=new DocumentAttachment{Id=Guid.NewGuid(),FileId=file.FileId,ContractId=before.ContractId,VersionId=before.VersionId,Name=file.Name,Category=before.Category,Description=before.Description,ContainsPrices=before.ContainsPrices,ContentType=file.ContentType,Sha256=file.Sha256,Size=file.Size};
  return new(before,after,context.Version,context.Status=="draft");
 }
 internal static async Task<Guid> ReplaceWithFileWithinAsync(IWorkspace db,Actor a,AttachmentFileReplacement command,DocumentAttachment file)
 {
  return await BusinessExecutor.Once(db,a,"attachment.replace",command.Key,new{command.AttachmentId,command.Version,command.Reason,file.Name,file.Sha256},async()=>
  {
   var plan=await ReplacementFilePlan(db,a,command,file,lockForWrite:true);
   plan.After.Data=file.Data;
   await db.ReplaceAttachmentWithFileAsync(a,plan.Before,plan.After,plan.Version,command.Reason.Trim(),plan.Draft);
   return plan.After.Id;
  });
 }
 internal static async Task<AttachmentReplacementPreview> ReplacementPlan(IWorkspace db,Actor a,AttachmentReplacement command)
 {
  Rules.Required(command.Reason,"替换原因",500);
  if(command.AttachmentId==command.ReplacementId)throw new RuleViolation("请选择另一份已上传的附件作为新凭证。");
  var before=await db.AttachmentAsync(a.CompanyId,command.AttachmentId)??throw new RuleViolation("旧凭证不存在或不可访问。");
  var after=await db.AttachmentAsync(a.CompanyId,command.ReplacementId)??throw new RuleViolation("新凭证不存在或不可访问。");
  var context=await Resolve(db,a,before.Target,"remove");
  context.Authorization.Require(a,before.Target.Kind+".attachment.read",before.Target.Kind+".attachment.upload");
  Readable(before,context);Readable(after,context);
  BusinessExecutor.Version(context.Version,command.Version);
  if(!context.Current||before.Target!=after.Target)throw new RuleViolation("新旧凭证须属于同一单据的当前版本。");
  if(before.ReplacedById.HasValue||after.ReplacedById.HasValue)throw new RuleViolation("请选择当前有效的旧凭证和未被替换的新附件。");
  if(before.Category!=after.Category)throw new RuleViolation("新旧凭证的附件类别须一致。");
  if(after.Evidence)throw new RuleViolation("新附件已作为其他凭证使用，请核对替换范围。");
  if(before.Target.Kind=="contract")
  {
   await ValidateContractReplacement(db,a,context,before);
  }
  else if(before.Target.Kind=="shipment")
  {
   if(!before.Evidence)throw new RuleViolation("请选择当前有效的旧凭证。");
   BusinessExecutor.State(context.Status,"received");context.Authorization.Require(a,"shipment.receive");
  }
  else throw new RuleViolation("该单据没有可替换的合同或签收凭证。");
  return new(before,after,context.Version,context.Status=="draft");
 }
 public static bool IsDraftReplacementFile(DocumentAttachment file)=>!file.Evidence&&file.ReplacedById is null&&file.RemovedAt is null&&file.Category is "合同正文" or "签署件";
 static async Task ValidateContractReplacement(IWorkspace db,Actor actor,Context context,DocumentAttachment before,bool allowArchiveSource=false)
 {
  if(context.Status=="draft")
  {
   if(!IsDraftReplacementFile(before))throw new RuleViolation("草稿仅可替换未被引用的正文或签署件。");
   await BodyEditable(db,actor,context,before.Category);
   return;
  }
  BusinessExecutor.State(context.Status,"approved","signed","archived");
  var contract=await ContractService.Load(db,actor,before.Target.Id,includeAmounts:false);
  if(!before.Evidence&&!(allowArchiveSource&&DirectArchiveFile(contract,context,before)))throw new RuleViolation("请选择当前有效的旧凭证。");
  await RequireContractEvidenceWrite(db,actor,context,before,contract);
 }
 static bool DirectArchiveFile(Contract contract,Context context,DocumentAttachment file)=>
  contract.DirectArchive&&context.Status=="archived"&&!file.Evidence&&
  (file.Category=="合同正文"?contract.ApprovedBodyFileId is null:contract.SignedFileId is null);
 static async Task RequireContractEvidenceWrite(IWorkspace db,Actor actor,Context context,DocumentAttachment file,Contract? contract=null)
 {
  contract??=await ContractService.Load(db,actor,file.Target.Id,includeAmounts:false);
  if(contract.DirectArchive&&contract.ApprovedBodyFileId!=file.Id&&contract.SignedFileId!=file.Id){context.Authorization.Require(actor,"contract.archive");return;}
  if(contract.ApprovedBodyFileId==file.Id)context.Authorization.Require(actor,"contract.approve");
  if(contract.SignedFileId==file.Id)context.Authorization.Require(actor,"contract.sign");
  if(contract.ApprovedBodyFileId!=file.Id&&contract.SignedFileId!=file.Id)
   context.Authorization.Require(actor,context.Status=="approved"||file.Category=="合同正文"?"contract.approve":"contract.sign");
 }
 internal static async Task<Guid> ReplaceWithinAsync(IWorkspace db,Actor a,AttachmentReplacement command)
 {
  var replacement=await DownloadWithinAsync(db,a,command.ReplacementId);
  var access=await Resolve(db,a,replacement.Target,"remove");
  access.Authorization.Require(a,replacement.Target.Kind+".attachment.upload");
  if(replacement.Target.Kind=="shipment")access.Authorization.Require(a,"shipment.receive");
  else if(replacement.Target.Kind=="contract"&&access.Status!="draft")await RequireContractEvidenceWrite(db,a,access,replacement);
  return await BusinessExecutor.Once(db,a,"attachment.replace",command.Key,command,async()=>
 {
  var file=await db.AttachmentAsync(a.CompanyId,command.AttachmentId)??throw new RuleViolation("旧凭证不存在或不可访问。");
  var context=await Resolve(db,a,file.Target,"remove");
  await LockContext(db,a,context,"remove");
  var plan=await ReplacementPlan(db,a,command);
  await db.ReplaceAttachmentAsync(a,plan.Before,plan.After,plan.Version,command.Reason.Trim(),plan.Draft);
  return plan.After.Id;
 });
 }
 public Task<Guid> CleanupReplacedAsync(ReplacedAttachmentCleanup command)=>run.Write((db,a)=>CleanupReplacedWithinAsync(db,a,command));
 internal static async Task<DocumentAttachment> ReplacedCleanupPlan(IWorkspace db,Actor a,ReplacedAttachmentCleanup command)
 {
  Rules.Required(command.Reason,"清理原因",500);
  var file=await db.AttachmentAsync(a.CompanyId,command.Id)??throw new RuleViolation("附件不存在或不可访问。");
  var context=await Resolve(db,a,command.Target,"remove");context.Authorization.Require(a,file.Target.Kind+".attachment.read");
  if(file.ContainsPrices&&!context.Amounts)throw new RuleViolation("附件不存在或不可访问。");
  BusinessExecutor.Version(context.Version,command.Version);
  if(file.Target!=context.Target)throw new RuleViolation("附件不属于所选单据版本。");
  if(!file.ReplacedById.HasValue)throw new RuleViolation("仅可清理已经替换的旧凭证。");
  if(file.Evidence)throw new RuleViolation("旧文件仍被合同版本、批准、签署、签收或终止记录引用，暂不能清理。");
  return file;
 }
 internal static async Task<Guid> CleanupReplacedWithinAsync(IWorkspace db,Actor a,ReplacedAttachmentCleanup command)
 {
  var access=await Resolve(db,a,command.Target,"remove");
  access.Authorization.Require(a,command.Target.Kind+".attachment.read");
  return await BusinessExecutor.Once(db,a,"attachment.replaced.cleanup",command.Key,command,async()=>
 {
  var file=await db.AttachmentAsync(a.CompanyId,command.Id)??throw new RuleViolation("附件不存在或不可访问。");
  var context=await Resolve(db,a,file.Target,"remove");await LockContext(db,a,context,"remove");
  file=await ReplacedCleanupPlan(db,a,command);
  await db.CleanReplacedAttachmentAsync(a,file,command.Version,command.Reason.Trim());
  return file.Id;
 });
 }
}
public partial interface IWorkspace
{
 Task ReplaceAttachmentAsync(Actor actor,DocumentAttachment before,DocumentAttachment after,long version,string reason,bool draft);
 Task CleanReplacedAttachmentAsync(Actor actor,DocumentAttachment file,long version,string reason);
}
