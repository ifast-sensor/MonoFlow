using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // 创建和修改共用字段定义，保持工具说明与实际解析一致。
 static JsonObject ShipmentFields()
 {
 var fields=JsonNode.Parse("""
 {"plannedDate":{"type":["string","null"],"description":"计划发货日期 yyyy-MM-dd；不能早于 date"},"recipient":{"type":"string","description":"收货人。新建时订单来源沿用订单收货人，租借来源沿用租借人。修改时省略保留"},"phone":{"type":"string","description":"收货电话。新建时订单或租借来源沿用来源电话，修改时省略保留"},"address":{"type":"string","description":"收货地址。新建时订单来源沿用订单地址，修改时省略保留"},"addressReason":{"type":"string","description":"更改已有收货资料时的原因"},"carrier":{"type":"string"},"trackingNo":{"type":"string"},"recipientContactId":{"type":["string","null"]},"shippingAddressId":{"type":["string","null"]},"purpose":{"type":"string","enum":["sale","sample","gift","repair","other"],"description":"直接发货必填用途；订单来源固定 sale；借用必须关联租借记录"},"lines":{"type":"array","minItems":1,"maxItems":100,"description":"本批完整明细；数量须明确，不默认发完。修改时遗漏的旧行将移出本批","items":{"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","description":"修改时沿用 get_shipment 的 lines[].id；新增行省略"},"orderId":{"type":"string","description":"本行所属订单。合并同一客户的多张订单发货时填写，省略沿用首张订单或原行。"},"orderItemId":{"type":"string","description":"订单内实物行填 get_order 的 lines[].id；随货附加行省略并填写实物产品和 SKU"},"loanItemId":{"type":"string","description":"租借来源每行必填：get_loan 的 lines[].id"},"productId":{"type":"string","description":"直接发货或随货附加行：search_sales_skus 返回的 productId，型号ID"},"specificationId":{"type":"string","description":"直接发货或随货附加行：search_sales_skus 返回的 id，SKU ID；借用行无 SKU，不推断默认规格"},"quantity":{"type":"integer","minimum":1},"serials":{"type":"array","items":{"type":"string","maxLength":80},"description":"可选序列号；修改时省略保留原值"}},"required":["quantity"]}}}
 """)!.AsObject();
  fields["overageReason"]=JsonSerializer.SerializeToNode(new{type="string",maxLength=1000,description="订单超量或随货附加行共用的业务说明，实际发货前须另行批准。"});
  fields["title"]=JsonSerializer.SerializeToNode(new{type="string",maxLength=120,description="可选业务标题；省略沿用，空字符串恢复按来源或客户及产品自动生成。仅待发货时可改；不会修改来源订单或历史打印文件。"});
  fields["lines"]!["items"]!["properties"]!["customSpecifications"]=CustomSpecificationsSchema();
  return fields;
 }
 static void AddShipmentTool(Actor a,List<AgentTool> tools)
 {
  if(!new[]{"shipment.view","shipment.write"}.All(a.Has))return;
  var fields=ShipmentFields();
  fields["sourceKind"]=JsonSerializer.SerializeToNode(new{type="string",@enum=new[]{"order","loan","direct"},description="来源：订单、租借或直接发货；省略按订单处理"});
  foreach(var key in new[]{"orderId","loanId","customerId"})fields[key]=JsonSerializer.SerializeToNode(new{type="string",description=key switch{"orderId"=>"订单来源必填，先读取 get_order","loanId"=>"租借来源必填，先读取 get_loan",_=>"直接发货必填，来自客户查询"}});
  fields["date"]=JsonSerializer.SerializeToNode(new{type="string",format="date",description="发货单日期 yyyy-MM-dd，不能晚于今天；实际发货日期在确认发货时登记"});
  tools.Add(new("prepare_shipment","准备新建发货单。可关联已确认订单、已有租借记录，或直接选择客户和实物 SKU。"+BusinessAgentQueries.ShipmentSpecificationScope+"订单内实物用 orderItemId 引用 get_order 的 requiresShipment=true 明细，同一行不能重复。超过 remainingQuantity 或随货附加订单外 SKU 时填 overageReason。附加行按所属订单填写 productId/specificationId，不计入订单行履约；实际发货须先批准超发。安排订单发货时，以合同明确的我方负责人（通常为订单负责人）作为交付经办人候选。用 get_order_delivery 按来源订单核对，已在名单则跳过，需补充时用 prepare_delivery_action 追加；合发时逐单核对。租借发货只补物流记录，不重复登记租借或归还。保存后为待发货（draft），可先打印随货；打印不改变状态，实际发出后再确认发货。保存不计实际发货；销售用途仍受合同签署策略约束。",JsonSerializer.SerializeToElement(new JsonObject{["type"]="object",["additionalProperties"]=false,["properties"]=fields,["required"]=new JsonArray("date","lines")})));
 }
 static List<ShipmentLineDraft> ReadShipmentLines(JsonElement batch,Shipment? old=null,string path="$.lines")
 {
  if(batch.ValueKind!=JsonValueKind.Array)throw ArgumentError(path,"发货明细数组",batch);
  var result=new List<ShipmentLineDraft>();var index=0;
  foreach(var item in batch.EnumerateArray())
  {
   CheckOptional(item,["quantity"],"id","orderId","orderItemId","loanItemId","productId","specificationId","customSpecifications","serials");var at=path+"["+index+++ "]";
   Guid? Id(string key)=>item.TryGetProperty(key,out var value)?ReadOptionalId(value,at+"."+key):null;
   var line=new ShipmentLineDraft{OrderId=Id("orderId"),OrderItemId=Id("orderItemId"),LoanItemId=Id("loanItemId"),ProductId=Id("productId")??Guid.Empty,SpecificationId=Id("specificationId"),Quantity=ReadNumber(item.GetProperty("quantity"),at+".quantity")};
   var id=Id("id");
   // 直接发货同一 SKU 可有多种定制，必须按行 id 修改；省略 id 即新增。
   var previous=id is Guid known?old?.Lines.SingleOrDefault(x=>x.Id==known):old?.Lines.SingleOrDefault(x=>line.OrderItemId is not null&&x.OrderItemId==line.OrderItemId||line.LoanItemId is not null&&x.LoanItemId==line.LoanItemId);
   if(id is not null&&previous is null)throw new RuleViolation("发货行 id 必须来自当前发货单；新增行请省略 id。");
   line.Id=previous?.Id??Guid.NewGuid();
   if(previous is not null){line.OrderId??=previous.OrderId;line.OrderItemId??=previous.OrderItemId;line.LoanItemId??=previous.LoanItemId;if(line.ProductId==Guid.Empty)line.ProductId=previous.ProductId;line.SpecificationId??=previous.SpecificationId;}
   line.CustomSpecifications=item.TryGetProperty("customSpecifications",out var custom)?ReadCustomSpecifications(custom,at+".customSpecifications"):old?.SourceKind=="direct"&&previous is not null?LineSpecification.Read(previous.SpecificationJson).CustomSpecifications:null;
   if(item.TryGetProperty("serials",out var serials)){if(serials.ValueKind!=JsonValueKind.Array)throw ArgumentError(at+".serials","序列号数组",serials);line.Serials=serials.EnumerateArray().Select(x=>ReadText(x,at+".serials")).ToList();}
   else line.Serials=previous?.Serials.Select(x=>x.Serial).ToList()??[];
   result.Add(line);
  }
  return result;
 }
 static async Task CheckShipmentSource(IWorkspace db,Actor viewer,ShipmentDraft d)
 {
  if(d.OrderId.HasValue){if(d.Lines.Any(l=>l.OrderItemId is null))viewer.Require("product.view");foreach(var order in d.OrderIds()){var o=await SalesService.Load(db,viewer,order,true,includeAmounts:false);ResourceAuthorization.ForShipmentSource("order",o.Access).Require(viewer,"shipment.view");}}
  else if(d.LoanId is Guid loan){var l=await LoanService.Load(db,viewer,loan);ResourceAuthorization.ForShipmentSource("loan",new(l.CompanyId,l.HandlerId,DeliveryUsers:new HashSet<Guid>{l.HandlerId})).Require(viewer,"shipment.view");}
  else {await CustomerActivityService.ReadCustomerWithinAsync(db,viewer,d.CustomerId);ResourceAuthorization.ForShipmentSource("direct",new(viewer.CompanyId,d.OwnerId,DeliveryUsers:new HashSet<Guid>{d.OwnerId})).Require(viewer,"shipment.view");viewer.Require("product.view");}
 }
 static async Task ObserveShipmentSource(IWorkspace db,Actor executor,ShipmentDraft d,AgentGuard guard,Shipment? previous=null)
 {
  if(d.OrderId.HasValue){if(d.OrderIds().Any(order=>!guard.ShipmentSources.Contains(order)))throw new RuleViolation("请先读取来源订单明细。");}
  else if(d.LoanId is Guid loan){if(!guard.LoanEdits.TryGetValue(loan,out var version))throw new RuleViolation("请先读取来源租借明细。");BusinessExecutor.Version((await LoanService.Load(db,executor,loan)).Version,version);}
  else
  {
   // 修改时客户来自已授权读取的原发货单，不要求重复搜索；新建仍须查证。
   if(!guard.Customers.Contains(d.CustomerId)&&previous?.CustomerId!=d.CustomerId)throw new RuleViolation("请先搜索并选择真实客户。");
  }
  if(d.LoanId is null){
   foreach(var line in d.Lines.Where(l=>d.OrderId is null||l.OrderItemId is null)){if(line.SpecificationId is not Guid sku||!guard.MasterEdits.TryGetValue(SpecificationKey(line.ProductId,sku),out var version))throw new RuleViolation("请先查询并选择实物 SKU。");var current=(await db.ProductSpecificationsAsync(executor.CompanyId,line.ProductId,false)).SingleOrDefault(x=>x.Id==sku)??throw new RuleViolation("SKU 已不存在。");BusinessExecutor.Version(current.Version,version);}
  }
 }
 static void ApplyShipmentFields(JsonElement args,ShipmentDraft d)
 {
  foreach(var entry in args.EnumerateObject())switch(entry.Name)
  {
   case "overageReason":d.OverageReason=ReadText(entry.Value,"$.overageReason");break;
   case "title":d.Title=ReadText(entry.Value,"$.title");break;
   case "plannedDate":d.PlannedDate=ReadOptionalDate(entry.Value,"$.plannedDate");break;
   case "recipientContactId":d.RecipientContactId=ReadOptionalId(entry.Value,"$.recipientContactId");break;
   case "shippingAddressId":d.ShippingAddressId=ReadOptionalId(entry.Value,"$.shippingAddressId");break;
   case "recipient":d.Recipient=ReadText(entry.Value,"$.recipient");break;case "phone":d.Phone=ReadText(entry.Value,"$.phone");break;
   case "address":d.Address=ReadText(entry.Value,"$.address");break;case "addressReason":d.AddressReason=ReadText(entry.Value,"$.addressReason");break;
   case "carrier":d.Carrier=ReadText(entry.Value,"$.carrier");break;case "trackingNo":d.TrackingNo=ReadText(entry.Value,"$.trackingNo");break;case "purpose":d.Purpose=ReadText(entry.Value,"$.purpose");break;
  }
 }
 static async Task<(string Text,bool Prepared)> PrepareShipment(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["date","lines"],ShipmentFields().Select(x=>x.Key).Where(x=>x!="lines").Concat(["sourceKind","orderId","loanId","customerId"]).ToArray());
  Guid? Id(string key)=>args.TryGetProperty(key,out var value)?ReadOptionalId(value,"$."+key):null;
  var draft=new ShipmentDraft{SourceKind=args.TryGetProperty("sourceKind",out var source)?ReadText(source,"$.sourceKind"):"order",OrderId=Id("orderId"),LoanId=Id("loanId"),CustomerId=Id("customerId")??Guid.Empty,OwnerId=executor.Id,Date=ReadDate(args.GetProperty("date"),"$.date"),Lines=ReadShipmentLines(args.GetProperty("lines"))};
  if(draft.SourceKind=="direct"&&!args.TryGetProperty("purpose",out _))throw new RuleViolation("直接发货请明确用途。");
  await ObserveShipmentSource(db,executor,draft,guard);
  if(draft.OrderId is Guid orderId){var order=await SalesService.Load(db,executor,orderId,true,includeAmounts:false);draft.CustomerId=order.CustomerId;draft.Recipient=order.Recipient;draft.Phone=order.Phone;draft.Address=order.ShippingAddress;draft.RecipientContactId=order.RecipientContactId;draft.ShippingAddressId=order.ShippingAddressId;}
  if(draft.LoanId is Guid loanId){var loan=await LoanService.Load(db,executor,loanId);draft.CustomerId=loan.CustomerId;draft.Purpose="loan";draft.Recipient=loan.Borrower;draft.Phone=loan.Phone;}
  ApplyShipmentFields(args,draft);foreach(var viewer in audience)await CheckShipmentSource(db,viewer,draft);
  await ContactAudience(db,executor,audience,draft.CustomerId,null,draft.RecipientContactId,draft.ShippingAddressId);
  var preview=await ShipmentService.PrepareAgentDraftAsync(db,executor,draft);var payload=JsonSerializer.Serialize(draft);var previewJson=JsonSerializer.Serialize(preview);const string kind="shipment";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Payload=payload,Preview=previewJson})});
  return("已准备待发货单，尚未保存或实际发货。",true);
 }
 static async Task CheckShipmentProposal(IWorkspace db,Actor viewer,AgentProposal proposal)
 {
  var draft=JsonSerializer.Deserialize<ShipmentDraft>(proposal.PayloadJson)!;
  if(proposal.Operation=="update")await ShipmentService.Load(db,viewer,draft.Id);
  await CheckShipmentSource(db,viewer,draft);
  if(proposal.ResultId is Guid result)await ShipmentService.Load(db,viewer,result);
 }
 static async Task<Guid> ConfirmShipment(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var draft=JsonSerializer.Deserialize<ShipmentDraft>(p.PayloadJson)!;
  AgentShipmentPreview preview;
  try{preview=await ShipmentService.PrepareAgentDraftAsync(db,a,draft);}
  catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  if(Hash(new{p.Kind,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await ShipmentService.SaveWithinAsync(db,a,draft,p.Id);var shipment=(await db.ShipmentAsync(a.CompanyId,id))!;
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,shipment.Number);return id;
 }
}
