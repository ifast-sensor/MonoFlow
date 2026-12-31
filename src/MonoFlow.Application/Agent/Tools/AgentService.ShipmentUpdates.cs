using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddShipmentUpdateTool(Actor a,List<AgentTool> tools)
 {
  if(!CanOfferDocumentUpdate(a,"shipment"))return;
  var schema=new JsonObject{["type"]="object",["additionalProperties"]=false,["properties"]=new JsonObject{["shipmentId"]=new JsonObject{["type"]="string"},["changes"]=new JsonObject{["type"]="object",["additionalProperties"]=false,["minProperties"]=1,["properties"]=ShipmentFields()}},["required"]=new JsonArray("shipmentId","changes")};
  AddDocumentCorrectionSchema(schema,"shipment");
  tools.Add(new("prepare_shipment_update","修改待发货单，或纠正已发/已签收单据的录入错误。普通修改限 draft。先读取 get_shipment；只提交需修改的字段，省略保持原值。title 可微调业务标题，不修改来源订单或历史打印文件；标题修改后重新生成打印文件。lines 为完整本批，保留旧行 id；修改数量、定制项或新增行前读取相应订单、借用或 SKU。"+BusinessAgentQueries.ShipmentSpecificationScope+"来源订单的规格调整由 prepare_order_update 同步到相关待发货单。来源与客户不能更换；订单内实物用 orderItemId；超量或随货附加行填 overageReason，保存后按新版本重新核对放行。收货资料变更须填写本次原因。保存不计实际发货。"+DocumentCorrectionHelp,JsonSerializer.SerializeToElement(schema)));
 }
 static async Task<(string Text,bool Prepared)> PrepareShipmentUpdate(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  if(CorrectionRequested(args))return await PrepareDocumentCorrection(db,requester,executor,audience,conversation,turn,running,args,guard,"shipment","shipmentId");
  CheckOptional(args,["shipmentId","changes"],"correction");var id=ReadReference(args.GetProperty("shipmentId"),"$.shipmentId");var version=ObservedVersion(guard,"shipment",id);
  var old=await ShipmentService.Load(db,executor,id);ResourceAuthorization.For(old).RequireAll(audience);BusinessExecutor.Version(old.Version,version);
  var changes=args.GetProperty("changes");CheckOptional(changes,[],ShipmentFields().Select(x=>x.Key).ToArray());if(!changes.EnumerateObject().Any())throw new RuleViolation("请提交需要修改的字段。");
  var draft=ShipmentService.Draft(old);ApplyShipmentFields(changes,draft);
  if(changes.TryGetProperty("lines",out var lines)){draft.Lines=ReadShipmentLines(lines,old,"$.changes.lines");await ObserveShipmentSource(db,executor,draft,guard,old);if(draft.OrderId.HasValue)foreach(var viewer in audience)await CheckShipmentSource(db,viewer,draft);}
  if((draft.RecipientContactId!=old.RecipientContactId||draft.ShippingAddressId!=old.ShippingAddressId||draft.Recipient!=old.Recipient||draft.Phone!=old.Phone||draft.Address!=old.Address)&&(!changes.TryGetProperty("addressReason",out _)||string.IsNullOrWhiteSpace(draft.AddressReason)))throw new RuleViolation("收货资料变更须明确填写本次调整原因。");
  await ContactAudience(db,executor,audience,old.CustomerId,null,draft.RecipientContactId,draft.ShippingAddressId);
  var preview=await ShipmentService.PrepareAgentUpdateAsync(db,executor,draft);
  if(JsonSerializer.Serialize(draft)==JsonSerializer.Serialize(ShipmentService.Draft(old)))throw new RuleViolation("没有需要保存的发货修改。");
  var payload=JsonSerializer.Serialize(draft);var previewJson=JsonSerializer.Serialize(preview);const string kind="shipment",operation="update";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=previewJson})});
  return("已准备待发货单修改，尚未更新。",true);
 }
 static async Task<Guid> ConfirmShipmentUpdate(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var draft=JsonSerializer.Deserialize<ShipmentDraft>(p.PayloadJson)!;AgentShipmentUpdatePreview preview;
  try{preview=await ShipmentService.PrepareAgentUpdateAsync(db,a,draft);}catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await ShipmentService.SaveWithinAsync(db,a,draft,p.Id);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Number);return id;
 }
}
