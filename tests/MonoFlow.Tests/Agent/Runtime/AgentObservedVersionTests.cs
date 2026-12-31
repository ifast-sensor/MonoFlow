using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Business_tool_contracts_use_observed_versions_while_schedule_tools_expose_explicit_versions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var tools=AgentService.AvailableTools(await f.Workspace.MeAsync(),true);
  void Check(JsonElement schema){if(schema.TryGetProperty("properties",out var fields))foreach(var field in fields.EnumerateObject()){Assert.DoesNotContain(field.Name,new[]{"version","specificationVersion"});Check(field.Value);}if(schema.TryGetProperty("items",out var items))Check(items);}
  // Automation is personal scheduling and bulk deletion selects rows across record types; both expose the
  // selection token. Every single-record business edit relies on the version captured by the prior read.
  foreach(var tool in tools.Where(t=>t.Name is not ("prepare_automation_task" or "prepare_automation_action" or "prepare_record_deletion")))Check(tool.Schema);
  foreach(var name in new[]{"prepare_automation_task","prepare_automation_action"})Assert.Contains(tools.Single(t=>t.Name==name).Schema.GetProperty("required").EnumerateArray(),p=>p.GetString()=="version");
  Assert.Contains(tools.Single(t=>t.Name=="prepare_record_deletion").Schema.GetProperty("properties").GetProperty("items").GetProperty("items").GetProperty("required").EnumerateArray(),p=>p.GetString()=="version");
  foreach(var name in new[]{"prepare_product_specifications","prepare_order_update","prepare_contract_update","prepare_shipment_update","prepare_customer_update","prepare_product_document_link","prepare_business_action","prepare_file_attachment","generate_document_output"})Assert.Contains(tools,t=>t.Name==name);
 });
 static object SkuEdit(ProductSpecification s,bool active=true,string? name=null)=>new{id=(Guid?)s.Id,code=s.Code,name=name??s.Name,active,isDefault=s.IsDefault,prices=s.Prices?.Select(t=>new{minimum=t.Minimum,maximum=t.Maximum,unitPrice=t.UnitPrice}).ToArray(),values=s.Values.Select(v=>new{name=v.Name,number=v.Number,text=v.Text,unit=v.Unit}).ToArray()};
 [PostgreSqlFact]public Task Agent_sku_cleanup_uses_observed_versions_and_rechecks_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var good=Cable(p.Id);good.IsDefault=true;await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[good]);var rows=await f.Workspace.SpecificationsAsync(p.Id);var empty=rows.Single(s=>s.Id==p.Id);good=rows.Single(s=>s.Id==good.Id);
  var s=await PrepareSequence(f,("list_products",new{search="",status="active",page=1}),("get_products",new{ids=new[]{p.Id},sections=new[]{"specifications"}}),("prepare_product_specifications",new{id=p.Id,specifications=new[]{SkuEdit(empty,false)}}));
  var payload=JsonSerializer.Deserialize<AgentMaintenanceInput>(s.Proposal.PayloadJson)!;Assert.Equal((await f.Workspace.ProductAsync(p.Id)).Version,payload.Version);Assert.Equal(empty.Version,payload.Changes[0].GetProperty("version").GetInt64());Assert.True((await f.Workspace.SpecificationsAsync(p.Id)).Single(x=>x.Id==empty.Id).Active);
  good.Name="人工更新规格";p=await f.Workspace.ProductAsync(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[good]);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));
  s=await PrepareSequence(f,("list_products",new{search="",status="active",page=1}),("get_product",new{id=p.Id,sections=new[]{"specifications"}}),("prepare_product_specifications",new{id=p.Id,specifications=new[]{SkuEdit(empty,false)}}));await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);rows=await f.Workspace.SpecificationsAsync(p.Id);Assert.False(rows.Single(x=>x.Id==empty.Id).Active);Assert.Equal("人工更新规格",rows.Single(x=>x.Id==good.Id).Name);Assert.Equal(good.Id,Assert.Single(rows,x=>x.IsDefault).Id);
 });
 [PostgreSqlFact]public Task Agent_cannot_replace_an_observed_version_with_current_database_version()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new VersionRaceBrain(f);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"修改说明");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("version_conflict",brain.Feedback);Assert.Equal("人工已修改",(await f.Workspace.ProductAsync(f.Product)).Description);
 });
 sealed class VersionRaceBrain(Fixture f):IAgentModel
 {
  int step;public string Feedback="";
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   AgentModelReply Call(string tool,object args)=>new("",new(Guid.NewGuid().ToString(),tool,JsonSerializer.Serialize(args)));
   if(step++==0)return Call("search_products",new{search="AGENT-P"});if(step==2)return Call("get_product",new{id=f.Product});if(step==3){var p=await f.Workspace.ProductAsync(f.Product);p.Description="人工已修改";await f.Workspace.SaveProductAsync(p);return Call("prepare_product_update",new{id=f.Product,changes=new{description="旧数据覆盖"}});}Feedback=JsonSerializer.Serialize(messages.Last(m=>JsonSerializer.SerializeToElement(m).GetProperty("role").GetString()=="tool"));return new("数据发生变化，需要重新核对。");
  }
 }
 [PostgreSqlFact]public Task Successful_commit_advances_own_version_but_does_not_hide_a_later_external_edit()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var external in new[]{false,true})
  {
   var before=await f.Workspace.ProductAsync(f.Product);var brain=new OwnCommitVersionBrain(f,external);
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain,continueAfterCommit:true));var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");
   await agent.SendAsync(chat,Guid.NewGuid(),"连续修改两次产品说明");var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns);Assert.True(turn.State=="ready",turn.Error);
   Assert.Equal(before.Version+1,brain.CommittedVersion);
   Assert.Equal(external?"外部更新":"第二次自有更新",(await f.Workspace.ProductAsync(f.Product)).Description);
   Assert.Equal(external?1:2,view.Proposals.Count(p=>p.State=="confirmed"));
   if(external)Assert.Contains("version_conflict",brain.Feedback);else Assert.DoesNotContain("version_conflict",brain.Feedback);
  }
 });
 sealed class OwnCommitVersionBrain(Fixture f,bool external):IAgentModel
 {
  int step;public long CommittedVersion;public string Feedback="";
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   AgentModelReply Call(string name,object args)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(args)));
   switch(step++)
   {
    case 0:return Call("search_products",new{search="AGENT-P"});
    case 1:return Call("get_product",new{id=f.Product});
    case 2:return Call("prepare_product_update",new{id=f.Product,changes=new{description="第一次自有更新"}});
    case 3:return new("保存第一次更新。");
    case 4:
     var receipt=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Last(m=>m.GetProperty("role").GetString()=="tool");
     using(var json=JsonDocument.Parse(receipt.GetProperty("content").GetString()!))CommittedVersion=json.RootElement.GetProperty("results")[0].GetProperty("version").GetInt64();
     if(external){var product=await f.Workspace.ProductAsync(f.Product);product.Description="外部更新";await f.Workspace.SaveProductAsync(product);}
     return Call("prepare_product_update",new{id=f.Product,changes=new{description="第二次自有更新"}});
    case 5:Feedback=JsonSerializer.Serialize(messages.Last(m=>JsonSerializer.SerializeToElement(m).GetProperty("role").GetString()=="tool"));return new(external?"需要核对外部变化。":"保存第二次更新。");
    default:return new("处理结束。");
   }
  }
 }
 [PostgreSqlFact]public Task Agent_composed_sku_edits_advance_server_versions_without_model_references()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var original=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));object Ref(string path)=>new Dictionary<string,string>{{"$ref",path}};
  var steps=new[]{new{key="first",tool="prepare_product_specifications",dependsOn=Array.Empty<string>(),arguments=(object)new{id=f.Product,specifications=new[]{SkuEdit(original,name:"第一步名称")}}},new{key="second",tool="prepare_product_specifications",dependsOn=new[]{"first"},arguments=(object)new{id=Ref("first.id"),specifications=new[]{SkuEdit(original,name:"最终名称")}}}};
  var s=await PrepareSequence(f,("list_products",new{search="",status="active",page=1}),("get_product",new{id=f.Product}),("prepare_operations",new{steps}));Assert.Equal(original.Name,Assert.Single(await f.Workspace.SpecificationsAsync(f.Product)).Name);await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);var after=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));Assert.Equal("最终名称",after.Name);Assert.Equal(original.Version+2,after.Version);
 });
}
