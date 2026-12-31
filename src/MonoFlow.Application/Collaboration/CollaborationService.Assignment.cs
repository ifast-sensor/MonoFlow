using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record TaskCandidate(PersonOption Person,bool Eligible,bool RequiresMembership,string Reason);
public sealed record CollaborationTaskAssignment(BusinessTarget Target,long Version,Guid Key,string TaskType,
 Guid AssigneeId,string Title,DateOnly? DueDate,bool AddMember=false,string Reason="",string Note="");

public sealed partial class CollaborationService
{
 internal static bool TaskStateAllows(string kind,string status,string taskType) => taskType switch {
  "business"=>kind is "quotation" or "order" or "contract" && status is not ("closed" or "cancelled" or "void" or "archived"),
  "delivery"=>kind=="order" && status=="confirmed", _=>false
 };
 public static bool CanAssignTask(CollaborationInfo info,string taskType) =>
  TaskStateAllows(info.Document.Target.Kind,info.Document.Status,taskType)
  && info.Actor.Can(info.Document.Target.Kind+".view",info.Document.Access)
  && info.Actor.Can(taskType=="delivery"?"deliverywork.assign":"workitem.assign",info.Document.Access)
  && (taskType=="delivery" || info.Actor.Can(info.Document.Target.Kind+".amount.read",info.Document.Access));
 public static bool CanViewBusinessTasks(CollaborationInfo info) =>
  info.Actor.Can(info.Document.Target.Kind+".view",info.Document.Access)
  && info.Actor.Can(info.Document.Target.Kind+".amount.read",info.Document.Access);
 static void RequireTaskState(CollaborationDocument d,string taskType)
 {
  if(!TaskStateAllows(d.Target.Kind,d.Status,taskType))throw new RuleViolation("当前单据状态不能分配此类任务。","state_conflict");
 }
 internal static bool CanReceiveTask(Actor receiver,ResourceAccess access,string kind,string taskType) =>
  !receiver.IsCustomer && receiver.Can(kind+".view",access) && (taskType=="delivery"
   ? access.DeliveryUsers?.Contains(receiver.Id)==true && receiver.Can("deliverywork.complete",access)
   : receiver.Can(kind+".amount.read",access) && receiver.Can("workitem.complete",access));

 static void RequireAssignment(Actor a,CollaborationDocument d,string taskType)
 {
  if(taskType is not ("business" or "delivery") || taskType=="delivery" && d.Target.Kind!="order")
   throw new RuleViolation("任务类型无效。");
  if(taskType=="business")a.Require(d.Target.Kind+".amount.read",d.Access);
  a.Require(taskType=="delivery"?"deliverywork.assign":"workitem.assign",d.Access);
 }
 static ResourceAccess WithMember(ResourceAccess access,Guid id,string taskType) => taskType=="delivery"
  ? access with { DeliveryUsers=(access.DeliveryUsers??new HashSet<Guid>()).Append(id).ToHashSet() }
  : access with { BusinessUsers=(access.BusinessUsers??new HashSet<Guid>()).Append(id).ToHashSet() };

 internal static TaskCandidate Candidate(Actor assigner,CollaborationDocument d,PersonOption person,Actor receiver,string taskType)
 {
  if(!person.Active || receiver.CompanyId!=assigner.CompanyId || receiver.IsCustomer || !receiver.Active)
   return new(person,false,false,"账号不可用");
  if(CanReceiveTask(receiver,d.Access,d.Target.Kind,taskType))return new(person,true,false,"可直接分配");
  if(!CanReceiveTask(receiver,WithMember(d.Access,receiver.Id,taskType),d.Target.Kind,taskType))
   return new(person,false,false,"缺少任务所需的角色权限");
  if(!assigner.Can("document.share",d.Access))return new(person,false,true,"需由有协作管理权限的人员加入成员");
  var count=taskType=="delivery"?d.Access.DeliveryUsers?.Count:d.Access.BusinessUsers?.Count;
  return count>=50?new(person,false,true,"协作成员已达上限"):new(person,true,true,taskType=="delivery"?"需同时加入交付经办人":"需同时加入单据协作");
 }

 public Task<PageResult<TaskCandidate>> TaskCandidatesAsync(BusinessTarget target,string taskType,ListQuery query)=>
  run.Query((db,a)=>TaskCandidatesWithinAsync(db,a,[a],target,taskType,query));

