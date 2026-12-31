using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record AgentCopyInput(string Kind,Guid Id,long Version);
public sealed record AgentCopyPreview(Guid SourceId,string SourceNumber,string Kind,string CustomerName,int LineCount,decimal? Gross,DateOnly? ValidUntil);
public sealed record AgentOrderDeliveryInput(Guid OrderId,long Version,string Recipient,string Phone,string ShippingAddress,string CustomerPo,string Instructions,Guid? RecipientContactId,Guid? ShippingAddressId,Dictionary<Guid,DateOnly?> Dates,string Reason);
public sealed partial class AgentService
{
 static void AddCommercialTools(Actor a,List<AgentTool> tools)
 {
  if(a.Has("quotation.view")&&a.Has("quotation.amount.read")||a.Has("order.view")&&a.Has("order.amount.read"))
   tools.Add(new("prepare_copy_document","用于准备把报价或订单复制为新草稿；不修改来源单据。先 search/get 读取来源并确认金额权限。复制保留客户、明细、价格、条款和交付资料，生成新单据编号和新明细行；报价有效期改为今天起 30 天，订单清空客户采购单日期。系统记录复制来源，便于追溯。新草稿仍需按当前权限核对后保存；复制不发布、不确认，也不复制流程审批结果。从零新建用 prepare_quotation 或 prepare_order；报价转订单用 prepare_quotation_conversion；本工具只按来源复制。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["quotation","order"]},"id":{"type":"string","format":"uuid","description":"同类型详情返回的完整 UUID"}},"required":["kind","id"]}""")));
  if(a.Has("order.view")&&a.Has("order.write"))
   tools.Add(new("prepare_order_delivery","用于准备修改订单的收货资料和约定行交期（不是实际发货日；登记发货不改写约定交期）；不改变成交明细、金额或订单状态。先 get_order 读取当前收货信息和逐行交期；只提交要改的字段，未提及的保留，dates 只列要改的行，未列出的行沿用当前交期。确认订单后修改必须填写变更原因，系统会保存修改前快照。收件人、电话、地址、采购单号和说明可留空表示清空；行交期不能早于订单日期。收货联系人/地址 id 来自 get_customer。商务联系人用 prepare_order_update 的 changes.contact；产品、数量、价格用 prepare_order_update；本批发货用 prepare_shipment 或 prepare_shipment_update；本工具只改订单收货资料和行交期。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"orderId":{"type":"string","format":"uuid"},"recipient":{"type":["string","null"],"maxLength":80,"description":"收货联系人；省略保留原值，空字符串清空"},"phone":{"type":["string","null"],"maxLength":50},"shippingAddress":{"type":["string","null"],"maxLength":500},"customerPo":{"type":["string","null"],"maxLength":100,"description":"客户采购单号"},"instructions":{"type":["string","null"],"maxLength":1000,"description":"交付说明"},"recipientContactId":{"type":["string","null"],"format":"uuid","description":"可选：get_customer 联系人 id"},"shippingAddressId":{"type":["string","null"],"format":"uuid","description":"可选：get_customer 收货地址 id"},"dates":{"type":["array","null"],"maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"lineId":{"type":"string","format":"uuid","description":"get_order 明细行 id"},"date":{"type":["string","null"],"format":"date","description":"yyyy-MM-dd；null 表示清空该行交期"}},"required":["lineId","date"]},"description":"只列要改的行交期"},"reason":{"type":["string","null"],"maxLength":1000,"description":"已确认订单的变更原因"}},"required":["orderId"]}""")));
 }
 static async Task<(string Text,bool Prepared)> PrepareCopyDocument(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"kind","id");var kind=ReadText(args.GetProperty("kind"),"$.kind");if(kind is not("quotation" or "order"))throw new ToolArgumentsException("$.kind",expected:"quotation 或 order");var id=ReadReference(args.GetProperty("id"),"$.id");
  if(!guard.Documents.Any(d=>d.Kind==kind&&d.Id==id))throw new ToolArgumentsException("$.id",expected:"已查询的同类型单据 id",actual:"单据引用尚未查询");
  var source=await SalesService.Load(db,executor,id,kind=="order");var authorization=ResourceAuthorization.For(kind,source.Access);authorization.RequireAll(audience,kind+".amount.read");authorization.Require(executor,kind+".amount.read");
  var input=new AgentCopyInput(kind,id,source.Version);
  await AddModuleProposal(db,requester,executor,conversation,running,kind,"copy",input,await CopyPreview(db,executor,input));
  return("复制草稿已准备，等待确认；来源单据不会改变。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareOrderDelivery(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["orderId"],"recipient","phone","shippingAddress","customerPo","instructions","recipientContactId","shippingAddressId","dates","reason");
  var orderId=ReadReference(args.GetProperty("orderId"),"$.orderId");
  if(!guard.Documents.Any(d=>d.Kind=="order"&&d.Id==orderId))throw new ToolArgumentsException("$.orderId",expected:"已查询订单 id",actual:"单据引用尚未查询");
  var o=await SalesService.Load(db,executor,orderId,true);var authorization=ResourceAuthorization.For("order",o.Access);authorization.RequireAll(audience,"order.amount.read");authorization.Require(executor,"order.write");
  var changed=false;
  string Text(string key,string fallback){if(!args.TryGetProperty(key,out var value))return fallback;changed=true;return value.ValueKind==JsonValueKind.Null?"":ReadText(value,"$."+key);}
  var recipient=Text("recipient",o.Recipient);var phone=Text("phone",o.Phone);var address=Text("shippingAddress",o.ShippingAddress);var customerPo=Text("customerPo",o.CustomerPo);var instructions=Text("instructions",o.DeliveryInstructions);
  Guid? recipientContact=null,shippingAddress=null;
  if(args.TryGetProperty("recipientContactId",out var contactNode)){changed=true;recipientContact=contactNode.ValueKind==JsonValueKind.Null?null:ReadReference(contactNode,"$.recipientContactId");}
  if(args.TryGetProperty("shippingAddressId",out var addressNode)){changed=true;shippingAddress=addressNode.ValueKind==JsonValueKind.Null?null:ReadReference(addressNode,"$.shippingAddressId");}
  var reason=OptionalText(args,"reason")??"";
  var dates=o.Lines.ToDictionary(l=>l.Id,l=>(DateOnly?)l.DeliveryDate);
  if(args.TryGetProperty("dates",out var dateNode)&&dateNode.ValueKind!=JsonValueKind.Null)
  {
   if(dateNode.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.dates","{lineId,date} 数组；不改交期时省略该键",dateNode);
   changed=true;var index=0;
   foreach(var item in dateNode.EnumerateArray())
   {
    var path=$"$.dates[{index++}]";CheckObject(item,"lineId","date");var lineId=ReadReference(item.GetProperty("lineId"),path+".lineId");
    if(!dates.ContainsKey(lineId))throw new ToolArgumentsException(path+".lineId",expected:"get_order 返回的明细行 id",actual:"不属于当前订单");
    var dateNodeValue=item.GetProperty("date");dates[lineId]=dateNodeValue.ValueKind==JsonValueKind.Null?null:ReadDate(dateNodeValue,path+".date");
   }
  }
  if(!changed)throw new RuleViolation("没有需要保存的收货资料或交期修改。");
  if(o.Status=="confirmed"&&reason.Length==0)throw new RuleViolation("请填写交付资料变更原因。");
  var input=new AgentOrderDeliveryInput(orderId,o.Version,recipient,phone,address,customerPo,instructions,recipientContact,shippingAddress,dates,reason);
  await AddModuleProposal(db,requester,executor,conversation,running,"order","delivery",input,await OrderDeliveryPreview(db,executor,input));
  return("订单收货资料和行交期修改已准备，等待确认；订单状态和成交内容不会改变。",true);
 }
 static async Task<AgentCopyPreview> CopyPreview(IWorkspace db,Actor a,AgentCopyInput input)
 {
  var source=await SalesService.Load(db,a,input.Id,input.Kind=="order",includeAmounts:false);
  return new(input.Id,source.Number,input.Kind,source.CustomerName,source.Lines.Count,source.Gross,input.Kind=="quotation"?BusinessDate.Today.AddDays(30):null);
 }
 static async Task<AgentMaintenancePreview> OrderDeliveryPreview(IWorkspace db,Actor a,AgentOrderDeliveryInput input)
 {
  var o=await SalesService.Load(db,a,input.OrderId,true,includeAmounts:false);
  var before=o.Lines.Select(l=>new{lineId=l.Id,date=l.DeliveryDate}).ToArray();
  var after=o.Lines.Select(l=>new{lineId=l.Id,date=input.Dates.TryGetValue(l.Id,out var d)?d:(DateOnly?)l.DeliveryDate}).ToArray();
  return new("order","delivery",input.OrderId,o.Version,o.Number,
   Snapshot(new{recipient=o.Recipient,phone=o.Phone,shippingAddress=o.ShippingAddress,customerPo=o.CustomerPo,instructions=o.DeliveryInstructions,dates=before}),
   Snapshot(new{recipient=input.Recipient,phone=input.Phone,shippingAddress=input.ShippingAddress,customerPo=input.CustomerPo,instructions=input.Instructions,dates=after}));
 }
 static async Task<Guid> ConfirmCopyDocument(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentCopyInput>(p.PayloadJson)!;var id=await SalesService.CopyWithinAsync(db,a,new CopyCommercial(input.Kind,input.Id,input.Version,p.Id));
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 static async Task<Guid> ConfirmOrderDelivery(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentOrderDeliveryInput>(p.PayloadJson)!;var plan=new OrderDeliveryPlan(input.OrderId,input.Version,p.Id,input.Recipient,input.Phone,input.ShippingAddress,input.CustomerPo,input.Instructions,input.Dates,input.Reason){RecipientContactId=input.RecipientContactId,ShippingAddressId=input.ShippingAddressId};
  var id=await SalesService.SaveDeliveryPlanWithinAsync(db,a,plan,"order.delivery.plan",plan);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 static async Task ReadCopyDocument(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentCopyInput>(p.PayloadJson)!;var source=await SalesService.Load(db,a,input.Id,input.Kind=="order",includeAmounts:false);ResourceAuthorization.For(input.Kind,source.Access).Require(a,input.Kind+".view");ResourceAuthorization.For(input.Kind,source.Access).Require(a,input.Kind+".amount.read");
 }
 static async Task ReadOrderDelivery(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentOrderDeliveryInput>(p.PayloadJson)!;var o=await SalesService.Load(db,a,input.OrderId,true,includeAmounts:false);ResourceAuthorization.For("order",o.Access).Require(a,"order.view","order.amount.read");
 }
}