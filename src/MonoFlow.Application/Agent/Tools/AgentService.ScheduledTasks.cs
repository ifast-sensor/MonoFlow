using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record AgentScheduleAction(Guid Id,long Version,string Action);
public sealed record AgentScheduleActionPreview(AgentScheduleAction Action,string Name);
public sealed partial class AgentService
{
 internal const string ScheduleDraftSchema="""
 {"type":"object","additionalProperties":false,"properties":{
 "id":{"type":["string","null"],"format":"uuid","description":"新建填 null；修改使用查询返回的任务标识"},"version":{"type":"integer","description":"新建 0；修改用当前版本"},
 "name":{"type":"string","maxLength":80},"prompt":{"type":"string","maxLength":8000,"description":"每次执行的完整指令；不含整个聊天或推理"},
 "schedule":{"type":"object","additionalProperties":false,"properties":{"frequency":{"type":"string","enum":["once","daily","weekdays","weekly","monthly","interval"]},"timeZone":{"type":"string","description":"IANA 时区，默认 Asia/Shanghai；无特别要求省略该键"},"startDate":{"type":"string","format":"date"},"time":{"type":"string","description":"HH:mm:ss"},"weekdays":{"type":"array","items":{"type":"integer","minimum":0,"maximum":6},"description":"0 周日，1 周一至 6 周六；仅 frequency=weekly 需要"},"monthDay":{"type":"integer","minimum":1,"maximum":31,"description":"仅 frequency=monthly 需要"},"intervalMinutes":{"type":"integer","minimum":1,"maximum":525600,"description":"仅 frequency=interval 需要"}},"required":["frequency","startDate","time"]},
 "enabled":{"type":"boolean","description":"默认 true；若要暂停已有任务，请使用 prepare_automation_action，此处省略该键"},"confirmationMode":{"type":"string","enum":["manual","automatic"],"description":"默认 manual。仅明确授权自动保存时使用 automatic，与来源对话设置无关"},"notificationPolicy":{"type":"string","enum":["all","attention"],"description":"默认 all；只在用户指定只通知结果时填 attention"},"contextSnapshot":{"type":"string","maxLength":4000,"description":"必要的可重复上下文；可以为空"}},"required":["id","version","name","prompt","schedule"]}
 """;
 static bool IsScheduleTool(string name)=>name is "list_automation_tasks" or "prepare_automation_task" or "prepare_automation_action";
 static void AddScheduleTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Active||a.IsCustomer)return;
  tools.Add(new("list_automation_tasks","查询本人自动化任务或执行记录。先查真实标识和版本再修改；任务授权独立于聊天，每次独立运行。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"page":{"type":"integer","minimum":1},"taskId":{"type":["string","null"],"format":"uuid","description":"可选任务筛选；浏览本人任务或执行记录时省略或填 JSON null，不填空字符串。指定任务时使用已查询任务的 UUID。"},"runs":{"type":"boolean","description":"false 查询任务；true 查询执行记录。"}},"required":["page","runs"]}""")));
  tools.Add(new("prepare_automation_task","准备创建或修改自动化任务。用用户的一句话理解时间和事项；时间有歧义或不支持节假日调休时先澄清，不猜测。显示安排后通过 commit_proposal 确认；从聊天保存必要上下文，继续讨论某次结果不会自动改变未来任务。新建默认变更前确认。",ToolSchema(ScheduleDraftSchema)));
  tools.Add(new("prepare_automation_action","准备暂停、恢复、立即执行或删除本人自动化任务。删除保留历史；暂停仅影响后续执行。使用查询的真实 id/version，通过现有提案确认。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","format":"uuid"},"version":{"type":"integer"},"action":{"type":"string","enum":["pause","resume","run","delete"]}},"required":["id","version","action"]}""")));
 }
 internal static AgentScheduledTaskDraft ReadScheduleDraft(JsonElement args)
 {
  using var schema=JsonDocument.Parse(ScheduleDraftSchema);ValidateKnownInputs(schema.RootElement,args);
  var node=JsonNode.Parse(args.GetRawText())!.AsObject();if(node["id"] is null)node["id"]=Guid.NewGuid();
  return node.Deserialize<AgentScheduledTaskDraft>(Json)??throw new RuleViolation("任务参数无效。");
 }
 static async Task<(string Text,bool Prepared)> ExecuteScheduleTool(IWorkspace db,Actor a,AgentConversation c,AgentTurn turn,string tool,JsonElement args)
 {
  AgentScheduledTaskService.Require(a);if(c.Kind!="private"||TurnPolicyIs(turn,"executionOrigin","scheduled"))throw new RuleViolation("请在个人小易对话或自动化任务页面管理任务。");
  if(tool=="list_automation_tasks"){
   CheckOptional(args,["page","runs"],"taskId");var q=new ListQuery{Page=checked((int)ReadInteger(args.GetProperty("page"),"$.page"))};q.Validate();var id=OptionalReference(args,"taskId");
   object result=ReadBoolean(args.GetProperty("runs"),"$.runs")?await db.ScheduledRunsAsync(a,q,id,false):id.HasValue?(object?)await db.ScheduledTaskAsync(a,id.Value)??throw new RuleViolation("任务不存在。"):await db.ScheduledTasksAsync(a,q);
   return(JsonSerializer.Serialize(result,ContextJson),false);
  }
  object payload,preview;string operation;
  if(tool=="prepare_automation_task"){
   var d=ReadScheduleDraft(args);d.SourceConversationId=c.Id;d.OriginalInput=turn.Input;payload=d;preview=await AgentScheduledTaskService.PrepareWithinAsync(db,a,d);operation=d.Version==0?"create":"update";
  }else{CheckObject(args,"id","version","action");var action=new AgentScheduleAction(ReadReference(args.GetProperty("id"),"$.id"),ReadInteger(args.GetProperty("version"),"$.version"),ReadText(args.GetProperty("action"),"$.action"));payload=action;preview=await ScheduleActionPreview(db,a,action);operation="action";}
  var payloadJson=JsonSerializer.Serialize(payload);var previewJson=JsonSerializer.Serialize(preview);const string kind="automation";
  await db.AddAgentProposalAsync(a,new(){Id=Guid.NewGuid(),ConversationId=c.Id,TurnId=turn.Id,RequestedBy=a.Id,ExecutorUserId=a.Id,ContextRevision=turn.ContextRevision,AudienceStamp=turn.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payloadJson,PreviewJson=previewJson,Hash=operation=="create"?Hash(new{Kind=kind,Payload=payloadJson,Preview=previewJson}):Hash(new{Kind=kind,Operation=operation,Payload=payloadJson,Preview=previewJson})});
  return("自动化任务安排已准备，尚未保存。",true);
 }
 static async Task<AgentScheduleActionPreview> ScheduleActionPreview(IWorkspace db,Actor a,AgentScheduleAction action)
 {
  AgentScheduledTaskService.Require(a);var t=await db.ScheduledTaskAsync(a,action.Id)??throw new RuleViolation("任务不存在。");BusinessExecutor.Version(t.Version,action.Version);
  if(action.Action is not ("pause" or "resume" or "run" or "delete"))throw new RuleViolation("任务操作无效。");return new(action,t.Name);
 }
 static Task ReadScheduleProposal(IWorkspace db,Actor a,AgentProposal p)
 {
  AgentScheduledTaskService.Require(a);if(p.RequestedBy!=a.Id||p.ExecutorUserId!=a.Id)throw new RuleViolation("任务仅对创建人可见。");return Task.CompletedTask;
 }
 static async Task<Guid> ConfirmSchedule(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  await ReadScheduleProposal(db,a,p);object preview=p.Operation=="action"?await ScheduleActionPreview(db,a,JsonSerializer.Deserialize<AgentScheduleAction>(p.PayloadJson)!):await AgentScheduledTaskService.PrepareWithinAsync(db,a,JsonSerializer.Deserialize<AgentScheduledTaskDraft>(p.PayloadJson)!);
  var json=JsonSerializer.Serialize(preview);var hash=p.Operation=="create"?Hash(new{p.Kind,Payload=p.PayloadJson,Preview=json}):Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=json});
  if(hash!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  Guid id;string name;
  if(preview is AgentSchedulePreview schedule){id=await AgentScheduledTaskService.SaveWithinAsync(db,a,schedule.Draft);name=schedule.Draft.Name;}
  else{
   var action=(AgentScheduleActionPreview)preview;id=action.Action.Id;name=action.Name;
   if(action.Action.Action=="delete")await db.DeleteScheduledTaskAsync(a,id,action.Action.Version);
   else if(action.Action.Action=="run")await db.QueueScheduledRunAsync(a,id,p.Id);
   else{var t=(await db.ScheduledTaskAsync(a,id))!;var next=AgentScheduleCalculator.NextOccurrences(JsonSerializer.Deserialize<AgentSchedule>(t.ScheduleJson)!,DateTime.UtcNow).FirstOrDefault();if(action.Action.Action=="resume"&&next==default)throw new RuleViolation("执行时间已过去，请修改安排。");await db.SetScheduledTaskEnabledAsync(a,id,t.Version,action.Action.Action=="resume",next==default?null:next);}
  }
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,name);return id;
 }
}