 internal static async Task<PageResult<TaskCandidate>> TaskCandidatesWithinAsync(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,BusinessTarget target,string taskType,ListQuery query)
 {
  var d=await Load(db,a,target);RequireAssignment(a,d,taskType);RequireTaskState(d,taskType);
  var authorization=ResourceAuthorization.For(target.Kind,d.Access);authorization.RequireAll(audience);if(taskType=="business")authorization.RequireAll(audience,target.Kind+".amount.read");
  query.Validate();PageResult<PersonOption> page;
  if(query.Search.Length==0)
  {
   var ids=taskType=="delivery"?(d.Access.DeliveryUsers??new HashSet<Guid>()).ToArray()
    :(d.Access.BusinessUsers??new HashSet<Guid>()).Append(d.Access.OwnerId).Distinct().ToArray();
   var saved=(await db.PeopleAsync(a.CompanyId,ids)).OrderBy(p=>p.Name).ThenBy(p=>p.Id).ToArray();
   page=new(saved.Skip((query.Page-1)*query.PageSize).Take(query.PageSize).ToArray(),saved.Length,query.Page,query.PageSize);
  }
  else page=await db.PeoplePageAsync(a.CompanyId,query);
  var items=new List<TaskCandidate>();
  foreach(var person in page.Items)
  {
   if(!person.Active){items.Add(new(person,false,false,"账号不可用"));continue;}
   try{items.Add(Candidate(a,d,person,await db.ActorAsync(person.Id),taskType));}
   catch(RuleViolation){items.Add(new(person,false,false,"账号不可用"));}
  }
  return new(items,page.Total,page.Page,page.PageSize);
 }

 internal static async Task ValidateAssignmentWithinAsync(IWorkspace db,Actor a,CollaborationTaskAssignment cmd)
 {
  var d=await Load(db,a,cmd.Target);RequireAssignment(a,d,cmd.TaskType);BusinessExecutor.Version(d.Version,cmd.Version);
  RequireTaskState(d,cmd.TaskType);
  Rules.Required(cmd.Title,"任务内容",cmd.TaskType=="delivery"?160:100);Rules.Length(cmd.Note,2000);
  var person=(await db.PeopleAsync(a.CompanyId,[cmd.AssigneeId])).SingleOrDefault()??throw new RuleViolation("请选择本公司启用的执行人。");
  var candidate=Candidate(a,d,person,await db.ActorAsync(cmd.AssigneeId),cmd.TaskType);
  if(!candidate.Eligible)throw new RuleViolation(candidate.Reason);
  if(candidate.RequiresMembership&&!cmd.AddMember)throw new RuleViolation(candidate.Reason+"，请明确确认后再分配。");
  if(cmd.AddMember){a.Require("document.share",d.Access);Rules.Required(cmd.Reason,"变更说明",500);}
 }

 public Task<Guid> AssignTaskAsync(CollaborationTaskAssignment cmd)=>run.Write((db,a)=>AssignTaskWithinAsync(db,a,cmd));

 // One outer idempotency key and one transaction cover membership and task creation.
 // Existing services remain authoritative for sharing, delivery scope and task persistence.
 internal static async Task<Guid> AssignTaskWithinAsync(IWorkspace db,Actor a,CollaborationTaskAssignment cmd)
 {
  RequireAssignment(a,await Load(db,a,cmd.Target),cmd.TaskType);
  return await BusinessExecutor.Once(db,a,"collaboration.assign-task",cmd.Key,cmd,async()=>{
   await ValidateAssignmentWithinAsync(db,a,cmd);
   var d=await Load(db,a,cmd.Target);
   if(cmd.AddMember)
   {
    if(cmd.TaskType=="delivery" && d.Access.DeliveryUsers?.Contains(cmd.AssigneeId)!=true)
     await ShipmentService.AssignWithinAsync(db,a,new(cmd.Target.Id,d.Version,Guid.NewGuid(),(d.Access.DeliveryUsers??new HashSet<Guid>()).Append(cmd.AssigneeId).ToArray(),cmd.Reason));
    else if(cmd.TaskType=="business" && d.Access.OwnerId!=cmd.AssigneeId && d.Access.BusinessUsers?.Contains(cmd.AssigneeId)!=true)
     await ShareWithinAsync(db,a,new(cmd.Target,d.Version,Guid.NewGuid(),d.Access.OwnerId,(d.Access.BusinessUsers??new HashSet<Guid>()).Append(cmd.AssigneeId).ToArray(),cmd.Reason));
    d=await Load(db,a,cmd.Target);
   }
   return cmd.TaskType=="delivery"
    ? await DeliveryWorkService.SaveWithinAsync(db,a,new(){OrderId=cmd.Target.Id,AssigneeId=cmd.AssigneeId,Title=cmd.Title,Note=cmd.Note,DueDate=cmd.DueDate},Guid.NewGuid())
    : await CreateWithinAsync(db,a,new(cmd.Target,d.Version,Guid.NewGuid(),cmd.AssigneeId,cmd.Title,cmd.DueDate));
  });
 }
}
