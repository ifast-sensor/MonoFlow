using System.Collections;
using System.Reflection;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentGroupOperationAccessTests
{
 [Fact]public void Group_preparation_uses_executor_operations_and_audience_reads()
 {
  var writer=new Actor(Guid.NewGuid(),Guid.NewGuid(),"writer",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var reader=writer with{Id=Guid.NewGuid(),Grants=writer.Grants.Where(g=>g.Permission.EndsWith(".view")||g.Permission.EndsWith(".read")).ToArray()};
  IReadOnlyList<AgentTool> Tools(Actor executor,Actor viewer)=>(IReadOnlyList<AgentTool>)typeof(AgentService).GetMethod("GroupTools",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[writer,executor,new[]{writer,viewer},true,true])!;
  string[] operations=["prepare_product","prepare_parameter_definition","prepare_product_image","prepare_record_deletion","prepare_sharing","prepare_work_item","prepare_delivery_action","prepare_order_delivery","prepare_knowledge_scope","prepare_knowledge_version","prepare_knowledge_action","prepare_knowledge_correction","prepare_knowledge_access"];
  var group=Tools(writer,reader);
  foreach(var name in operations)Assert.Contains(group,t=>t.Name==name);
  foreach(var name in operations)Assert.DoesNotContain(Tools(reader,reader),t=>t.Name==name);
  Assert.DoesNotContain(Tools(writer,reader with{Grants=reader.Grants.Where(g=>g.Permission!="product.view").ToArray()}),t=>t.Name=="prepare_product");
  Assert.Contains(group,t=>t.Name=="search_people");Assert.Contains(group,t=>t.Name=="list_work_items");
  Assert.DoesNotContain(group,t=>t.Name=="prepare_template_action");
 }
 [Fact]public void Every_proposal_handler_reuses_an_existing_preparation_tool_for_confirmation()
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"writer",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var names=AgentService.AvailableTools(actor,stateActions:true,artifacts:true).Select(t=>t.Name).ToHashSet();
  var handlers=(IDictionary)typeof(AgentService).GetField("ProposalHandlers",BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
  foreach(var (kind,operation) in handlers.Keys.Cast<(string,string)>())Assert.Contains(AgentService.ProposalPreparationTool(kind,operation),names);
 }
 [Fact]public async Task Knowledge_version_proposal_read_requires_visibility_not_ownership_or_write()
 {
  var reader=new Actor(Guid.NewGuid(),Guid.NewGuid(),"reader",true,[new("knowledge.view",DataScope.All)]);
  var document=new KnowledgeDocument{Id=Guid.NewGuid(),CompanyId=reader.CompanyId,OwnerId=Guid.NewGuid(),Visibility="shared"};
  var db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
  ((AgentOptionalReadToolTests.ReadWorkspace)db).Read=(method,_)=>method=="KnowledgeAsync"?Task.FromResult<KnowledgeDocument?>(document):throw new InvalidOperationException(method);
  var proposal=new AgentProposal{Kind="knowledge",Operation="version",PayloadJson=JsonSerializer.Serialize(new AgentKnowledgeVersionInput(document.Id,1,Guid.NewGuid(),"", ""))};
  Task Read()=>(Task)typeof(AgentService).GetMethod("CheckProposalRead",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[db,reader,proposal])!;
  await Read();document.Visibility="private";await Assert.ThrowsAsync<RuleViolation>(Read);
 }
}

public sealed partial class AgentConversationTests
{
 static List<Grant> ReadGrants()=>PermissionCatalog.All.Where(p=>p.Code.EndsWith(".view")||p.Code.EndsWith(".read")).Select(p=>new Grant(p.Code,DataScope.All)).ToList();
 [PostgreSqlFact]public Task Group_customer_sharing_does_not_require_every_member_to_manage_sharing()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var reader=await GroupUser(f,"sharing-reader",ReadGrants());await reader.Agent.SetPreferenceAsync("direct");
  var owner=(await f.Workspace.UsersAsync()).Single(u=>u.Id==f.User);
  var model=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_people",new{search=owner.Login}),("search_people",new{search="sharing-reader"}),
   ("prepare_sharing",new{targetType="customer",id=f.Customer,ownerId=f.User,members=new[]{reader.Id},reason="共同跟进"}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"客户协作",[reader.Id]));await agent.SendAsync(group,Guid.NewGuid(),"添加客户协作人");
  var proposal=Assert.Single((await reader.Agent.GetAsync(group)).Proposals);Assert.Equal("share",proposal.Operation);Assert.NotEmpty(proposal.ConfirmationBlockedReason);
  await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash));await agent.ConfirmAsync(group,proposal.Id,proposal.Hash);
  Assert.Equal("confirmed",Assert.Single((await reader.Agent.GetAsync(group)).Proposals).State);
  Assert.Contains(reader.Id,(await f.Workspace.CustomerAsync(f.Customer)).Access.BusinessUsers!);
 });
 [PostgreSqlFact]public Task Group_product_creation_unions_executor_roles_without_requiring_viewer_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var writer=await GroupUser(f,"two-roles",ReadGrants());var reader=await GroupUser(f,"product-reader",ReadGrants());
  var role=new RoleInfo{Name="基础资料维护",Grants=[new("product.write",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);
  var user=(await f.Workspace.UsersAsync()).Single(u=>u.Id==writer.Id);
  await f.Workspace.SaveUserAsync(new(){Id=user.Id,Login=user.Login,Name=user.Name,Version=user.Version,Roles=user.Roles.Append(role.Id).ToArray()});
  var brain=new SingleMasterBrain(true,"GROUP-MODEL","群聊新型号");var agent=new AgentService(new FixedUser(writer.Id),f.Db,new ProposalRequestModel(brain));
  await reader.Agent.SetPreferenceAsync("direct");var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"按本人权限建资料",[reader.Id]));
  await agent.SendAsync(group,Guid.NewGuid(),"建立型号");
  var proposal=Assert.Single((await reader.Agent.GetAsync(group)).Proposals);Assert.Equal("product",proposal.Kind);Assert.NotEmpty(proposal.ConfirmationBlockedReason);
  Assert.Empty(Assert.Single((await agent.GetAsync(group)).Proposals).ConfirmationBlockedReason);
  await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash));
  Assert.Equal("pending",Assert.Single((await agent.GetAsync(group)).Proposals).State);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code='GROUP-MODEL'"));
  var id=await agent.ConfirmAsync(group,proposal.Id,proposal.Hash);Assert.Equal(id,await agent.ConfirmAsync(group,proposal.Id,proposal.Hash));
  Assert.Equal("confirmed",Assert.Single((await reader.Agent.GetAsync(group)).Proposals).State);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code='GROUP-MODEL'"));
 });
 [PostgreSqlFact]public Task Group_product_order_plan_requires_all_steps_from_actual_confirmer()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);
  var business=await GroupUser(f,"business-only",PermissionCatalog.All.Where(p=>p.Code!="product.write").Select(p=>new Grant(p.Code,DataScope.All)).ToList());await business.Agent.SetPreferenceAsync("direct");
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new MasterContractBrain{IncludeActions=false}));
  var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"产品与订单组合",[business.Id]));await agent.SendAsync(group,Guid.NewGuid(),"建立产品与订单");
  var proposal=Assert.Single((await business.Agent.GetAsync(group)).Proposals);Assert.Equal("operations",proposal.Kind);Assert.NotEmpty(proposal.ConfirmationBlockedReason);
  await Assert.ThrowsAsync<RuleViolation>(()=>business.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  Assert.Equal("pending",Assert.Single((await agent.GetAsync(group)).Proposals).State);
  await agent.ConfirmAsync(group,proposal.Id,proposal.Hash);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Group_parameter_definition_can_be_prepared_with_read_only_product_member()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var reader=await GroupUser(f,"parameter-reader",[new("product.view",DataScope.All)]);await reader.Agent.SetPreferenceAsync("direct");
  var category=await f.Sql.ExecuteScalarAsync<Guid>("SELECT category_id FROM products WHERE id=@id",new{id=f.Product});
  var model=new OperationSequenceBrain([("list_product_categories",new{categoryId=category}),("prepare_parameter_definition",new{categoryId=category,key="group-param",label="群聊参数",kind="Text",unit="",required=false,sortOrder=0,active=true})]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"参数协作",[reader.Id]));await agent.SendAsync(group,Guid.NewGuid(),"增加参数定义");
  var proposal=Assert.Single((await reader.Agent.GetAsync(group)).Proposals);Assert.Equal("parameter",proposal.Kind);Assert.NotEmpty(proposal.ConfirmationBlockedReason);
  await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash));await agent.ConfirmAsync(group,proposal.Id,proposal.Hash);
  Assert.Equal("confirmed",Assert.Single((await reader.Agent.GetAsync(group)).Proposals).State);
 });
 [PostgreSqlFact]public Task Group_deletion_is_visible_to_readers_but_only_deleter_can_confirm()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Kind="order";var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"建立订单");var creation=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);var id=await f.Agent.ConfirmAsync(chat,creation.Id,creation.Hash);
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(id);
  var reader=await GroupUser(f,"delete-reader",ReadGrants());await reader.Agent.SetPreferenceAsync("direct");
  var model=new OperationSequenceBrain([("search_orders",new{search=order.Number,page=1}),("prepare_record_deletion",new{kind="order",items=new[]{new{id,version=order.Version}}})]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"删除协作",[reader.Id]));await agent.SendAsync(group,Guid.NewGuid(),"删除草稿");
  var proposal=Assert.Single((await reader.Agent.GetAsync(group)).Proposals);Assert.NotEmpty(proposal.ConfirmationBlockedReason);
  await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash));await agent.ConfirmAsync(group,proposal.Id,proposal.Hash);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal("confirmed",Assert.Single((await reader.Agent.GetAsync(group)).Proposals).State);
 });
}
