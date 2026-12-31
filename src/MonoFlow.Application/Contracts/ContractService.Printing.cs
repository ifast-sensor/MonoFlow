using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record ContractOutputSelection(Guid Id,long Version,Guid OutputId,Guid Key);
public sealed record ContractOutputPreview(Guid Id,string Number,long Version,int Revision,Guid OutputId,string Format,string TemplateName,string OfficeHash,string PdfHash);
public sealed partial class ContractService
{
 public Task<Guid> UseOutputAsync(ContractOutputSelection cmd)=>run.Write((db,a)=>UseOutputWithinAsync(db,a,cmd));
 internal static async Task<ContractOutputPreview> PreviewOutputWithinAsync(IWorkspace db,Actor a,ContractOutputSelection cmd)
 {
  var c=await Load(db,a,cmd.Id);var output=await DocumentPrintService.ReadOutputWithinAsync(db,a,cmd.OutputId);
  await db.PreviewDocumentActionAsync(()=>UseOutputWithinAsync(db,a,cmd with{Key=Guid.NewGuid()}));
  return new(c.Id,c.Number,c.Version,c.Revision,output.Id,output.Format,output.TemplateName,output.OfficeHash,output.PdfHash);
 }
 internal static async Task<Guid> UseOutputWithinAsync(IWorkspace db,Actor a,ContractOutputSelection cmd)
 {
  var c=await Load(db,a,cmd.Id);await LockContractSourceAsync(db,a,c);c=await Load(db,a,cmd.Id);
  ResourceAuthorization.For("contract",c.Access).Require(a,"contract.write","contract.amount.read","contract.print");a.Require("template.use");
  return await BusinessExecutor.Once(db,a,"contract.body.select",cmd.Key,cmd,async()=>
  {
   BusinessExecutor.Version(c.Version,cmd.Version);BusinessExecutor.State(c.Status,"draft","approved");if(c.Status=="approved"&&!c.BodyTitleNeedsReview)throw new RuleViolation("已批准正文不能直接替换；请先办理修订。");if(!c.BodyTitleNeedsReview)await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("contract",c.Id,c.VersionId));if(c.OrderId.HasValue)BusinessExecutor.State(c.OrderStatus,c.Status=="draft"?["draft","confirmed"]:["confirmed"]);
   var output=await db.DocumentOutputAsync(a.CompanyId,cmd.OutputId);
   if(output is null||output.State!="ready"||output.Kind!="contract"||output.DocumentId!=c.Id||output.VersionId!=c.VersionId||output.SourceVersion!=c.Version)throw new RuleViolation("请选择当前已保存合同版本生成的文件；内容变更后请重新生成。");
   if(c.Status=="approved"&&!output.HasPdf)throw new RuleViolation("请选择同时生成系统版式 PDF 的合同正文。");
   await db.SelectContractOutputAsync(a,c,output.Id);return c.Id;
  });
 }
 // 批准要把正文冻结在不可变载体上。生成正文的版式由系统控制，缺 PDF 就拒绝，不能悄悄退回可编辑的 Word；
 // 上传原件是 PDF 就一并钉住，是 Word 就没有可钉的载体（系统不做格式转换），由读取侧标注出来。
 sealed record ApprovalBody(Guid? FileId,Guid? PdfFileId);
 static async Task<ApprovalBody> ApprovalBodyAsync(IWorkspace db,Actor a,Contract c,Guid? selected)
 {
  if(selected==Guid.Empty)selected=null;
  if(selected is null&&c.BodyTitleNeedsReview)throw new RuleViolation(ContractRules.BodyTitleReviewMessage);
  if(selected is null&&c.BodyOutputId is Guid outputId)
  {
   ResourceAuthorization.For("contract",c.Access).Require(a,"contract.print");a.Require("template.use");var output=await db.DocumentOutputAsync(a.CompanyId,outputId);
   if(output is null||output.State!="ready"||output.Kind!="contract"||output.DocumentId!=c.Id||output.VersionId!=c.VersionId)throw new RuleViolation("已选合同正文不可用，请重新核对。");
   if(!output.HasPdf)throw new RuleViolation("已选合同正文没有 PDF 载体。请在附件与打印中勾选“同时生成 PDF 载体”重新生成并选用后再批准。");
   var carrier=await db.DocumentOutputFileAsync(a.CompanyId,output,true,false)??throw new RuleViolation("已选合同正文的 PDF 文件缺失，请重新生成后再批准。");
   return new(null,carrier.FileId);
  }
  var files=(await db.AttachmentsAsync(a.CompanyId,new("contract",c.Id,c.VersionId),true)).Where(f=>f.RemovedAt is null&&f.Category is "合同正文" or "签署件").ToArray();
  if(selected is null&&string.IsNullOrWhiteSpace(c.Terms))
  {
   if(files.Length==1)selected=files[0].Id;
   else if(files.Length>1)throw new RuleViolation("本版本有多个正文文件，请明确选择批准的合同正文。");
   else throw new RuleViolation("请填写合同条款、上传合同正文，或选用本版本生成的文件后批准。");
  }
  if(selected is null)return new(null,null);
  ResourceAuthorization.For("contract",c.Access).Require(a,"contract.attachment.read");
  var body=files.FirstOrDefault(f=>f.Id==selected)??throw new RuleViolation("请选择当前合同版本未移除的正文或签署件。");
  return new(selected,body.ContentType=="application/pdf"?body.FileId:null);
 }
 public Task<ContractApprovedBody> ApprovedBodyPdfAsync(Guid id,int? revision=null)=>run.Read(async(db,a)=>
 {
  var c=await Load(db,a,id,revision);ResourceAuthorization.For("contract",c.Access).Require(a,"contract.attachment.read");
  if(c.ApprovedBodyPdfFileId is not Guid fileId)throw new RuleViolation("本版本批准时没有钉住 PDF 载体。");
  return await db.ContractApprovedBodyFileAsync(a.CompanyId,fileId)??throw new RuleViolation("批准的合同正文 PDF 不存在或不可访问。");
 });
}