using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 sealed record ShipmentFollowUp(Guid Id,long Version,string Action,string Reason,Guid? OrderId,long OrderVersion,Dictionary<Guid,Guid> Lines)
 {
  public IReadOnlyList<ShipmentOverageLine>? Overages{get;init;}
  public string Operation=>Action switch{"release"=>"advance_release","release_overage"=>"overage_release",_=>"order_link"};
 }
 static void AddShipmentFollowUpTool(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("shipment.view")||!a.Has("shipment.release")&&!a.Has("shipment.overage.release")&&!(a.Has("shipment.write")&&a.Has("shipment.confirm")))return;
  tools.Add(new("prepare_shipment_follow_up","准备订单超发审批、无订单先行发货审批或后补关联订单。先读取 get_shipment。release_overage 按已保存的超发说明和当前逐行超发量审批，不代替确认发货。release 仅用于无订单的直接销售待发货单，须有用户明确的先行发货原因及放行权限；不改变用途，不代表已实际发货。link_order 用于已实际发出的直接销售发货，须再读同客户 get_order，逐条匹配产品、SKU、实际交付规格（含定制项）、单位及剩余数量；整单只能关联一个订单，不新建发货、不重复计数。收货信息沿用原发货快照，客户常用地址另按用户要求维护，不覆盖默认地址。",ToolSchema("""
  {"type":"object","additionalProperties":false,"properties":{"shipmentId":{"type":"string","format":"uuid"},"action":{"type":"string","enum":["release","release_overage","link_order"]},"reason":{"type":["string","null"],"maxLength":1000,"description":"超发放行沿用草稿说明可填 null，其他动作填写原因"},"orderId":{"type":["string","null"],"format":"uuid"},"lines":{"type":"array","maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"shipmentLineId":{"type":"string","format":"uuid"},"orderLineId":{"type":"string","format":"uuid"}},"required":["shipmentLineId","orderLineId"]},"description":"关联订单时完整填写每条发货行的对应关系；放行时填空数组。数量由系统取实际发货，不由模型重填。"}},"required":["shipmentId","action","reason","orderId","lines"]}
  """)));
 }
 static async Task ReadShipmentFollowUp(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<ShipmentFollowUp>(p.PayloadJson)!;await ShipmentService.Load(db,a,input.Id);
  if(input.OrderId is Guid order)await SalesService.Load(db,a,order,true,includeAmounts:false);
 }
 static async Task<AgentMaintenancePreview> ShipmentFollowUpPreview(IWorkspace db,Actor a,ShipmentFollowUp input)
 {
  if(!(await db.AgentPolicyAsync(a.CompanyId)).EnableStateActions)throw new RuleViolation("当前部署尚未开放小易正式状态动作。");
  var s=await ShipmentService.Load(db,a,input.Id);SalesDocument? order=null;if(input.OrderId is Guid id)order=await SalesService.Load(db,a,id,true,includeAmounts:false);
  await db.PreviewAgentOperationsAsync(a,Guid.Empty,()=>ExecuteShipmentFollowUp(db,a,input,Guid.NewGuid()));
  if(input.Action=="release_overage")return new("shipment",input.Operation,s.Id,s.Version,s.Number,NullSnapshot,Snapshot(new{s.OverageReason,lines=input.Overages!.Select(l=>new{id=l.LineId,name=l.Product,l.OrderNumber,l.Sku,l.Unit,l.Remaining,l.Quantity,l.Excess,supplement=l.OrderItemId is null})}));
  return new("shipment",input.Operation,s.Id,s.Version,s.Number,
   Snapshot(new{source=ShipmentPurposes.SourceLabel(s.SourceKind),purpose=ShipmentPurposes.Label(s.Purpose),s.Recipient,s.Phone,s.Address,s.ShippedDate}),
   Snapshot(new{action=input.Action=="release"?"批准销售先行发货":"关联已有发货到订单",input.Reason,orderNumber=order?.Number,input.OrderVersion,lines=s.Lines.Select(l=>new{shipmentLineId=l.Id,l.ProductCode,quantity=l.Effective,l.Unit,orderLineId=input.Lines.GetValueOrDefault(l.Id)}),effect=input.Action=="release"?"仅放行当前版本，实际发货时再登记。":"保留原单号、实际发货及收货快照；只关联一次履约。"}));
 }
 static Task<Guid> ExecuteShipmentFollowUp(IWorkspace db,Actor a,ShipmentFollowUp input,Guid key)=>input.Action=="release_overage"
  ?ShipmentService.ReleaseOverageWithinAsync(db,a,new(input.Id,input.Version,key,input.Overages??[]))
  :input.Action=="release"
  ?BusinessAgentCommands.ReleaseAdvanceShipment.Execute(db,a,new(input.Id,input.Version,input.Reason,key))
  :BusinessAgentCommands.LinkShipmentOrder.Execute(db,a,new(input.Id,input.Version,input.OrderId??throw new RuleViolation("请选择订单。"),input.OrderVersion,input.Lines,input.Reason,key));
 static async Task<(string Text,bool Prepared)> PrepareShipmentFollowUp(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,AgentConversation conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  var id=ReadReference(args.GetProperty("shipmentId"),"$.shipmentId");var action=ReadText(args.GetProperty("action"),"$.action");var order=ReadOptionalId(args.GetProperty("orderId"),"$.orderId");var lines=new Dictionary<Guid,Guid>();
  foreach(var row in args.GetProperty("lines").EnumerateArray())if(!lines.TryAdd(ReadReference(row.GetProperty("shipmentLineId"),"$.lines.shipmentLineId"),ReadReference(row.GetProperty("orderLineId"),"$.lines.orderLineId")))throw new RuleViolation("发货行不能重复。");
  if(action is not ("release" or "release_overage" or "link_order")||action!="link_order"&&(order is not null||lines.Count>0)||action=="link_order"&&order is null)throw new RuleViolation("请选择有效的放行或关联参数。");
  var input=new ShipmentFollowUp(id,ObservedVersion(guard,"shipment",id),action,action=="release_overage"?"":ReadText(args.GetProperty("reason"),"$.reason"),order,order is Guid oid?ObservedVersion(guard,"shipment_order",oid):0,lines);
  if(action=="release_overage"){var s=await ShipmentService.Load(db,executor,id);input=input with{Reason=s.OverageReason,Overages=await ShipmentService.ReviewOverageWithinAsync(db,executor,s)};}
  var payload=JsonSerializer.Serialize(input);var probe=new AgentProposal{PayloadJson=payload};foreach(var viewer in audience)await ReadShipmentFollowUp(db,viewer,probe);
  await AddModuleProposal(db,requester,executor,conversation.Id,running,"shipment",input.Operation,input,await ShipmentFollowUpPreview(db,executor,input));
  return("已准备发货后续操作，尚未执行；以提交后的执行回执为准。",true);
 }
 static async Task<Guid> ConfirmShipmentFollowUp(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var input=JsonSerializer.Deserialize<ShipmentFollowUp>(p.PayloadJson)!;var preview=await ShipmentFollowUpPreview(db,a,input);
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash)throw new RuleViolation("发货或订单已变化，请重新准备。","version_conflict");
  var id=await ExecuteShipmentFollowUp(db,a,input,p.Id);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Name);return id;
 }
}
