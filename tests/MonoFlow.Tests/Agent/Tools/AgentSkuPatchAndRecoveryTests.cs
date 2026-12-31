using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Sku_partial_rename_preserves_all_other_fields_and_full_updates_still_work()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var cable=Cable(p.Id);cable.Prices=[new(){Minimum=1,Maximum=5,UnitPrice=12.345678m},new(){Minimum=6,UnitPrice=10.123456m}];await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[cable]);var old=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==cable.Id);
  var flow=await PrepareSequence(f,("list_products",new{search="",status="active",page=1}),("get_product",new{id=p.Id,sections=new[]{"specifications"}}),("prepare_product_specifications",new{id=p.Id,specifications=new[]{new{id=old.Id,code="IF-"+old.Code}}}));
  Assert.Equal(old.Code,(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==old.Id).Code);
  await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);var updated=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==old.Id);
  Assert.Equal("IF-"+old.Code,updated.Code);Assert.Equal(old.Name,updated.Name);Assert.Equal(old.IsDefault,updated.IsDefault);Assert.Equal(old.Active,updated.Active);Assert.Equal(old.ValuesJson,updated.ValuesJson);Assert.Equal(old.PricesJson,updated.PricesJson);Assert.Equal(old.PriceVersion,updated.PriceVersion);
  flow=await PrepareSequence(f,("list_products",new{search="",status="active",page=1}),("get_product",new{id=p.Id,sections=new[]{"specifications"}}),("prepare_product_specifications",new{id=p.Id,specifications=new[]{SkuEdit(updated,false,"整体修改")}}));await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);updated=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==old.Id);Assert.Equal("整体修改",updated.Name);Assert.False(updated.Active);Assert.Equal(old.PricesJson,updated.PricesJson);
 });
 [PostgreSqlFact]public Task Sku_partial_update_rechecks_versions_and_new_rows_require_complete_information()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var old=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var flow=await PrepareSequence(f,("list_products",new{search="",status="active",page=1}),("get_product",new{id=f.Product}),("prepare_product_specifications",new{id=f.Product,specifications=new[]{new{id=old.Id,code="IF-NEW"}}}));
  var p=await f.Workspace.ProductAsync(f.Product);old.Name="人工修改";await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[old]);await Assert.ThrowsAsync<RuleViolation>(()=>flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash));Assert.NotEqual("IF-NEW",Assert.Single(await f.Workspace.SpecificationsAsync(f.Product)).Code);
  var brain=new OperationSequenceBrain(("list_products",new{search="",status="active",page=1}),("get_product",new{id=f.Product}),("prepare_product_specifications",new{id=f.Product,specifications=new[]{new{id=(Guid?)null,code="INCOMPLETE"}}}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"新增规格");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("missingRequiredFields",brain.Feedback);Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
 });
 [PostgreSqlFact]public Task Operation_batches_append_atomically_and_reject_stale_receipts_or_changed_sources()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var mode in new[]{"success","hash","concurrent"}){
   var original=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
   object Step(string key,object change,string[] dependencies)=>new{key,tool="prepare_product_specifications",dependsOn=dependencies,arguments=new{id=f.Product,specifications=new[]{change}}};
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("list_products",new{search="",status="active",page=1})),
    _=>Task.FromResult(RepairCall("get_product",new{id=f.Product})),
    _=>Task.FromResult(RepairCall("prepare_operations",new{steps=new[]{Step("prefix",new{id=original.Id,code="IF-APPEND"},[])}})),
    async messages=>{
     var outcome=RepairReceipt(messages).GetProperty("outcome");var id=outcome.GetProperty("proposalId").GetGuid();var hash=RepairReceipt(messages).GetProperty("proposalHash").GetString();
     if(mode=="concurrent"){var p=await f.Workspace.ProductAsync(f.Product);original.Name="外部修改";await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[original]);}
     return RepairCall("prepare_operations",new{appendTo=id,expectedHash=mode=="hash"?"stale":hash,steps=new[]{Step("rename",new{id=original.Id,name="追加名称"},["prefix"])}});
    });
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"分两步更新规格");var view=await agent.GetAsync(chat);
   if(mode=="success"){
    var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);Assert.Equal(2,JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps.Count);Assert.Equal(original.Code,Assert.Single(await f.Workspace.SpecificationsAsync(f.Product)).Code);
    await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var saved=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));Assert.Equal("IF-APPEND",saved.Code);Assert.Equal("追加名称",saved.Name);Assert.Equal(original.PricesJson,saved.PricesJson);Assert.Equal(original.Version+2,saved.Version);
   }else{if(mode=="hash")Assert.Single(view.Proposals,p=>p.State=="pending");else Assert.DoesNotContain(view.Proposals,p=>p.State=="pending");Assert.Equal(mode=="concurrent"?"外部修改":original.Name,Assert.Single(await f.Workspace.SpecificationsAsync(f.Product)).Name);Assert.Contains(mode=="hash"?"proposal_conflict":"version_conflict",brain.Feedback);}
  }
 });
 [PostgreSqlFact]public Task Provider_truncated_tool_call_is_recorded_and_not_executed()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var truncated=RepairCall("usage_help",new{}) with{Observation=new ModelObservation(Guid.NewGuid(),"test","truncated",10,1,100,4096){FinishReason="length",ToolCallCount=1}};
  var brain=new CallbackRepairBrain(_=>Task.FromResult(truncated));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"查询帮助");Assert.Equal("failed",(await agent.GetAsync(chat)).Turns.Single().State);Assert.Contains("未完整",(await agent.GetAsync(chat)).Turns.Single().Error);Assert.Equal("length",await f.Sql.ExecuteScalarAsync<string>("SELECT finish_reason FROM model_observations WHERE turn_id=@turn",new{turn}));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results WHERE turn_id=@turn",new{turn}));
 });
 static AgentModelReply RepairCall(string tool,object args)=>new("",new(Guid.NewGuid().ToString(),tool,JsonSerializer.Serialize(args)));
 [PostgreSqlFact]public Task Appended_plan_can_reference_products_created_by_prior_steps()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("list_product_categories",new{})),
   _=>Task.FromResult(RepairCall("prepare_operations",new{steps=CategoryProductSteps("APPEND-P")})),
   messages=>{
    var receipt=RepairReceipt(messages);
    var sku=new{id=(Guid?)null,code="APPEND-SKU",name="新增规格",active=true,isDefault=false,prices=new[]{new{minimum=1,maximum=(int?)null,unitPrice=12.123456m}},values=Array.Empty<object>()};
    var step=new{key="sku",tool="prepare_product_specifications",dependsOn=new[]{"product"},arguments=new{id=new Dictionary<string,string>{{"$ref","product.id"}},specifications=new[]{sku}}};
    return Task.FromResult(RepairCall("prepare_operations",new{appendTo=receipt.GetProperty("outcome").GetProperty("proposalId").GetGuid(),expectedHash=receipt.GetProperty("proposalHash").GetString(),steps=new[]{step}}));
   });
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"分批建立产品及销售规格");var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);Assert.Equal(4,JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps.Count);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code='APPEND-P'"));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var product=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM products WHERE code='APPEND-P'");Assert.Contains(await f.Workspace.SpecificationsAsync(product),s=>s.Code=="APPEND-SKU");
 });
 static JsonElement RepairReceipt(IReadOnlyList<object> messages){var message=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Last(m=>m.GetProperty("role").GetString()=="tool");return JsonDocument.Parse(message.GetProperty("content").GetString()!).RootElement.Clone();}
 sealed class CallbackRepairBrain(params Func<IReadOnlyList<object>,Task<AgentModelReply>>[] calls):IAgentModel
 {
  int index;public string Feedback="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){Feedback=JsonSerializer.Serialize(messages);return index<calls.Length?calls[index++](messages):Task.FromResult(new AgentModelReply("核对结束，请检查实际待确认内容。"));}
 }
}
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Sixty_sku_codes_can_be_updated_without_resending_prices_or_specification_values()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var skus=Enumerable.Range(1,59).Select(i=>new ProductSpecification{ProductId=f.Product,Code="BULK-"+i,Name="规格 "+i,Prices=[new(){UnitPrice=10.123456m+i}],Values=[new(){Name="长度",Number=i,Unit="m"}]}).ToArray();await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,skus);
  var before=await f.Workspace.SpecificationsAsync(product.Id);Assert.Equal(60,before.Count);
  var flow=await PrepareSequence(f,("list_products",new{search="",status="active",page=1}),("get_product",new{id=product.Id,sections=new[]{"specifications"},page=1}),("get_product",new{id=product.Id,sections=new[]{"specifications"},page=2}),("get_product",new{id=product.Id,sections=new[]{"specifications"},page=3}),("prepare_product_specifications",new{id=product.Id,specifications=before.Select(s=>new{id=s.Id,code="IF-"+s.Code}).ToArray()}));
  await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);var after=await f.Workspace.SpecificationsAsync(product.Id);Assert.Equal(60,after.Count);foreach(var old in before){var sku=after.Single(s=>s.Id==old.Id);Assert.Equal("IF-"+old.Code,sku.Code);Assert.Equal(old.Name,sku.Name);Assert.Equal(old.PricesJson,sku.PricesJson);Assert.Equal(old.PriceVersion,sku.PriceVersion);Assert.Equal(old.ValuesJson,sku.ValuesJson);Assert.Equal(old.IsDefault,sku.IsDefault);}
 });
}
