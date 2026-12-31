using System.Reflection;
using System.Text.Json;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class CollaborationAssignmentTests
{
 [Theory][InlineData("business")][InlineData("delivery")]
 public async Task Missing_membership_requires_explicit_consent_and_one_assignment_is_idempotent(string type)
 {
  var f=new Fixture(type);var command=f.Command();
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.AssignTaskWithinAsync(f.Db,f.Actor,command));
  Assert.Contains("明确确认",error.Message);Assert.Empty(f.Writes);
  var id=await CollaborationService.AssignTaskWithinAsync(f.Db,f.Actor,command with{AddMember=true,Reason="负责本次任务"});
  Assert.Equal(new[]{"members","task"},f.Writes);
  var replay=await CollaborationService.AssignTaskWithinAsync(f.Db,f.Actor,command with{AddMember=true,Reason="负责本次任务"});
  Assert.Equal(id,replay);Assert.Equal(2,f.Writes.Count);
 }

 [Theory][InlineData("business")][InlineData("delivery")]
 public async Task Missing_role_permission_cannot_be_fixed_by_joining(string type)
 {
  var f=new Fixture(type);f.Receiver=f.Receiver with{Grants=[new("order.view",DataScope.All)]};
  await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.AssignTaskWithinAsync(f.Db,f.Actor,f.Command() with{AddMember=true,Reason="加入协作"}));
  Assert.Empty(f.Writes);
 }

 [Theory][InlineData("business")][InlineData("delivery")]
 public async Task Stale_document_and_missing_share_permission_do_not_write_membership(string type)
 {
  var f=new Fixture(type);var command=f.Command() with{AddMember=true,Reason="加入协作"};
  var stale=await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.AssignTaskWithinAsync(f.Db,f.Actor,command with{Version=0}));
  Assert.Equal("version_conflict",stale.Code);Assert.Empty(f.Writes);
  var noShare=f.Actor with{Grants=f.Actor.Grants.Where(g=>g.Permission!="document.share").ToArray()};
  await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.AssignTaskWithinAsync(f.Db,noShare,command));Assert.Empty(f.Writes);
 }

 [Fact] public async Task Warehouse_assignment_needs_no_amount_access_and_never_adds_business_membership()
 {
  var f=new Fixture("delivery");Assert.False(f.Actor.Has("order.amount.read"));Assert.False(f.Receiver.Has("order.amount.read"));
  await CollaborationService.AssignTaskWithinAsync(f.Db,f.Actor,f.Command() with{AddMember=true,Reason="备货"});
  Assert.Contains(f.Receiver.Id,f.Document.Access.DeliveryUsers!);
  Assert.DoesNotContain(f.Receiver.Id,f.Document.Access.BusinessUsers!);
 }

 [Fact] public async Task Candidate_lookup_defaults_to_saved_members_and_denies_audience_before_directory_read()
 {
  var f=new Fixture("business");f.AddMember();
  var page=await CollaborationService.TaskCandidatesWithinAsync(f.Db,f.Actor,[f.Actor],f.Document.Target,"business",new());
  Assert.Contains(page.Items,p=>p.Person.Id==f.Receiver.Id&&p.Eligible&&!p.RequiresMembership);
  Assert.Equal(0,f.DirectoryReads);
  var viewer=f.Actor with{Id=Guid.NewGuid(),Grants=[new("order.view",DataScope.All)]};
  await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.TaskCandidatesWithinAsync(f.Db,f.Actor,[f.Actor,viewer],f.Document.Target,"business",new(){Search="同事"}));
  Assert.Equal(0,f.DirectoryReads);
 }

 [Theory][InlineData("inactive")][InlineData("customer")][InlineData("other-company")]
 public async Task Unavailable_receivers_are_rejected_before_any_writes(string state)
 {
  var f=new Fixture("business");
  f.Receiver=state switch{"inactive"=>f.Receiver with{Active=false},"customer"=>f.Receiver with{CustomerId=Guid.NewGuid()},_=>f.Receiver with{CompanyId=Guid.NewGuid()}};
  await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.AssignTaskWithinAsync(f.Db,f.Actor,f.Command() with{AddMember=true,Reason="加入"}));Assert.Empty(f.Writes);
 }

 [Fact] public async Task A_disabled_saved_member_does_not_break_the_candidate_list()
 {
  var f=new Fixture("business");f.AddMember();f.Receiver=f.Receiver with{Active=false};
  var page=await CollaborationService.TaskCandidatesWithinAsync(f.Db,f.Actor,[f.Actor],f.Document.Target,"business",new());
  Assert.Contains(page.Items,c=>c.Person.Id==f.Receiver.Id&&!c.Eligible&&c.Reason=="账号不可用");
 }

 [Fact] public async Task Agent_people_search_uses_the_shared_eligibility_and_records_real_ids()
 {
  var f=new Fixture("delivery");var guard=new AgentGuard();guard.Documents.Add(new("order",f.Document.Target.Id,"SO-1",false));
  var task=BusinessAgentReads.People.Read(f.Db,f.Actor,[f.Actor],JsonSerializer.SerializeToElement(new{search="同事",kind="order",documentId=f.Document.Target.Id,taskType="delivery"}),guard);
  var result=JsonDocument.Parse((await task).Text).RootElement.GetProperty("items");
  Assert.True(result[0].GetProperty("eligible").GetBoolean());Assert.True(result[0].GetProperty("requiresMembership").GetBoolean());
  Assert.Contains(f.Receiver.Id,guard.People);
 }

 [Fact] public void Agent_confirmation_links_land_on_the_unified_tab()
 {
  var id=Guid.NewGuid();
  var proposal=new AgentProposal{Kind="delivery",PayloadJson=JsonSerializer.Serialize(new AgentDeliveryInput("create_work",id,1,[],"",Guid.NewGuid(),"备货","",null,Guid.Empty))};
  Assert.Equal($"/orders/{id}?section=activity",AgentCollaborationPresentation.Url(proposal));
 }

 [Fact] public async Task Assignment_drawer_renders_saved_people_without_an_unnecessary_type_choice()
 {
  var f=new Fixture("delivery");f.AddMember();
  var html=await Render<TaskAssignmentDrawer>(f,new(){["Info"]=new CollaborationInfo(f.Document,[],f.Actor,[])});
  Assert.Contains("同事",html);Assert.Contains("可直接分配",html);
  Assert.Contains("任务内容",html);Assert.Contains("确认分配任务",html);
  Assert.DoesNotContain("aria-label=\"任务类型\"",html);
  Assert.DoesNotContain("商务任务需具备",html);
 }

 [Fact] public async Task Agent_task_confirmation_renders_the_same_membership_choice_and_assignee()
 {
  var f=new Fixture("business");
  var preview=new AgentMaintenancePreview("workitem","create",f.Document.Target.Id,1,"SO-1 · 核对任务",JsonSerializer.SerializeToElement<object?>(null),
   JsonSerializer.SerializeToElement(new{assignee=new[]{new{name="同事"}},title="核对任务",addMember=true,reason="负责本次任务"}));
  var proposal=new AgentProposal{Kind="workitem",Operation="create",State="pending",PreviewJson=JsonSerializer.Serialize(preview),PayloadJson="{}"};
  var html=await Render<AgentProposalCard>(f,new(){["Proposal"]=proposal,["ShowControls"]=false});
  Assert.Contains("分配任务",html);Assert.Contains("同事",html);Assert.Contains("核对任务",html);
  Assert.Contains("同时加入单据协作",html);Assert.DoesNotContain("addMember",html);
 }

 [Fact] public async Task Collaboration_panel_renders_both_task_lists_with_one_assignment_entry()
 {
  var f=new Fixture("business");
  var html=await Render<DocumentCollaborationPanel>(f,new(){["Info"]=new CollaborationInfo(f.Document,[],f.Actor,[])});
  Assert.Contains("商务任务",html);Assert.Contains("交付事项",html);Assert.Contains("管理协作成员",html);
  Assert.Single(System.Text.RegularExpressions.Regex.Matches(html,">分配任务<"));
  Assert.DoesNotContain("新增商务待办",html);Assert.DoesNotContain("指派事项",html);
 }

 [Theory][InlineData("quotation")][InlineData("contract")]
 public async Task Other_documents_share_assignment_flow_but_keep_their_own_members_and_permissions(string kind)
 {
  var f=new Fixture("business",kind);var cmd=f.Command() with{AddMember=true,Reason="跟进本单据"};
  await CollaborationService.AssignTaskWithinAsync(f.Db,f.Actor,cmd);
  Assert.Equal(cmd.Target,f.Created!.Target);Assert.Equal(new[]{"members","task"},f.Writes);
  Assert.Contains(f.Receiver.Id,f.Document.Access.BusinessUsers!);
  Assert.Empty(f.Document.Access.DeliveryUsers!);
  var html=await Render<DocumentCollaborationPanel>(f,new(){["Info"]=new CollaborationInfo(f.Document,[],f.Actor,[])});
  Assert.Contains("商务任务",html);Assert.DoesNotContain("交付事项",html);
  Assert.Contains("分配任务",html);Assert.Contains("管理协作成员",html);
 }

 [Theory][InlineData("quotation")][InlineData("contract")]
 public async Task Historical_document_activity_never_loads_current_collaborators_or_mutation_controls(string kind)
 {
  var f=new Fixture("business",kind);
  var html=await Render<DocumentActivity>(f,new(){["Target"]=f.Document.Target,["Historical"]=true,
   ["FlowTarget"]=new DocumentFlowTarget(kind,f.Document.Target.Id,f.VersionId),["Version"]=1L});
  Assert.Equal(0,f.CollaborationReads);
  Assert.Contains("查看当前版本的协作与任务",html);
  Assert.DoesNotContain("管理协作成员",html);Assert.DoesNotContain(">分配任务<",html);
  Assert.DoesNotContain("保存评论",html);Assert.Contains("阶段办理记录",html);
  Assert.Equal(f.VersionId,Assert.Single(f.FlowReads).VersionId);
 }

 [Theory][InlineData("quotation")][InlineData("order")][InlineData("contract")]
 public async Task Viewer_can_read_business_tasks_without_assignment_controls(string kind)
 {
  var f=new Fixture("business",kind);
  f.Actor=f.Actor with{Grants=f.Actor.Grants.Where(g=>g.Permission==kind+".view"||g.Permission==kind+".amount.read").ToArray()};
  var html=await Render<DocumentCollaborationPanel>(f,new(){["Info"]=new CollaborationInfo(f.Document,[],f.Actor,[])});
  Assert.Contains("商务任务",html);Assert.DoesNotContain(">分配任务<",html);Assert.DoesNotContain("管理协作成员",html);
  Assert.Equal(1,f.TaskReads);
 }

 [Fact] public async Task Document_task_list_uses_the_document_scoped_amount_permission()
 {
  var f=new Fixture("business");
  Assert.Equal(0,(await CollaborationService.TasksWithinAsync(f.Db,f.Actor,[f.Actor],new(),f.Document.Target,false,"open")).Total);
  var viewer=f.Actor with{Id=Guid.NewGuid(),Grants=[new("order.view",DataScope.All)]};
  var denied=await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.TasksWithinAsync(f.Db,f.Actor,[f.Actor,viewer],new(),f.Document.Target,false,"open"));
  Assert.Equal("access_denied",denied.Code);
 }

 [Fact] public async Task Stale_task_permission_hides_the_business_block_instead_of_leaving_an_error()
 {
  var f=new Fixture("business");f.DenyTasks=true;
  var html=await Render<DocumentCollaborationPanel>(f,new(){["Info"]=new CollaborationInfo(f.Document,[],f.Actor,[])});
  Assert.DoesNotContain("未授予此操作权限",html);
  Assert.DoesNotContain("商务任务",html);Assert.DoesNotContain("待办状态",html);
  Assert.Contains("交付事项",html);
 }

 [Fact] public async Task Stale_delivery_permission_hides_the_delivery_block_and_keeps_business_tasks()
 {
  var f=new Fixture("business");f.DenyDelivery=true;
  var html=await Render<DocumentCollaborationPanel>(f,new(){["Info"]=new CollaborationInfo(f.Document,[],f.Actor,[])});
  Assert.DoesNotContain("未授予此操作权限",html);
  Assert.DoesNotContain("交付事项",html);
  Assert.Contains("商务任务",html);
 }

 [Fact] public async Task Empty_business_task_state_explains_whether_only_assigned_tasks_are_listed()
 {
  var f=new Fixture("business");
  var full=await Render<BusinessWorkItems>(f,new(){["Info"]=new CollaborationInfo(f.Document,[],f.Actor,[])});
  Assert.Contains("已完成和已取消的事项可切换状态查看。",full);Assert.DoesNotContain("当前只显示分配给你的商务任务",full);
  f.Actor=f.Actor with{Grants=new[]{new Grant("order.view",DataScope.All),new Grant("order.amount.read",DataScope.All),new Grant("workitem.complete",DataScope.All)}};
  var assigned=await Render<BusinessWorkItems>(f,new(){["Info"]=new CollaborationInfo(f.Document,[],f.Actor,[])});
  Assert.Contains("当前只显示分配给你的商务任务",assigned);
 }

 [Theory][InlineData("quotation")][InlineData("order")][InlineData("contract")]
 public async Task Agent_collaboration_returns_only_real_assignable_task_types(string kind)
 {
  var f=new Fixture("business",kind);
  async Task<JsonElement> Query()
  {
   var call=BusinessAgentReads.DocumentCollaboration.Read(f.Db,f.Actor,[f.Actor],JsonSerializer.SerializeToElement(new{kind,id=f.Document.Target.Id}),new AgentGuard());
   return JsonDocument.Parse((await call).Text).RootElement;
  }
  Assert.Equal("business",Assert.Single((await Query()).GetProperty("taskTypes").EnumerateArray()).GetString());
  f.Document=f.Document with{Status="closed"};
  Assert.Empty((await Query()).GetProperty("taskTypes").EnumerateArray());
  await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.TaskCandidatesWithinAsync(f.Db,f.Actor,[f.Actor],f.Document.Target,"business",new()));
  Assert.Empty(f.Writes);
 }

 [Fact] public async Task Unsupported_shipment_collaboration_is_rejected_without_directory_or_task_reads()
 {
  var f=new Fixture("business");
  await Assert.ThrowsAsync<RuleViolation>(()=>CollaborationService.InspectWithinAsync(f.Db,f.Actor,[f.Actor],new("shipment",Guid.NewGuid())));
  Assert.Equal(0,f.CollaborationReads);Assert.Equal(0,f.DirectoryReads);Assert.Equal(0,f.TaskReads);
  var tool=AgentService.AvailableTools(f.Actor).Single(t=>t.Name=="get_document_collaboration");
  Assert.DoesNotContain(tool.Schema.GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray(),v=>v.GetString()=="shipment");
 }

 [Fact] public async Task Shipment_tool_routes_collaboration_to_source_order_without_inventing_shipment_tasks()
 {
  var f=new Fixture("delivery");f.Actor=f.Actor with{Grants=f.Actor.Grants.Append(new("shipment.view",DataScope.All)).ToArray()};
  var method=typeof(AgentService).GetMethod("QueryDocuments",BindingFlags.NonPublic|BindingFlags.Static)!;
  var call=(Task<(string Text,bool Prepared)>)method.Invoke(null,[f.Db,f.Actor,Guid.NewGuid(),new AgentCall("call","get_shipment","{}"),
   JsonSerializer.SerializeToElement(new{id=f.ShipmentId}),new AgentGuard(),new[]{f.Actor},false,null,false,null])!;
  var route=JsonDocument.Parse((await call).Text).RootElement.GetProperty("detail").GetProperty("collaboration");
  Assert.Equal("order",route.GetProperty("kind").GetString());Assert.Equal(f.Document.Target.Id,route.GetProperty("id").GetGuid());
  Assert.Equal("get_order_delivery",route.GetProperty("readTool").GetString());Assert.Empty(f.Writes);
 }

 [Theory][InlineData(false)][InlineData(true)]
 public async Task Read_only_comments_hide_empty_sections_but_preserve_existing_history(bool hasComments)
 {
  var f=new Fixture("business");
  if(hasComments)f.Comments=[new(){Id=Guid.NewGuid(),AuthorId=f.Receiver.Id,Author="同事",Body="已核对交期",Version=1}];
  var html=await Render<DocumentComments>(f,new(){["Target"]=f.Document.Target});
  Assert.DoesNotContain("保存评论",html);
  Assert.Equal(hasComments,html.Contains("已核对交期"));
  Assert.Equal(hasComments,html.Contains("<section"));
 }

 static async Task<string> Render<T>(Fixture f,Dictionary<string,object?> parameters) where T:IComponent
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js())
   .AddSingleton(new CollaborationService(new Current(f.Actor.Id),new Unit(f.Db)))
   .AddSingleton(new SalesService(new Current(f.Actor.Id),new Unit(f.Db)))
   .AddSingleton(new ShipmentService(new Current(f.Actor.Id),new Unit(f.Db)))
   .AddSingleton(new DocumentFlowService(new Current(f.Actor.Id),new Unit(f.Db)))
   .AddSingleton(new WorkspaceService(new Current(f.Actor.Id),new Unit(f.Db)))
   .AddSingleton(new DocumentCommentService(new Current(f.Actor.Id),new Unit(f.Db)))
   .AddSingleton(new DeliveryWorkService(new Current(f.Actor.Id),new Unit(f.Db))).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  return await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString()));
 }
 sealed class Current(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
 sealed class Unit(IWorkspace db):IUnitOfWork
 {
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken cancellation,object?[]? args)=>InvokeAsync<T>(id,args);
 }

 sealed class Fixture
 {
  public Actor Actor;public Actor Receiver;public CollaborationDocument Document;public IWorkspace Db;
  public readonly List<string> Writes=[];public int DirectoryReads,CollaborationReads,TaskReads;readonly string type;
  public bool DenyTasks,DenyDelivery;
  public readonly Guid VersionId=Guid.NewGuid(),ShipmentId=Guid.NewGuid();
  public readonly List<DocumentFlowTarget> FlowReads=[];
  public WorkItemCreate? Created;
  public IReadOnlyList<DocumentComment> Comments=[];
  readonly Dictionary<(string,Guid),(string Hash,Guid Result)> results=[];
  public Fixture(string taskType,string kind="order")
  {
   type=taskType;var company=Guid.NewGuid();
   Actor=new(Guid.NewGuid(),company,"分配人",true,(type=="delivery"?new[]{"order.view","deliverywork.assign","document.share"}:new[]{kind+".view",kind+".amount.read","workitem.assign","document.share"}).Select(p=>new Grant(p,DataScope.All)).ToArray());
   Receiver=new(Guid.NewGuid(),company,"同事",true,(type=="delivery"?new[]{"order.view","deliverywork.complete"}:new[]{kind+".view",kind+".amount.read","workitem.complete"}).Select(p=>new Grant(p,type=="delivery"?DataScope.Delivery:DataScope.Business)).ToArray());
   Document=new(new(kind,Guid.NewGuid()),"DOC-1",1,kind=="order"?"confirmed":"draft",new(company,Actor.Id,new HashSet<Guid>(),new HashSet<Guid>()));
   Db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
   ((AgentOptionalReadToolTests.ReadWorkspace)Db).Read=Read;
  }
  public CollaborationTaskAssignment Command()=>new(Document.Target,Document.Version,Guid.NewGuid(),type,Receiver.Id,"核对任务",null);
  PersonOption Person(Actor a)=>new(){Id=a.Id,Name=a.Name,Login=a.Id.ToString(),Active=a.Active};
  public void AddMember()=>Document=Document with{Version=Document.Version+1,Access=type=="delivery"?Document.Access with{DeliveryUsers=new HashSet<Guid>{Receiver.Id}}:Document.Access with{BusinessUsers=new HashSet<Guid>{Receiver.Id}}};
  object? Read(string name,object?[] args)
  {
   switch(name)
   {
    case "CollaborationDocumentAsync":CollaborationReads++;return Task.FromResult<CollaborationDocument?>(Document);
    case "OrderAsync":case "QuoteAsync":return Task.FromResult<SalesDocument?>(new(){Id=Document.Target.Id,VersionId=VersionId,CompanyId=Actor.CompanyId,OwnerId=Actor.Id,Version=Document.Version,Status=Document.Status,BusinessUsers=Document.Access.BusinessUsers!.ToHashSet(),DeliveryUsers=Document.Access.DeliveryUsers!.ToHashSet()});
    case "ContractAsync":return Task.FromResult<Contract?>(new(){Id=Document.Target.Id,VersionId=VersionId,CompanyId=Actor.CompanyId,OwnerId=Actor.Id,Version=Document.Version,Status=Document.Status,BusinessUsers=Document.Access.BusinessUsers!.ToHashSet()});
    case "ShipmentAsync":return Task.FromResult<Shipment?>(new(){Id=ShipmentId,OrderId=Document.Target.Id,CompanyId=Actor.CompanyId,OwnerId=Actor.Id,Status="draft"});
    case "FlowInstanceAsync":FlowReads.Add((DocumentFlowTarget)args[1]!);return Task.FromResult<DocumentFlowInstance?>(null);
    case "ActiveFlowAsync":return Task.FromResult<DocumentFlowDefinition?>(null);
    case "HandoffsAsync":return Task.FromResult<IReadOnlyList<HandoffInfo>>([]);
    case "DocumentCommentsAsync":return Task.FromResult(Comments);
    case "ActorAsync":return (Guid)args[0]! == Receiver.Id&&!Receiver.Active
     ? Task.FromException<Actor>(new RuleViolation("账号不存在或已停用。"))
     : Task.FromResult((Guid)args[0]! == Receiver.Id?Receiver:Actor);
    case "PeopleAsync":return Task.FromResult<IReadOnlyList<PersonOption>>(((Guid[])args[1]!).Select(id=>Person(id==Receiver.Id?Receiver:Actor)).ToArray());
    case "PeoplePageAsync":DirectoryReads++;return Task.FromResult(new PageResult<PersonOption>([Person(Receiver)],1,1,20));
    case "WorkItemPageAsync":TaskReads++;return DenyTasks?Task.FromException<PageResult<WorkItem>>(new RuleViolation("未授予此操作权限。","access_denied")):Task.FromResult(new PageResult<WorkItem>([],0,1,20));
    case "DeliveryWorksAsync":return DenyDelivery?Task.FromException<IReadOnlyList<DeliveryWork>>(new RuleViolation("未授予此操作权限。","access_denied")):Task.FromResult<IReadOnlyList<DeliveryWork>>([]);
    case "LockOrderAsync":return Task.CompletedTask;
    case "ShareDocumentAsync":case "AssignDeliveryAsync":Writes.Add("members");AddMember();return Task.CompletedTask;
    case "CreateWorkItemAsync":Assert.True(CollaborationService.CanReceiveTask(Receiver,Document.Access,Document.Target.Kind,type));Created=(WorkItemCreate)args[1]!;Writes.Add("task");return Task.FromResult(Guid.NewGuid());
    case "SaveDeliveryWorkAsync":Assert.True(CollaborationService.CanReceiveTask(Receiver,Document.Access,"order",type));Writes.Add("task");return Task.CompletedTask;
    case "SalesResultAsync":
     if(!results.TryGetValue(((string)args[1]!, (Guid)args[2]!),out var saved))return Task.FromResult<Guid?>(null);
     Assert.Equal(saved.Hash,args[3]);return Task.FromResult<Guid?>(saved.Result);
    case "RecordSalesResultAsync":results[((string)args[1]!, (Guid)args[2]!)]=((string)args[3]!, (Guid)args[4]!);return Task.CompletedTask;
    default:throw new InvalidOperationException(name);
   }
  }
 }
}
