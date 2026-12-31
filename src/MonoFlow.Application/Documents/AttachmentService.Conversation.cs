using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AttachmentService
{
 // 仅接受已授权的会话文件或单据附件 ID，底层存储 ID 不对模型开放。
 internal static async Task<DocumentAttachment> ReadAgentSource(IWorkspace db,Actor a,Guid conversation,AgentFileAttachmentInput input,bool data=false)
 {
  if(!input.FromAttachment){
   var uploaded=await ConversationDocumentAccess.ReadAsync(db,a,conversation,input.FileId,[],data);
   return new(){Name=uploaded.Name,ContentType=uploaded.ContentType,Size=uploaded.Size,Sha256=uploaded.Sha256,Data=uploaded.Data};
  }
  var source=await DownloadWithinAsync(db,a,input.FileId,data);
  if(source.ReplacedById.HasValue)throw new RuleViolation("来源附件已被替换，请重新核对原件。");
  if(source.ContainsPrices&&!input.ContainsPrices)throw new RuleViolation("复用含价原件时不能取消含价标记。");
  if(data&&(source.Data.LongLength!=source.Size||Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source.Data))!=source.Sha256))
   throw new RuleViolation("原件完整性校验失败。","document_integrity_failed");
  return source;
 }
 static async Task<string> AttachmentDocumentNumber(IWorkspace db,Guid company,string kind,Guid id)=>kind switch
 {
  "contract"=>(await db.ContractAsync(company,id,amounts:false))!.Number,
  "shipment"=>(await db.ShipmentAsync(company,id))!.Number,
  "quotation"=>(await db.QuoteAsync(company,id,amounts:false))!.Number,
  _=>(await db.OrderAsync(company,id,false))!.Number
 };
 internal static async Task<AgentFileAttachmentPreview> PrepareConversationFile(IWorkspace db,Actor a,Guid conversation,AgentFileAttachmentInput input)
 {
  var file=await ReadAgentSource(db,a,conversation,input);
  var context=await Resolve(db,a,new(input.Kind,input.Id),"upload");Mutable(context);await BodyEditable(db,a,context,input.Category);BusinessExecutor.Version(context.Version,input.Version);
  var command=new AttachmentUpload(context.Target,input.Version,Guid.NewGuid(),input.Category,input.Description,input.ContainsPrices,true);CheckMetadata(command,context);
  CheckDuplicate(await db.AttachmentsAsync(a.CompanyId,context.Target,true),file.Sha256,input.Category);
  var number=await AttachmentDocumentNumber(db,a.CompanyId,input.Kind,input.Id);
  return new(input.FileId,file.Name,file.Sha256,file.Size,input.Kind,input.Id,context.Version,number,context.Target.VersionId,input.Category,input.Description,input.Kind!="shipment"||input.ContainsPrices)
   {SourceNumber=input.FromAttachment?await AttachmentDocumentNumber(db,a.CompanyId,file.Target.Kind,file.Target.Id):null};
 }
 internal static async Task<Guid> SaveConversationFile(IWorkspace db,Actor a,Guid conversation,AgentFileAttachmentInput input,Guid key)
 {
  var source=await ReadAgentSource(db,a,conversation,input,data:true);
  var target=new AttachmentTarget(input.Kind,input.Id);
  var command=new AttachmentUpload(target,input.Version,key,input.Category,input.Description,input.ContainsPrices,true);
  var file=new DocumentAttachment{Id=input.AttachmentId,Name=source.Name,Data=source.Data,ContentType=source.ContentType,Size=source.Size,Sha256=source.Sha256};
  // Preserve the receipt identity used by previously prepared proposals.
  return await SaveUploadWithinAsync(db,a,command,file,("attachment.conversation",new{input,source.Sha256}));
 }
}
