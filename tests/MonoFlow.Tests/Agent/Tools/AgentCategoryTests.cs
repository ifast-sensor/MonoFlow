using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Category_creation_is_pending_until_confirmed_and_idempotent()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var before=(await f.Workspace.CategoriesAsync()).Count;
  var s=await PrepareSequence(f,("list_product_categories",new{}),("prepare_product_category",new{name="传感器",parentId=(Guid?)null}));
  Assert.Equal("category",s.Proposal.Kind);Assert.Equal(before,(await f.Workspace.CategoriesAsync()).Count);
  var id=await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);Assert.Equal(id,await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));
  Assert.Equal("传感器",(await f.Workspace.CategoriesAsync()).Single(c=>c.Id==id).Name);Assert.Equal("confirmed",Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals).State);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveCategoryAsync(new(){Name=" 传感器 "}));
 });
 static object[] CategoryProductSteps(string code)=>[
  new{key="category",tool="prepare_product_category",dependsOn=Array.Empty<string>(),arguments=(object)new{name="工业检测",parentId=(Guid?)null}},
  new{key="child",tool="prepare_product_category",dependsOn=new[]{"category"},arguments=(object)new{name="探头",parentId=new Dictionary<string,string>{{"$ref","category.id"}}}},
  new{key="product",tool="prepare_product",dependsOn=new[]{"child"},arguments=(object)new{code,name="测试探头",categoryId=new Dictionary<string,string>{{"$ref","child.id"}},unit="个",unitPrice=(decimal?)null}}
 ];
 [PostgreSqlFact]public Task Category_parent_child_and_product_share_one_atomic_plan()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var before=(await f.Workspace.CategoriesAsync()).Count;
  var s=await PrepareSequence(f,("list_product_categories",new{}),("prepare_operations",new{steps=CategoryProductSteps("CATEGORY-P")}));
  Assert.Equal(before,(await f.Workspace.CategoriesAsync()).Count);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));
  await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);var categories=await f.Workspace.CategoriesAsync();var parent=categories.Single(c=>c.Name=="工业检测");var child=categories.Single(c=>c.Name=="探头");Assert.Equal(parent.Id,child.ParentId);
  Assert.Equal(child.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT category_id FROM products WHERE code='CATEGORY-P'"));Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals);
 });
 [PostgreSqlFact]public Task Late_product_conflict_rolls_back_new_categories_in_entire_plan()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var before=(await f.Workspace.CategoriesAsync()).Count;var s=await PrepareSequence(f,("list_product_categories",new{}),("prepare_operations",new{steps=CategoryProductSteps("LATE-P")}));
  var product=await f.Workspace.ProductAsync(f.Product);product.Code="LATE-P";await f.Workspace.SaveProductAsync(product);
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Equal(before,(await f.Workspace.CategoriesAsync()).Count);
 });
 [PostgreSqlFact]public Task Category_parent_changes_and_inactive_duplicates_cannot_be_silently_saved()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var parent=(await f.Workspace.CategoriesAsync()).First();
  var s=await PrepareSequence(f,("list_product_categories",new{}),("prepare_product_category",new{name="子分类",parentId=(Guid?)parent.Id}));
  parent.Name+="已更新";await f.Workspace.SaveCategoryAsync(parent);
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Equal("superseded",Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals).State);Assert.DoesNotContain(await f.Workspace.CategoriesAsync(),c=>c.Name=="子分类");
  await f.Workspace.SaveCategoryAsync(new(){Name="停用分类",Active=false});
  var brain=new OperationSequenceBrain(("list_product_categories",new{}),("prepare_product_category",new{name="停用分类",parentId=(Guid?)null}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"建立同名分类");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("operation_conflict",brain.Feedback);Assert.Equal("ready",Assert.Single((await agent.GetAsync(chat)).Turns).State);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveCategoryAsync(new(){Name="无效下级",ParentId=Guid.NewGuid()}));
 });
 [PostgreSqlFact]public Task Category_tool_checks_queried_parent_and_requires_product_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var parent=(await f.Workspace.CategoriesAsync()).First();var brain=new OperationSequenceBrain(("prepare_product_category",new{name="未知来源",parentId=(Guid?)parent.Id}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"创建下级");Assert.Empty((await agent.GetAsync(chat)).Proposals);
  var reader=await GroupUser(f,"category-reader",[new("product.view",DataScope.All)]);var actor=await f.Db.RunAsync(db=>db.ActorAsync(reader.Id));Assert.DoesNotContain(AgentService.AvailableTools(actor),t=>t.Name=="prepare_product_category");
  await Assert.ThrowsAsync<RuleViolation>(()=>new WorkspaceService(new FixedUser(reader.Id),f.Db).SaveCategoryAsync(new(){Name="无权分类"}));
 });
 [PostgreSqlFact]public Task Category_query_from_a_previous_turn_is_reused_for_product_creation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var category=(await f.Workspace.CategoriesAsync()).Single(c=>c.Id==product.CategoryId&&c.Active);var chat=await f.Agent.CreateAsync();
  var first=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("list_product_categories",new{}))));await first.SendAsync(chat,Guid.NewGuid(),"先查产品分类");Assert.Empty((await first.GetAsync(chat)).Proposals);
  var second=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("prepare_product",new{code="REUSE-CAT",name="复用分类型号",categoryId=category.Id,unit="台",unitPrice=(decimal?)null}))));await second.SendAsync(chat,Guid.NewGuid(),"用刚查的分类建型号");
  var view=await second.GetAsync(chat);Assert.Equal("ready",view.Turns.Last().State);Assert.Equal("product",Assert.Single(view.Proposals).Kind);
 });
 [PostgreSqlFact]public Task Group_category_plan_uses_designated_executor_and_shared_read_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var reader=await GroupUser(f,"category-group-reader",[new("product.view",DataScope.All)]);await reader.Agent.SetPreferenceAsync("direct");
  var brain=new OperationSequenceBrain(("list_product_categories",new{}),("prepare_operations",new{steps=CategoryProductSteps("GROUP-CATEGORY-P")}));var agent=new AgentService(new FixedUser(reader.Id),f.Db,new ProposalRequestModel(brain));var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"分类协作",[reader.Id]));
  await agent.SendAsync(group,Guid.NewGuid(),"请管理员核对创建分类与产品",executorUserId:f.User);var p=Assert.Single((await agent.GetAsync(group)).Proposals);Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(group,p.Id,p.Hash));await f.Agent.ConfirmAsync(group,p.Id,p.Hash);Assert.Equal("confirmed",Assert.Single((await agent.GetAsync(group)).Proposals).State);
 });
 [PostgreSqlFact]public Task Category_query_then_parameter_definition_succeeds_in_the_same_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);
  var s=await PrepareSequence(f,("list_product_categories",new{categoryId=product.CategoryId}),("prepare_parameter_definition",new{id=(Guid?)null,categoryId=product.CategoryId,key="INPUT_VOLTAGE",label="输入电压",kind="Text",unit="",required=false,sortOrder=10,active=true}));
  Assert.Equal("parameter",s.Proposal.Kind);Assert.Equal("create",s.Proposal.Operation);
  var id=await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
  var definition=Assert.Single(await f.Workspace.ParameterDefinitionsAsync(product.CategoryId));
  Assert.Equal(id,definition.Id);Assert.Equal("INPUT_VOLTAGE",definition.Key);Assert.Equal("输入电压",definition.Label);Assert.Equal("Text",definition.Kind);
 });
}
