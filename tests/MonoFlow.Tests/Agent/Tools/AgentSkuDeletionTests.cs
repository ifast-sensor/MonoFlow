using Dapper;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [Fact]public void Sku_delete_tool_requires_delete_permission_but_not_price_access()
 {
  Actor ActorWith(params string[] permissions)=>new(Guid.NewGuid(),Guid.NewGuid(),"test",true,permissions.Select(p=>new Grant(p,DataScope.All)).ToArray());
  Assert.Contains(AgentService.AvailableTools(ActorWith("product.view","product.delete"),true),t=>t.Name=="prepare_sku_delete");
  Assert.DoesNotContain(AgentService.AvailableTools(ActorWith("product.view","product.write"),true),t=>t.Name=="prepare_sku_delete");
  Assert.DoesNotContain(AgentService.AvailableTools(ActorWith("product.delete"),true),t=>t.Name=="prepare_sku_delete");
  var tools=AgentService.AvailableTools(ActorWith("product.view","product.delete"),true);
  Assert.Contains(tools.Single(t=>t.Name=="prepare_operations").Schema.GetProperty("properties").GetProperty("steps").GetProperty("items").GetProperty("properties").GetProperty("tool").GetProperty("enum").EnumerateArray(),v=>v.GetString()=="prepare_sku_delete");
 }
 [PostgreSqlFact]public Task Agent_sku_delete_requires_confirmation_preserves_snapshot_history_and_is_idempotent()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var sku=Cable(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);
  var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new QuoteDraft{CustomerId=f.Customer,Lines=SkuOrder(f,sku).Lines};await sales.SaveQuoteAsync(draft,Guid.NewGuid());var quote=await sales.QuoteAsync(draft.Id);var snapshot=quote.Lines[0].SpecificationJson;
  var prepared=await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("get_product",new{id=p.Id,sections=new[]{"specifications"},page=1}),("prepare_sku_delete",new{id=p.Id,specificationId=sku.Id}));
  Assert.Contains(await f.Workspace.SpecificationsAsync(p.Id),s=>s.Id==sku.Id);Assert.Equal("specification_delete",prepared.Proposal.Operation);
  var input=JsonSerializer.Deserialize<AgentMaintenanceInput>(prepared.Proposal.PayloadJson)!;Assert.Equal(sku.Version,input.Changes.GetProperty("specificationVersion").GetInt64());
  var preview=JsonSerializer.Deserialize<AgentMaintenancePreview>(prepared.Proposal.PreviewJson)!;Assert.Contains(sku.Code,preview.Name);Assert.False(preview.Before.GetProperty("removed").GetBoolean());Assert.True(preview.After.GetProperty("removed").GetBoolean());Assert.DoesNotContain("prices",prepared.Proposal.PreviewJson,StringComparison.OrdinalIgnoreCase);
  Assert.Contains((await prepared.Agent.GetAsync(prepared.Chat)).Events,e=>e.Tool=="prepare_sku_delete"&&e.Text=="准备删除 SKU");
  Assert.Equal(p.Id,await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));Assert.Equal(p.Id,await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));
  Assert.DoesNotContain(await f.Workspace.SpecificationsAsync(p.Id),s=>s.Id==sku.Id);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM sku_price_versions WHERE specification_id=@Id",sku));
  quote=await sales.QuoteAsync(quote.Id);Assert.Equal(snapshot,quote.Lines[0].SpecificationJson);Assert.Equal(50,quote.Lines[0].UnitPrice);
  if(Environment.GetEnvironmentVariable("MONOFLOW_SKU_DELETE_QA_DIR") is {Length:>0} qa){
   Assert.True(TestDatabaseRetention.Enabled);p=await f.Workspace.ProductAsync(p.Id);var pendingSku=Cable(p.Id);pendingSku.Code="CABLE-DELETE-QA";await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[pendingSku]);
   var pending=await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("get_product",new{id=p.Id,sections=new[]{"specifications"},page=1}),("prepare_sku_delete",new{id=p.Id,specificationId=pendingSku.Id}));
   Directory.CreateDirectory(qa);await File.WriteAllTextAsync(Path.Combine(qa,"fixture.json"),JsonSerializer.Serialize(new{database=new Npgsql.NpgsqlConnectionStringBuilder(cs).Database,product=p.Id,conversation=pending.Chat,sku=pendingSku.Id}));
  }
 });
 [PostgreSqlFact]public Task Agent_sku_delete_rejects_default_unobserved_and_foreign_skus()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var standard=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_sku_delete",new{id=f.Product,specificationId=standard.Id}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"删除默认 SKU");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("默认规格不能删除",JsonDocument.Parse(brain.Feedback).RootElement.GetProperty("content").GetString());
  brain=new(("search_products",new{search="AGENT-P"}),("prepare_sku_delete",new{id=f.Product,specificationId=standard.Id}));agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"删除 SKU");Assert.Empty((await agent.GetAsync(chat)).Proposals);
  brain=new(("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_sku_delete",new{id=f.Product,specificationId=Guid.NewGuid()}));agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"删除 SKU");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Equal(standard.Id,Assert.Single(await f.Workspace.SpecificationsAsync(f.Product)).Id);
 });
 [PostgreSqlFact]public Task Agent_sku_delete_rechecks_versions_default_selection_and_permissions_at_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var sku=Cable(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);
  async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal)> Prepare()=>await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("get_product",new{id=p.Id,sections=new[]{"specifications"},page=1}),("prepare_sku_delete",new{id=p.Id,specificationId=sku.Id}));
  var pending=await Prepare();p=await f.Workspace.ProductAsync(p.Id);sku.Name="人工更新规格";await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);await Assert.ThrowsAsync<RuleViolation>(()=>pending.Agent.ConfirmAsync(pending.Chat,pending.Proposal.Id,pending.Proposal.Hash));sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);
  pending=await Prepare();p=await f.Workspace.ProductAsync(p.Id);sku.IsDefault=true;await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);await Assert.ThrowsAsync<RuleViolation>(()=>pending.Agent.ConfirmAsync(pending.Chat,pending.Proposal.Id,pending.Proposal.Hash));
  var oldDefault=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id!=sku.Id);oldDefault.IsDefault=true;p=await f.Workspace.ProductAsync(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[oldDefault]);sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);
  var deleter=await GroupUser(f,"sku-deleter",[new("product.view",DataScope.All),new("product.delete",DataScope.All)]);var agent=new AgentService(new FixedUser(deleter.Id),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=p.Id,sections=new[]{"specifications"},page=1}),("prepare_sku_delete",new{id=p.Id,specificationId=sku.Id}))));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"删除此 SKU");var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.delete'");await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));Assert.Contains(await f.Workspace.SpecificationsAsync(p.Id),s=>s.Id==sku.Id);
 });
 [PostgreSqlFact]public Task Group_sku_delete_is_visible_without_price_access_and_only_executor_confirms()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var sku=Cable(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);
  var reader=await GroupUser(f,"sku-delete-group-reader",[new("product.view",DataScope.All)]);await reader.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"SKU 删除协作",[reader.Id]));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=p.Id,sections=new[]{"specifications"},page=1}),("prepare_sku_delete",new{id=p.Id,specificationId=sku.Id}))));await agent.SendAsync(chat,Guid.NewGuid(),"删除 SKU");var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Single((await reader.Agent.GetAsync(chat)).Proposals);Assert.DoesNotContain("prices",proposal.PreviewJson,StringComparison.OrdinalIgnoreCase);
  await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Single((await reader.Agent.GetAsync(chat)).Proposals);Assert.DoesNotContain(await f.Workspace.SpecificationsAsync(p.Id),s=>s.Id==sku.Id);
 });
 [PostgreSqlFact]public Task Composed_sku_deletion_rolls_back_on_conflict_and_advances_product_versions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var first=Cable(p.Id);var second=Cable(p.Id);second.Code="CABLE-OTHER";await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[first,second]);
  object Ref(string path)=>new Dictionary<string,string>{{"$ref",path}};
  var steps=new[]{new{key="first",tool="prepare_sku_delete",dependsOn=Array.Empty<string>(),arguments=(object)new{id=p.Id,specificationId=first.Id}},new{key="second",tool="prepare_sku_delete",dependsOn=new[]{"first"},arguments=(object)new{id=Ref("first.id"),specificationId=second.Id}}};
  async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal)> Prepare()=>await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("get_product",new{id=p.Id,sections=new[]{"specifications"},page=1}),("prepare_operations",new{steps}));
  var pending=await Prepare();Assert.Equal(3,(await f.Workspace.SpecificationsAsync(p.Id)).Count);
  // Simulate a concurrent edit to the later step. Confirmation must undo the first deletion.
  await f.Sql.ExecuteAsync("UPDATE product_specifications SET version=version+1 WHERE id=@Id",second);await Assert.ThrowsAsync<RuleViolation>(()=>pending.Agent.ConfirmAsync(pending.Chat,pending.Proposal.Id,pending.Proposal.Hash));Assert.Equal(3,(await f.Workspace.SpecificationsAsync(p.Id)).Count);
  pending=await Prepare();var version=(await f.Workspace.ProductAsync(p.Id)).Version;await pending.Agent.ConfirmAsync(pending.Chat,pending.Proposal.Id,pending.Proposal.Hash);Assert.True(Assert.Single(await f.Workspace.SpecificationsAsync(p.Id)).IsDefault);Assert.Equal(version+2,(await f.Workspace.ProductAsync(p.Id)).Version);
 });
}
