using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddKnowledgeAccessTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("knowledge.view")||!a.Has("knowledge.write"))return;
  tools.Add(new("prepare_knowledge_access","准备资料使用范围或客户发布版本的变更确认卡。documentId 使用 list_knowledge_documents 返回的真实标识。action=visibility 时选择 private（仅自己）、shared（内部共享）、customer（客户可用），versionId=null；选择客户可用不会自动发布。action=publish 时 versionId 为已查询且提取、索引完成的版本，visibility=null；该版本才可供授权客户使用，新版本上传不覆盖它。action=withdraw 时 visibility/versionId=null，撤回客户访问。发布、撤回需要 knowledge.publish；只有资料所有者可以维护。确认时重新校验权限和版本。适用范围（通用、待归类或批量型号）使用 prepare_knowledge_scope；本工具只改可见性和客户发布。",ToolSchema("""
  {"type":"object","additionalProperties":false,"properties":{"documentId":{"type":"string","format":"uuid","description":"资料文档 id：list_knowledge_documents 或 get_knowledge_document 返回；不是版本 id。"},"action":{"type":"string","enum":["visibility","publish","withdraw"]},"visibility":{"type":["string","null"],"enum":["private","shared","customer",null]},"versionId":{"type":["string","null"],"format":"uuid","description":"publish 使用 get_knowledge_document 返回的 versions[].id；不是版本序号或文档 id，其他 action 填 null。"}},"required":["documentId","action","visibility","versionId"]}
  """)));
 }
 static async Task<AgentMaintenancePreview> KnowledgeAccessPreview(IWorkspace db,Actor a,KnowledgeAccessChange input)
 {
  var p=await KnowledgeService.PreviewAccessWithinAsync(db,a,input);var d=p.Document;
  async Task<object> Values(string visibility,Guid? version){var v=version.HasValue?await db.KnowledgeVersionAsync(a.CompanyId,version.Value):null;return new{visibility,publishedVersion=v is null?"":$"V{v.Revision} · {v.Name}"};}
  return new("knowledge",input.Action,d.Id,d.Version,d.Title,JsonSerializer.SerializeToElement(await Values(d.Visibility,d.PublishedVersionId),ContextJson),JsonSerializer.SerializeToElement(await Values(p.Visibility,p.Published),ContextJson));
 }
 static async Task<(string Text,bool Prepared)> PrepareKnowledgeAccess(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn turn,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"documentId","action","visibility","versionId");var id=ReadReference(args.GetProperty("documentId"),"$.documentId");
  if(!guard.KnowledgeDocuments.Contains(id))throw new ToolArgumentsException("$.documentId",expected:"list_knowledge_documents 返回的资料 id",actual:"资料引用尚未查询");
  var action=ReadText(args.GetProperty("action"),"$.action");var visibilityNode=args.GetProperty("visibility");var visibility=visibilityNode.ValueKind==JsonValueKind.Null?(string?)null:ReadText(visibilityNode,"$.visibility");var version=ReadOptionalId(args.GetProperty("versionId"),"$.versionId");
  if(action=="visibility"?(visibility is null||version.HasValue):(visibility is not null||action=="withdraw"&&version.HasValue))throw new RuleViolation("资料操作参数不匹配。");
  var input=new KnowledgeAccessChange(id,ObservedVersion(guard,"knowledge",id),Guid.Empty,action,visibility??"",version);
  foreach(var viewer in audience){if(viewer.IsCustomer)throw new RuleViolation("资料维护确认仅限内部人员。");await KnowledgeService.Readable(db,viewer,id);}
  var preview=await KnowledgeAccessPreview(db,executor,input);await AddModuleProposal(db,requester,executor,conversation,turn,"knowledge",action,input,preview);return("资料访问变更已准备，尚未提交；尚未保存或发布。",true);
 }
 static async Task ReadKnowledgeAccess(IWorkspace db,Actor a,AgentProposal p)
 {if(a.IsCustomer)throw new RuleViolation("资料维护确认仅限内部人员。");await KnowledgeService.Readable(db,a,JsonSerializer.Deserialize<KnowledgeAccessChange>(p.PayloadJson)!.Id);}
 static async Task<Guid> ConfirmKnowledgeAccess(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<KnowledgeAccessChange>(p.PayloadJson)!;var preview=await KnowledgeAccessPreview(db,a,input);if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;
  var id=await BusinessAgentCommands.ChangeKnowledgeAccess.Execute(db,a,input with{Key=p.Id});if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Name);return id;
 }
}
