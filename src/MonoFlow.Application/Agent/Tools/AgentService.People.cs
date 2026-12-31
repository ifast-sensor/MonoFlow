using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // Internal account lookup. Collaboration, work items and delivery assignment all need a real user id, and
 // the model cannot derive one from a name, so this is the single authorized source for that identity.
 internal static async Task<(string Text,bool Prepared)> QueryPeople(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  if(a.IsCustomer||!a.Active||audience.Any(v=>v.IsCustomer||!v.Active||v.CompanyId!=a.CompanyId))throw new RuleViolation("没有查询内部人员的权限。");
  CheckOptional(args,["search"],"page","kind","documentId","taskType");
  var search=ReadText(args.GetProperty("search"),"$.search").Trim();
  if(search.Length is <1 or >100)throw new ToolArgumentsException("$.search",expected:"1～100 字的同事姓名或登录名；从本次请求或相关已读资料取实际线索，仍无线索才询问，不能用空字符串查询全部",actual:search);
  var page=1;
  if(args.TryGetProperty("page",out var pageValue)){var requested=ReadInteger(pageValue,"$.page");if(requested is <1 or >100)throw new ToolArgumentsException("$.page",expected:"1～100 的整数页码");page=(int)requested;}
  var query=new ListQuery{Search=search,Page=page,PageSize=20};query.Validate();
  if(args.TryGetProperty("kind",out _)||args.TryGetProperty("documentId",out _)||args.TryGetProperty("taskType",out _))
  {
   if(OptionalText(args,"kind") is not string kind||OptionalText(args,"documentId") is not string idText||!Guid.TryParse(idText,out var id)||OptionalText(args,"taskType") is not string taskType)
    throw new ToolArgumentsException("$.kind",expected:"kind、documentId、taskType 必须同时提供");
   var candidates=await CollaborationService.TaskCandidatesWithinAsync(db,a,audience,new(kind,id),taskType,query);
   foreach(var candidate in candidates.Items)guard.People.Add(candidate.Person.Id);
   return(JsonSerializer.Serialize(new{total=candidates.Total,page=candidates.Page,pageSize=candidates.PageSize,hasMore=(long)candidates.Page*candidates.PageSize<candidates.Total,items=candidates.Items.Select(c=>new{c.Person.Id,c.Person.Name,c.Person.Login,c.Eligible,c.RequiresMembership,c.Reason}),scope="任务候选人预检；需加入成员时必须明确确认 addMember 和 reason，不会授予角色权限"},ContextJson),false);
  }
  var result=await db.PeoplePageAsync(a.CompanyId,query);
  var items=result.Items.Where(p=>p.Active).ToArray();
  foreach(var person in items)guard.People.Add(person.Id);
  return(JsonSerializer.Serialize(new{total=result.Total,page=result.Page,pageSize=result.PageSize,hasMore=(long)result.Page*result.PageSize<result.Total,items=items.Select(p=>new{p.Id,p.Name,p.Login}),scope="本公司启用账号；可用于选择负责人、协作人或经办人，不代表已获得任何单据权限"},ContextJson),false);
 }
}