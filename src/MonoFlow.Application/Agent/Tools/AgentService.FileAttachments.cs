using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddFileAttachmentTool(Actor actor,List<AgentTool> tools)
 {
  if(!new[]{"quotation","order","contract","shipment"}.Any(k=>actor.Has(k+".attachment.upload")))return;
  tools.Add(new("prepare_file_attachment","准备新增单据附件（含合同正文原件），关联到已查询或组合前项创建的目标单据。fileId 默认取会话文件；跨单据复用原件时 sourceKind=attachment，fileId 取来源单据详情的附件 id。复制保留哈希及含价标记，不改变原件或业务状态。复用签字回单后，receive 引用新附件 id。category只能是该单据支持的附件类型。"+AttachmentService.ArchivedContractUploadDescription+"签署件类别不等于已登记签署。存在相同类别原件时返回重复，不再复制。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"sourceKind":{"type":"string","enum":["conversation","attachment"]},"fileId":{"type":"string"},"kind":{"type":"string","enum":["quotation","order","contract","shipment"]},"id":{"type":"string"},"category":{"type":"string","description":"quotation:询价资料/报价确认/其他；order:客户采购单/订单确认函/其他；contract:合同正文/签署件/补充协议/其他；shipment:签字回单/物流凭证/交付照片/其他"},"description":{"type":"string"},"containsPrices":{"type":"boolean","description":"必填：kind=shipment 时明确填写 true 或 false，不能省略或填 null，表示签收文件是否含价格或其他商业条款；quotation/order/contract 固定按含价格处理，填任意值不影响结果"}},"required":["fileId","kind","id","category","description","containsPrices"]}""")));
 }
 static async Task<(string Text,bool Prepared)> PrepareFileAttachment(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,new[]{"fileId","kind","id","category","description"},"containsPrices","sourceKind");
  var input=new AgentFileAttachmentInput(ReadReference(args.GetProperty("fileId"),"$.fileId"),ReadText(args.GetProperty("kind"),"$.kind"),ReadReference(args.GetProperty("id"),"$.id"),0,ReadText(args.GetProperty("category"),"$.category"),ReadText(args.GetProperty("description"),"$.description"),ReadContainsPrices(args))
   {FromAttachment=OptionalText(args,"sourceKind")=="attachment"};
  input=input with{Version=ObservedVersion(guard,input.Kind,input.Id)};
  var known=input.FromAttachment?guard.Attachments.ContainsKey(input.FileId)||guard.AttachmentReads.Contains(input.FileId):guard.Files.Contains(input.FileId);
  if(!known)throw new ToolArgumentsException("$.fileId",expected:input.FromAttachment?"先查询来源单据详情，使用附件清单的 id":"当前会话文件 id");
  if(!guard.Documents.Any(d=>d.Id==input.Id&&d.Kind==input.Kind))throw new ToolArgumentsException("$.id",expected:"先查询目标单据详情，再使用真实标识");
  foreach(var viewer in audience)await CheckFileAttachmentAccess(db,viewer,conversation,input);
  var preview=await AttachmentService.PrepareConversationFile(db,executor,conversation,input);var payload=JsonSerializer.Serialize(input);var previewJson=JsonSerializer.Serialize(preview);
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=running.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=input.Kind,Operation="attachment",PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=input.Kind,Operation="attachment",Payload=payload,Preview=previewJson})});
  return("已准备原件关联，等待确认。",true);
 }
 static async Task CheckFileAttachmentAccess(IWorkspace db,Actor a,Guid conversation,AgentFileAttachmentInput input)
 {
  await AttachmentService.ReadAgentSource(db,a,conversation,input);
  ResourceAuthorization authorization;Shipment? shipment=null;
  if(input.Kind=="shipment"){shipment=await ShipmentService.Load(db,a,input.Id);authorization=ResourceAuthorization.For(shipment);}
  else if(input.Kind=="contract")authorization=ResourceAuthorization.For(await ContractService.Load(db,a,input.Id,includeAmounts:false));
  else authorization=ResourceAuthorization.For(input.Kind,(await SalesService.Load(db,a,input.Id,input.Kind=="order",includeAmounts:false)).Access);
  authorization.Require(a,input.Kind+".attachment.read");
  if(input.Kind!="shipment")authorization.Require(a,input.Kind+".amount.read");
  else if(input.ContainsPrices){if(shipment!.OrderId is null)throw new RuleViolation("独立发货仅支持不含价格的附件。");authorization.Require(a,"order.amount.read");}
 }
 static Task CheckFileAttachmentProposal(IWorkspace db,Actor a,AgentProposal p)=>CheckFileAttachmentAccess(db,a,p.ConversationId,JsonSerializer.Deserialize<AgentFileAttachmentInput>(p.PayloadJson)!);
 // Only a shipment receipt may legitimately be price-free, and that is a permission question. Every other
 // document is priced by policy, so the flag is not collected for them: asking the model to read prices out
 // of a file it cannot open produced guessed argument types instead of an answer.
 internal static bool ReadContainsPrices(JsonElement args)
 {
  // 非发货单据固定按含价格处理，这个字段不参与任何结果；模型仍可能按字符串提交，
  // 直接忽略，避免为了一个无关字段反复纠正参数。
  if(args.GetProperty("kind").GetString()!="shipment")return true;
  if(!args.TryGetProperty("containsPrices",out var value))throw new MissingInputException([new("$.containsPrices","是否含价格")]);
  return ReadBoolean(value,"$.containsPrices");
 }
 static async Task<Guid> ConfirmFileAttachment(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var input=JsonSerializer.Deserialize<AgentFileAttachmentInput>(p.PayloadJson)!;var preview=await AttachmentService.PrepareConversationFile(db,a,p.ConversationId,input);
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await AttachmentService.SaveConversationFile(db,a,p.ConversationId,input,p.Id);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Number);return id;
 }
}
