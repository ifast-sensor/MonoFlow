using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record BusinessTarget(string Kind,Guid Id)
{
 public string Table=>Kind switch{"quotation"=>"quotations","order"=>"orders","contract"=>"contracts",_=>throw new RuleViolation("不支持此单据的协作。")};
 public string Url=>$"/{Table}/{Id}";
 public void Validate(){_=Table;if(Id==Guid.Empty)throw new RuleViolation("请选择已保存的单据。");}
}
public sealed record CollaborationDocument(BusinessTarget Target,string Number,long Version,string Status,ResourceAccess Access);
public sealed class HandoffInfo{public string Name{get;set;}="";public string Reason{get;set;}="";public DateTimeOffset CreatedAt{get;set;}}
public sealed record CollaborationInfo(CollaborationDocument Document,IReadOnlyList<PersonOption> People,Actor Actor,IReadOnlyList<HandoffInfo> History);
public sealed record DocumentSharing(BusinessTarget Target,long Version,Guid Key,Guid OwnerId,Guid[] Members,string Reason);
public sealed record WorkItemCreate(BusinessTarget Target,long DocumentVersion,Guid Key,Guid AssigneeId,string Title,DateOnly? DueDate);
public sealed record WorkItemAction(Guid Id,long Version,Guid Key,string Action,string Result);
public sealed class WorkItem
{
 public Guid Id{get;set;}public string Kind{get;set;}="";public Guid DocumentId{get;set;}public string Number{get;set;}="";
 public Guid AssigneeId{get;set;}public string AssigneeName{get;set;}="";public string Title{get;set;}="";public DateOnly? DueDate{get;set;}
 public string Status{get;set;}="";public string Result{get;set;}="";public long Version{get;set;}public DateTimeOffset? EndedAt{get;set;}
 public BusinessTarget Target=>new(Kind,DocumentId);
}
public partial interface IWorkspace
{
 Task<CollaborationDocument?> CollaborationDocumentAsync(Guid company,BusinessTarget target);
 Task<IReadOnlyList<HandoffInfo>> HandoffsAsync(Guid company,BusinessTarget target);
 Task ShareDocumentAsync(Actor actor,CollaborationDocument previous,DocumentSharing command);
 Task<PageResult<WorkItem>> WorkItemPageAsync(Actor actor,ListQuery query,BusinessTarget? target,bool mine,string status);
 Task<WorkItem?> WorkItemAsync(Guid company,Guid id);
 Task<Guid> CreateWorkItemAsync(Actor actor,WorkItemCreate command);
 Task EndWorkItemAsync(Actor actor,WorkItem item,WorkItemAction command);
}
public sealed partial class CollaborationService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 static async Task<CollaborationDocument> Load(IWorkspace db,Actor a,BusinessTarget target,bool money=false)
 {
  target.Validate();var d=await db.CollaborationDocumentAsync(a.CompanyId,target)??throw new RuleViolation("单据不存在或不可访问。");
  var authorization=ResourceAuthorization.For(target.Kind,d.Access);authorization.Require(a);if(money)authorization.Require(a,target.Kind+".amount.read");return d;
 }
 public Task<CollaborationInfo> GetAsync(BusinessTarget target)=>run.Query((db,a)=>InspectWithinAsync(db,a,[a],target));
 // Group chats only expose what every member may read, so the audience is checked once here.
 internal static async Task<CollaborationInfo> InspectWithinAsync(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,BusinessTarget target)
 {
  var d=await Load(db,a,target);var authorization=ResourceAuthorization.For(target.Kind,d.Access);authorization.RequireAll(audience);
  var money=authorization.CanAll(audience,target.Kind+".amount.read");
  return new CollaborationInfo(d,await db.PeopleAsync(a.CompanyId,(d.Access.BusinessUsers??new HashSet<Guid>()).Append(d.Access.OwnerId).Distinct().ToArray()),a,money?await db.HandoffsAsync(a.CompanyId,target):[]);
 }
 public Task<PageResult<PersonOption>> CandidatesAsync(BusinessTarget target,ListQuery query)=>run.Query(async(db,a)=>{var d=await Load(db,a,target);if(!a.Can("document.share",d.Access)&&!a.Can("workitem.assign",d.Access))throw new RuleViolation("没有选择协作人员的权限。");query.Validate();return await db.PeoplePageAsync(a.CompanyId,query);});
 public Task<Guid> ShareAsync(DocumentSharing cmd)=>run.Write((db,a)=>ShareWithinAsync(db,a,cmd));
 // Shared transaction boundary for the page and confirmed agent proposals.
 internal static async Task<Guid> ShareWithinAsync(IWorkspace db,Actor a,DocumentSharing cmd)
 {
  var d=await Load(db,a,cmd.Target);a.Require("document.share",d.Access);if(cmd.OwnerId!=d.Access.OwnerId)a.Require(cmd.Target.Kind+".write",d.Access);
  return await BusinessExecutor.Once(db,a,cmd.Target.Kind+".share",cmd.Key,cmd,async()=>{
   BusinessExecutor.Version(d.Version,cmd.Version);var reason=Rules.Required(cmd.Reason,"变更说明",500);
   if(cmd.OwnerId==Guid.Empty||cmd.Members.Length>50||cmd.Members.Distinct().Count()!=cmd.Members.Length||cmd.Members.Contains(cmd.OwnerId))throw new RuleViolation("负责人和协作人不能重复，协作人最多 50 人。");
   var ids=cmd.Members.Append(cmd.OwnerId).ToArray();var people=await db.PeopleAsync(a.CompanyId,ids);
   if(people.Count!=ids.Length||people.Any(p=>!p.Active))throw new RuleViolation("请选择本公司启用的账号。");
   await db.ShareDocumentAsync(a,d,cmd with{Reason=reason});return cmd.Target.Id;
  });
 }
 public Task<PageResult<WorkItem>> TasksAsync(ListQuery query,BusinessTarget? target=null,bool mine=true,string status="open")=>run.Query((db,a)=>TasksWithinAsync(db,a,[a],query,target,mine,status));
 internal static async Task<PageResult<WorkItem>> TasksWithinAsync(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,ListQuery query,BusinessTarget? target,bool mine,string status)
 {
  query.Validate();if(status is not ("all" or "open" or "completed" or "cancelled"))throw new RuleViolation("待办状态无效。");
  if(target is not null){var d=await Load(db,a,target,true);ResourceAuthorization.For(target.Kind,d.Access).RequireAll(audience,target.Kind+".amount.read");}
  return await db.WorkItemPageAsync(a,query,target,mine,status);
 }
 public Task<Guid> CreateAsync(WorkItemCreate cmd)=>run.Write((db,a)=>CreateWithinAsync(db,a,cmd));
 internal static async Task<Guid> CreateWithinAsync(IWorkspace db,Actor a,WorkItemCreate cmd)
 {
  var d=await Load(db,a,cmd.Target,true);a.Require("workitem.assign",d.Access);
  return await BusinessExecutor.Once(db,a,"workitem.create",cmd.Key,cmd,async()=>{
   BusinessExecutor.Version(d.Version,cmd.DocumentVersion);
   if(d.Status is "closed" or "cancelled" or "void" or "archived")throw new RuleViolation("已结束的单据不能新增待办。");
   var title=Rules.Required(cmd.Title,"待办内容",100);var people=await db.PeopleAsync(a.CompanyId,[cmd.AssigneeId]);
   if(people.Count!=1||!people[0].Active)throw new RuleViolation("请选择本公司启用的执行人。");
   var receiver=await db.ActorAsync(cmd.AssigneeId);
   if(!CanReceiveTask(receiver,d.Access,cmd.Target.Kind,"business"))throw new RuleViolation("执行人需有本单据的查看、金额和待办处理权限；请先显式分享并核对角色，或更换执行人。");
   return await db.CreateWorkItemAsync(a,cmd with{Title=title});
  });
 }
 public Task<Guid> ActAsync(WorkItemAction cmd)=>run.Write((db,a)=>ActWithinAsync(db,a,cmd));
 internal static async Task<Guid> ActWithinAsync(IWorkspace db,Actor a,WorkItemAction cmd)
 {
  var item=await db.WorkItemAsync(a.CompanyId,cmd.Id)??throw new RuleViolation("待办不存在或不可访问。");var d=await Load(db,a,item.Target,true);
  if(cmd.Action=="complete"){a.Require("workitem.complete",d.Access);if(item.AssigneeId!=a.Id)throw new RuleViolation("仅执行人可以登记待办完成。");}
  else if(cmd.Action=="cancel")a.Require("workitem.assign",d.Access);else throw new RuleViolation("未知待办操作。");
  return await BusinessExecutor.Once(db,a,"workitem."+cmd.Action,cmd.Key,cmd,async()=>{
   BusinessExecutor.Version(item.Version,cmd.Version);BusinessExecutor.State(item.Status,"open");var result=Rules.Required(cmd.Result,cmd.Action=="complete"?"处理结果":"取消原因",1000);
   await db.EndWorkItemAsync(a,item,cmd with{Result=result});return item.Id;
  });
 }
}
