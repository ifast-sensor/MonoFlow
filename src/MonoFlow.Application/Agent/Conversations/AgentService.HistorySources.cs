using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 enum HistorySourceAccess { Denied, Available, Unavailable }
 static async Task<bool> HistoryDocumentOutput(IWorkspace db,Actor a,Guid id)
 {
  if(await db.DocumentOutputAsync(a.CompanyId,id) is not null){await DocumentPrintService.ReadOutputWithinAsync(db,a,id);return true;}
  var source=await db.DeletedDocumentSourceAsync(a.CompanyId,"output",id)??throw new RuleViolation("输出文件访问范围无法核验。");
  if(await HistoryDocument(db,a,new(source.Kind,source.Id,"",source.Kind!="shipment"))){await DocumentPrintService.Source(db,a,new(source.Kind,source.Id));return false;}
  a.Require("template.use");source.RequireRead(a,source.Kind+".print");return false;
 }
 static async Task<bool> HistoryDocumentWorkItem(IWorkspace db,Actor a,Guid id)
 {
  if(await db.WorkItemAsync(a.CompanyId,id) is { } item)return await HistoryDocument(db,a,new(item.Kind,item.DocumentId,item.Number,true));
  var source=await db.DeletedDocumentSourceAsync(a.CompanyId,"work-item",id)??throw new RuleViolation("待办访问范围无法核验。");
  source.RequireRead(a);return false;
 }
 // 已删除单据按删除时的归属和当前权限读取历史；缺少可信元数据时仍拒绝访问。
 static async Task<bool> HistoryDocument(IWorkspace db,Actor a,AgentDocumentReference reference)
 {
  if(reference.Kind=="shipment")
  {
   if(await db.ShipmentAsync(a.CompanyId,reference.Id) is {} shipment)
   {
    new DeletedDocumentSource("shipment",shipment.Id,shipment.Access){SourceKind=shipment.SourceKind}.RequireRead(a,amounts:reference.Amounts);return true;
   }
   var deleted=await db.DeletedDocumentSourceAsync(a.CompanyId,"document",reference.Id);
   if(deleted?.Kind!="shipment")throw new RuleViolation("发货单历史访问范围无法核验。");
   deleted.RequireRead(a,amounts:reference.Amounts);return false;
  }
  ResourceAccess? access=reference.Kind switch
  {
   "order"=>(await db.OrderAsync(a.CompanyId,reference.Id,false))?.Access,
   "contract"=>(await db.ContractAsync(a.CompanyId,reference.Id,amounts:false))?.Access,
   "quotation"=>(await db.QuoteAsync(a.CompanyId,reference.Id,null,false))?.Access,
   _=>throw new RuleViolation("对话引用资料不可访问，请新建对话。")
  };
  var available=access is not null;
  access??=await db.DeletedDocumentAccessAsync(a.CompanyId,reference.Kind,reference.Id)
   ??throw new RuleViolation("单据历史访问范围无法核验。");
  var authorization=ResourceAuthorization.For(reference.Kind,access);
  authorization.Require(a,reference.Kind+".view");
  if(reference.Amounts)authorization.Require(a,reference.Kind+".amount.read");
  return available;
 }
 // Missing content is not a permission decision. Only retained, company-scoped metadata
 // can establish current access; absent metadata remains fail-closed.
 static async Task<bool> HistoryKnowledgeDocument(IWorkspace db,Actor a,Guid id,Guid? version=null)
 {
  var document=await db.KnowledgeAsync(a.CompanyId,id)??throw new RuleViolation("资料访问范围无法核验。");
  if(!KnowledgeAccess.CanReadHistory(a,document)||a.IsCustomer&&version.HasValue&&document.PublishedVersionId!=version)throw new RuleViolation("资料已不在当前授权范围。");
  return document.RemovedAt is null;
 }
 static async Task<bool> HistoryKnowledgeReference(IWorkspace db,Actor a,KnowledgeReference reference)
 {
  var version=await db.KnowledgeVersionAsync(a.CompanyId,reference.VersionId)??throw new RuleViolation("引用版本的访问范围无法核验。");
  if(!await HistoryKnowledgeDocument(db,a,version.DocumentId,version.Id)||version.CleanedAt is not null)return false;
  var chunk=await db.KnowledgeChunkAsync(a,reference.ChunkId);
  return chunk is not null&&chunk.VersionId==reference.VersionId&&chunk.Sha256==reference.Sha256;
 }
 static async Task<bool> HistoryConversationFile(IWorkspace db,Actor a,Guid id,Guid? conversation=null)
 {
  var file=await db.ConversationFileHistoryAsync(a,id)??throw new RuleViolation("会话原件访问范围无法核验。");
  if(conversation.HasValue&&file.ConversationId!=conversation)throw new RuleViolation("原件不属于当前会话。");
  return file.RemovedAt is null;
 }
 static async Task CheckHistoricalProposalRead(IWorkspace db,Actor a,AgentProposal p,AgentGuard guard,HashSet<string> unavailable)
 {
  if(p.State=="pending"){await CheckProposalRead(db,a,p);return;}
  p.UnavailableSources=unavailable;
  if(p.State=="confirmed"&&p.Operation=="convert"&&p.Kind=="quotation"&&p.ResultId is Guid convertedOrder){
   var input=JsonSerializer.Deserialize<AgentQuoteConversion>(p.PayloadJson)!;
   if(!await HistoryDocument(db,a,new("quotation",input.Id,"",true)))unavailable.Add("quotation/"+input.Id);
   if(!await HistoryDocument(db,a,new("order",convertedOrder,"",true))){unavailable.Add("order/"+convertedOrder);p.ResultUnavailable=true;}return;
  }
  if(p.State=="confirmed"&&p.Kind=="shipment"&&p.ResultId is Guid shipmentId&&await db.DeletedDocumentSourceAsync(a.CompanyId,"document",shipmentId) is {Kind:"shipment"} shipmentSource)
  {shipmentSource.RequireRead(a);unavailable.Add("shipment/"+shipmentId);p.ResultUnavailable=true;return;}
  if(p.State=="confirmed"&&p.Kind is "quotation" or "order" or "contract"&&p.ResultId is Guid documentId
      &&await db.DeletedDocumentAccessAsync(a.CompanyId,p.Kind,documentId) is { } documentAccess)
  {new DeletedDocumentSource(p.Kind,documentId,documentAccess).RequireRead(a);unavailable.Add(p.Kind+"/"+documentId);p.ResultUnavailable=true;return;}
  // 附件、备注和待办提案返回子记录 id，不能把它们当作合同或订单 id。
  if(p.State=="confirmed"&&p.Kind is "quotation" or "order" or "contract" or "shipment" or "workitem"&&p.ResultId is Guid sourceId)
  {
   var sourceKind=p.Operation is "attachment" or "attachment_remove" or "attachment_replace" or "attachment_cleanup"?"attachment":p.Operation=="comment"?"comment":"work-item";
   if(await db.DeletedDocumentSourceAsync(a.CompanyId,sourceKind,sourceId) is { } source)
   {source.RequireRead(a,sourceKind=="attachment"?source.Kind+".attachment.read":null);unavailable.Add(sourceKind+"/"+sourceId);p.ResultUnavailable=true;return;}
  }
  if(p.Operation=="create"&&p.Kind is "pdf" or "word" or "excel"){await CheckHistoricalFileEditRead(db,a,p,unavailable);return;}
  if(p.Kind=="operations") {await CheckOperationsProposal(db,a,p,guard,unavailable);return;}
  if(p.Kind=="file"){
   var d=JsonSerializer.Deserialize<FileRenameDraft>(p.PayloadJson)!;
   if(a.IsCustomer)throw new RuleViolation("文件维护记录仅限内部人员。");
   var available=d.Source=="conversation"?await HistoryConversationFile(db,a,d.Id,p.ConversationId):await HistoryKnowledgeDocument(db,a,d.DocumentId!.Value,d.Id);
   if(!available){unavailable.Add(d.Source=="conversation"?"file/"+d.Id:"knowledge-document/"+d.DocumentId);p.ResultUnavailable=true;}return;
  }
  if(p.Kind=="deletion"){
   var input=JsonSerializer.Deserialize<AgentDeletionInput>(p.PayloadJson)!;
   if(input.Kind=="knowledge"){foreach(var item in input.Items)if(!await HistoryKnowledgeDocument(db,a,item.Id)){unavailable.Add("knowledge-document/"+item.Id);p.ResultUnavailable=true;}return;}
   if(input.Kind is "quotation" or "order" or "contract" or "shipment"){
    foreach(var item in input.Items)if(!await HistoryDocument(db,a,new(input.Kind,item.Id,"",false))){unavailable.Add(input.Kind+"/"+item.Id);p.ResultUnavailable=true;}return;
   }
  }
  if(p.Kind=="artifact"&&p.State=="confirmed"&&p.ResultId is Guid artifact){if(!await AgentArtifactService.HistoryAvailableWithinAsync(db,a,artifact)){unavailable.Add("artifact/"+artifact);p.ResultUnavailable=true;}return;}
  if(p.Kind!="knowledge"){await CheckProposalRead(db,a,p);return;}
  Guid id;
  switch(p.Operation)
  {
   case "scope":id=JsonSerializer.Deserialize<AgentKnowledgeScopeInput>(p.PayloadJson)!.DocumentId;break;
   case "version":id=JsonSerializer.Deserialize<AgentKnowledgeVersionInput>(p.PayloadJson)!.DocumentId;break;
   case "retry":case "index_retry":case "cancel":case "remove":id=JsonSerializer.Deserialize<AgentKnowledgeActionInput>(p.PayloadJson)!.DocumentId;break;
   case "correction_save":case "correction_submit":id=JsonSerializer.Deserialize<AgentCorrectionInput>(p.PayloadJson)!.DocumentId;break;
   case "link":case "unlink":a.Require("product.view");id=JsonSerializer.Deserialize<AgentKnowledgeLinkInput>(p.PayloadJson)!.DocumentId;break;
   case "visibility":case "publish":case "withdraw":
    if(a.IsCustomer)throw new RuleViolation("资料维护记录仅限内部人员。");id=JsonSerializer.Deserialize<KnowledgeAccessChange>(p.PayloadJson)!.Id;break;
   case "artifact_import" when p.State=="confirmed"&&p.ResultId.HasValue:id=p.ResultId.Value;break;
   case "import":case "compose":
    var input=JsonSerializer.Deserialize<KnowledgePublicationInput>(p.PayloadJson)!;a.Require("knowledge.view");a.Require("product.view");
    foreach(var file in input.SourceFiles.Concat(input.FileId is Guid fid?[fid]:[]).Distinct())if(!await HistoryConversationFile(db,a,file,p.ConversationId))unavailable.Add("file/"+file);
    foreach(var chunk in input.SourceChunks){var reference=guard.Knowledge.SingleOrDefault(k=>k.ChunkId==chunk)??throw new RuleViolation("引用资料访问范围无法核验。");if(!await HistoryKnowledgeReference(db,a,reference))unavailable.Add("knowledge/"+chunk);}
    if(p.State!="confirmed"||p.ResultId is null)return;id=p.ResultId.Value;break;
   default:await CheckProposalRead(db,a,p);return;
  }
  if(!await HistoryKnowledgeDocument(db,a,id)){unavailable.Add("knowledge-document/"+id);p.ResultUnavailable=true;}
 }
 // 旧文件编辑提案仅保留历史读取；不恢复已停用的确认和执行入口。
 sealed record HistoricalFileEdit(FileEditSource? Source);
 static async Task CheckHistoricalFileEditRead(IWorkspace db,Actor a,AgentProposal p,HashSet<string> unavailable)
 {
  if(a.IsCustomer)throw new RuleViolation("文件编辑记录仅限内部人员。");
  FileEditSource source;
  try{source=JsonSerializer.Deserialize<HistoricalFileEdit>(p.PayloadJson)?.Source??throw new RuleViolation("文件来源访问范围无法核验。");}
  catch(JsonException){throw new RuleViolation("文件来源访问范围无法核验。");}
  if(source.Kind=="conversation"){
   if(!await HistoryConversationFile(db,a,source.Id,p.ConversationId))unavailable.Add("file/"+source.Id);
  }else if(source.Kind=="knowledge"){
   var version=await db.KnowledgeVersionAsync(a.CompanyId,source.Id)??throw new RuleViolation("资料版本的访问范围无法核验。");
   if(!await HistoryKnowledgeDocument(db,a,version.DocumentId,version.Id))unavailable.Add("knowledge-document/"+version.DocumentId);
  }else throw new RuleViolation("文件来源访问范围无法核验。");
  if(p.ResultId is Guid result&&!await HistoryConversationFile(db,a,result,p.ConversationId)){unavailable.Add("file/"+result);p.ResultUnavailable=true;}
 }
}
