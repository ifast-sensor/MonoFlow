using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
// One read hub for document history: revisions, flow, handoffs, corrections, fulfillment exceptions,
// end blockers and the confirmation snapshot. Sections the caller may not read are reported, not leaked.
public sealed partial class AgentService
{
 internal static readonly string[] HistorySections=["revisions","flow","handoffs","corrections","exceptions","blockers","snapshot"];
 internal static async Task<(string Text,bool Prepared)> QueryDocumentHistory(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["kind","id","sections"],"blockerAction","page");
  var kind=ReadText(args.GetProperty("kind"),"$.kind");if(kind is not("quotation" or "order" or "contract" or "shipment"))throw new ToolArgumentsException("$.kind",expected:"quotation、order、contract 或 shipment");
  var id=ReadReference(args.GetProperty("id"),"$.id");
  var sectionsNode=args.GetProperty("sections");if(sectionsNode.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.sections","历史段落名数组，例如 [\"flow\",\"handoffs\"]",sectionsNode);
  var sections=new List<string>();var index=0;foreach(var item in sectionsNode.EnumerateArray()){var name=ReadText(item,$"$.sections[{index++}]");if(!HistorySections.Contains(name))throw new ToolArgumentsException($"$.sections[{index-1}]",expected:"revisions、flow、handoffs、corrections、exceptions、blockers 或 snapshot");sections.Add(name);}
  if(sections.Count is <1 or >7)throw new RuleViolation("请选择 1～7 个历史段落。");
  if(sections.Distinct().Count()!=sections.Count)throw new RuleViolation("历史段落不能重复。");
  var blockerAction=args.TryGetProperty("blockerAction",out var actionNode)&&actionNode.ValueKind!=JsonValueKind.Null?ReadText(actionNode,"$.blockerAction"):null;
  var page=args.TryGetProperty("page",out var pageNode)&&pageNode.ValueKind!=JsonValueKind.Null?ReadInteger(pageNode,"$.page"):1;if(page is <1 or >20)throw new ToolArgumentsException("$.page",expected:"1～20 的整数页码");
  var viewers=audience.Append(a).DistinctBy(v=>v.Id).ToArray();
  var reference=await DocumentRef(db,a,kind,id);
  foreach(var viewer in viewers.Where(v=>v.Id!=a.Id))await DocumentRef(db,viewer,kind,id);
  var amounts=false;var flowAmounts=kind!="shipment"&&ResourceAuthorization.For(kind,reference.Access).Can(a,kind+".amount.read")&&audience.All(v=>ResourceAuthorization.For(kind,reference.Access).Can(v,kind+".amount.read"));
  var result=new Dictionary<string,object?>();var pagination=new Dictionary<string,object>();
  T[] Slice<T>(string section,IEnumerable<T> rows,int pageSize=50)
  {
   var all=rows.ToArray();var offset=((int)page-1)*pageSize;
   pagination[section]=new{page,pageSize,total=all.Length,hasMore=offset+pageSize<all.Length};
   return all.Skip(offset).Take(pageSize).ToArray();
  }
  foreach(var section in sections)
  {
   try
   {
    switch(section)
    {
     case "revisions":
      if(kind=="quotation"){result["revisions"]=Slice(section,(await db.QuoteRevisionsAsync(a.CompanyId,id)).OrderByDescending(v=>v.Revision),20).Select(v=>new{v.Id,v.Revision,v.Status,v.Date,v.ValidUntil}).ToArray();}
      else if(kind=="contract"){result["revisions"]=Slice(section,(await db.ContractRevisionsAsync(a.CompanyId,id)).OrderByDescending(v=>v.Revision),20).Select(v=>new{v.Id,v.Revision,v.Status,v.SignedDate}).ToArray();}
      else result["revisions"]=new{unavailable="订单和发货没有修订版本；订单历史使用确认快照和流程记录。"};
      break;
     case "flow":
      {var view=await DocumentFlowService.ViewWithinAsync(db,a,new(kind,id));result["flow"]=new{currentStage=view.Definition.StageLabel(view.Definition.Stages.Single(s=>s.Key==view.Instance.Stage)),instanceVersion=view.Instance.Version,events=Slice(section,view.Events.OrderByDescending(e=>e.At)).Select(e=>new{e.From,e.To,e.Action,e.Label,Note=kind=="shipment"||flowAmounts?e.Note:"",e.Actor,e.At})};amounts|=flowAmounts;}
      break;
     case "handoffs":
      {foreach(var viewer in viewers)viewer.Require(kind+".amount.read",reference.Access);var info=await CollaborationService.InspectWithinAsync(db,a,audience,new BusinessTarget(kind,id));result["handoffs"]=Slice(section,info.History.OrderByDescending(h=>h.CreatedAt)).Select(h=>new{h.Name,h.Reason,h.CreatedAt});amounts=true;}
      break;
     case "corrections":
      if(kind!="shipment"){result["corrections"]=new{unavailable="只有发货单有冲正记录。"};break;}
      {result["corrections"]=Slice(section,(await db.ShipmentCorrectionsAsync(a.CompanyId,id)).OrderByDescending(c=>c.At).ThenBy(c=>c.Id)).Select(c=>new{c.Id,c.At,c.Actor,c.Reason,c.ShipmentItemId,c.Quantity});}
      break;
     case "exceptions":
      if(kind!="order"){result["exceptions"]=new{unavailable="只有订单有履约异常记录。"};break;}
      {foreach(var viewer in viewers)ResourceAuthorization.For("order",reference.Access).Require(viewer,"order.amount.read");result["exceptions"]=Slice(section,(await db.FulfillmentRecordsAsync(a.CompanyId,id)).OrderByDescending(r=>r.CreatedAt).ThenBy(r=>r.Id)).Select(r=>new{r.Kind,r.Reason,r.Details,r.Actor,r.CreatedAt});amounts=true;}
      break;
     case "blockers":
      if(kind!="order"){result["blockers"]=new{unavailable="只有订单有结束阻断预检。"};break;}
      if(blockerAction is not("cancel" or "close")){result["blockers"]=new{unavailable="请提供 blockerAction（cancel 或 close）。"};break;}
      {var o=await SalesService.Load(db,a,id,true);foreach(var viewer in viewers){ResourceAuthorization.For("order",o.Access).Require(viewer,"order.amount.read");ResourceAuthorization.For("order",o.Access).Require(viewer,"order."+blockerAction);}result["blockers"]=(await db.OrderEndChecksAsync(a.CompanyId,id)).Blockers(o,blockerAction);amounts=true;}
      break;
     default:
      if(kind!="order"){result["snapshot"]=new{unavailable="只有订单有确认快照。"};break;}
      {foreach(var viewer in viewers)ResourceAuthorization.For("order",reference.Access).Require(viewer,"order.amount.read");var snapshot=await db.OrderSnapshotAsync(a.CompanyId,id);result["snapshot"]=snapshot is null?new{available=false}:new{available=true,data=snapshot};amounts=true;}
      break;
    }
   }
   catch(RuleViolation ex){result[section]=new{unavailable=ex.Message};}
  }
  Remember(guard,kind,id,reference.Number,amounts);

  return(JsonSerializer.Serialize(new{kind,sections,page,items=result,pagination,scope="只读历史；没有权限的段落以 unavailable 说明，阻断项只是预检"},ContextJson),false);
 }
}