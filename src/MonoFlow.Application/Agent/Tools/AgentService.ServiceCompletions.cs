using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 sealed record ServiceWorkInput(Guid OrderId,long Version,Guid Key,Guid LineId,decimal Quantity,DateOnly Date,string Note,Guid? CompletionId=null);
 static void AddServiceCompletionTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("order.view"))return;
  tools.Add(new("get_service_completions","读取订单服务完成记录、完成数量、说明及撤销状态；orderId 来自订单查询。只读，不代表客户已验收或已付款。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"orderId":{"type":"string","format":"uuid","description":"get_order 返回的订单 id，不是明细行 id。"}},"required":["orderId"]}""")));
  if(!a.Has("order.service.complete"))return;
  tools.Add(new("prepare_service_completion","准备登记已确认订单的一次服务完成。orderId 来自 get_order，lineId 来自其中的 service 明细，数量是本次实际完成量，不超过 remainingQuantity；人天/小时支持两位小数。date 是实际完成日期，note 记录完成内容和依据。不会发货、不登记收款。通过 commit_proposal 按会话确认方式执行。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"orderId":{"type":"string","format":"uuid","description":"get_order 返回的订单 id，不是明细行 id。"},"lineId":{"type":"string","format":"uuid","description":"get_order 的 service 明细 lines[].id，不是产品或 SKU id。"},"quantity":{"type":"number","minimum":0.01},"date":{"type":"string","format":"date"},"note":{"type":"string","minLength":1,"maxLength":1000}},"required":["orderId","lineId","quantity","date","note"]}""")));
  tools.Add(new("prepare_service_reversal","准备撤销一条误登记的服务完成记录，恢复对应未完成量，保留原记录和原因。completionId 来自 get_service_completions，已撤销记录不能再次撤销；订单须处于已确认状态。通过 commit_proposal 按会话确认方式执行。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"orderId":{"type":"string","format":"uuid","description":"get_order 返回的订单 id，不是明细行 id。"},"completionId":{"type":"string","format":"uuid","description":"get_service_completions 返回的完成记录 id，不是订单明细行 id。"},"reason":{"type":"string","minLength":1,"maxLength":1000}},"required":["orderId","completionId","reason"]}""")));
 }
 static async Task<(string Text,bool Prepared)> ServiceWorkTool(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn turn,string tool,JsonElement args,AgentGuard guard)
 {
  var read=tool=="get_service_completions";var reverse=tool=="prepare_service_reversal";
  CheckObject(args,read?["orderId"]:reverse?["orderId","completionId","reason"]:["orderId","lineId","quantity","date","note"]);
  var id=ReadReference(args.GetProperty("orderId"),"$.orderId");var o=await SalesService.Load(db,executor,id,true,includeAmounts:false);
  ResourceAuthorization.For("order",o.Access).RequireAll(audience);
  if(read)return(JsonSerializer.Serialize(new{orderId=id,version=o.Version,records=await db.ServiceCompletionsAsync(executor.CompanyId,id)},ContextJson),false);
  if(!guard.Documents.Any(d=>d.Kind=="order"&&d.Id==id))throw new RuleViolation("请先读取来源订单。");
  var input=new ServiceWorkInput(id,o.Version,Guid.NewGuid(),reverse?Guid.Empty:ReadReference(args.GetProperty("lineId"),"$.lineId"),reverse?0:ReadNumber(args.GetProperty("quantity"),"$.quantity"),reverse?BusinessDate.Today:ReadDate(args.GetProperty("date"),"$.date"),ReadText(args.GetProperty(reverse?"reason":"note"),reverse?"$.reason":"$.note"),reverse?ReadReference(args.GetProperty("completionId"),"$.completionId"):null);
  var operation=reverse?"service_reverse":"service_complete";var preview=await ServiceWorkPreview(db,executor,input);var payload=JsonSerializer.Serialize(input);var json=JsonSerializer.Serialize(preview);const string kind="order";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=turn.ContextRevision,AudienceStamp=turn.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=json,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=json})});
  return("服务完成操作已准备，尚未保存。",true);
 }
 static Task<Guid> SaveServiceWork(IWorkspace db,Actor actor,ServiceWorkInput input)=>input.CompletionId is Guid completion?BusinessAgentCommands.ReverseServiceCompletion.Execute(db,actor,new(input.OrderId,input.Version,input.Key,completion,input.Note)):BusinessAgentCommands.ConfirmServiceCompletion.Execute(db,actor,new(input.OrderId,input.Version,input.Key,input.LineId,input.Quantity,input.Date,input.Note));
 static async Task<AgentMaintenancePreview> ServiceWorkPreview(IWorkspace db,Actor actor,ServiceWorkInput input)
 {
  var o=await SalesService.Load(db,actor,input.OrderId,true,includeAmounts:false);ResourceAuthorization.For("order",o.Access).Require(actor,"order.service.complete");
  async Task<JsonElement> Snapshot(bool proposed){var d=await SalesService.Load(db,actor,input.OrderId,true,includeAmounts:false);return JsonSerializer.SerializeToElement(new{d.Number,d.Version,lines=d.Lines.Where(l=>l.Kind==ProductKinds.Service).Select(l=>new{l.Id,l.ProductName,l.Unit,l.Quantity,l.ServiceCompletedQuantity,l.RemainingQuantity}),completion=proposed?new{input.Quantity,input.Date,input.Note,input.CompletionId}:null},ContextJson);}
  var before=await Snapshot(false);var after=await db.PreviewAgentOperationsAsync(actor,Guid.Empty,async()=>{await SaveServiceWork(db,actor,input);return await Snapshot(true);});return new("order",input.CompletionId is null?"service_complete":"service_reverse",o.Id,o.Version,o.Number,before,after);
 }
 static async Task ReadServiceWork(IWorkspace db,Actor actor,AgentProposal p)=>await SalesService.Load(db,actor,JsonSerializer.Deserialize<ServiceWorkInput>(p.PayloadJson)!.OrderId,true,includeAmounts:false);
 static async Task<Guid> ConfirmServiceWork(IWorkspace db,Actor actor,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<ServiceWorkInput>(p.PayloadJson)!;var preview=await ServiceWorkPreview(db,actor,input);var json=JsonSerializer.Serialize(preview);
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=json})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(actor,p.Id,"superseded");return Guid.Empty;}
  var id=await SaveServiceWork(db,actor,input);if(record)await db.ChangeAgentProposalAsync(actor,p.Id,"confirmed",id,preview.Name);return id;
 }
}
