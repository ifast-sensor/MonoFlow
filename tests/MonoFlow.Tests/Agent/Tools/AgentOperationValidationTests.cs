using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Parameter_commit_reuses_saved_references_then_order_succeeds_in_one_turn_and_real_conflict_is_recoverable()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);
  var definition=new ParameterDefinition{CategoryId=p.CategoryId,Key="VOLTAGE",Label="输入电压",Kind="Number",Unit="V",Required=true};await f.Workspace.SaveParameterDefinitionAsync(definition);
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(p.Id));var refreshed=false;var conflict=false;
  object Order()=>new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku.Code,quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=13}}};
  AgentModelReply Commit(IReadOnlyList<object> messages){var receipt=RepairReceipt(messages);Assert.Equal("prepared",receipt.GetProperty("status").GetString());return RepairCall("commit_proposal",new{proposalId=receipt.GetProperty("outcome").GetProperty("proposalId"),expectedHash=receipt.GetProperty("proposalHash"),requireConfirmation=false});}
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("search_customers",new{search="AGENT-C"})),
   _=>Task.FromResult(RepairCall("get_product",new{id=p.Id,sections=new[]{"parameters","specifications"}})),
   _=>Task.FromResult(RepairCall("prepare_product_parameters",new{id=p.Id,values=new[]{new{definitionId=definition.Id,numberValue=24,textValue=(string?)null,boolValue=(bool?)null}}})),
   messages=>Task.FromResult(Commit(messages)),
   messages=>{var receipt=RepairReceipt(messages);Assert.True(receipt.GetProperty("businessSaved").GetBoolean());var output=receipt.GetProperty("results")[0].GetProperty("output");Assert.Equal(p.Code,output.GetProperty("code").GetString());Assert.Equal(sku.Id,output.GetProperty("specifications")[0].GetProperty("id").GetGuid());refreshed=true;return Task.FromResult(RepairCall("prepare_order",Order()));},
   messages=>Task.FromResult(Commit(messages)),
   async messages=>{Assert.True(RepairReceipt(messages).GetProperty("businessSaved").GetBoolean());var product=await f.Workspace.ProductAsync(p.Id);await f.Workspace.SaveParameterValuesAsync(p.Id,product.Version,[new(){DefinitionId=definition.Id,NumberValue=48}]);return RepairCall("prepare_operations",new{steps=new[]{new{key="order",tool="prepare_order",arguments=Order()}}});},
   messages=>{var receipt=RepairReceipt(messages);Assert.Equal("version_conflict",receipt.GetProperty("code").GetString());var context=receipt.GetProperty("context");Assert.Equal("order",context.GetProperty("stepKey").GetString());Assert.Equal("prepare_order",context.GetProperty("tool").GetString());Assert.Equal(p.Id,context.GetProperty("target").GetProperty("id").GetGuid());Assert.Equal("$.steps[0].arguments.lines[0].skuCode",context.GetProperty("target").GetProperty("path").GetString());Assert.True(context.GetProperty("currentVersion").GetInt64()>context.GetProperty("observedVersion").GetInt64());Assert.Contains("不代表本次失败原因",receipt.GetProperty("proposalContextMeaning").GetString());Assert.False(receipt.GetProperty("activeProposal").GetBoolean());conflict=true;return Task.FromResult(RepairCall("get_product",new{id=p.Id,sections=new[]{"parameters","specifications"}}));},
   _=>Task.FromResult(RepairCall("prepare_order",Order())),
   messages=>Task.FromResult(Commit(messages)),
   _=>Task.FromResult(new AgentModelReply("已验证保存与冲突恢复。")));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain,continueAfterCommit:true));var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"将型号共用输入电压改为24V，然后创建订单");
  Assert.True(refreshed,brain.Feedback);Assert.True(conflict,brain.Feedback);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  Assert.Equal(3,(await agent.GetAsync(chat)).Proposals.Count(p=>p.State=="confirmed"));
 });
 [PostgreSqlFact]public Task Batch_required_parameters_report_all_missing_values_and_unvalidated_steps_without_saving()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var p=await f.Workspace.ProductAsync(f.Product);
  foreach(var key in new[]{"CHANNELS","VOLTAGE"})await f.Workspace.SaveParameterDefinitionAsync(new(){CategoryId=p.CategoryId,Key=key,Label=key,Kind="Number",Required=true});
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(p.Id));sku.Values=[new(){Name="CHANNELS",Number=8}];p=await f.Workspace.ProductAsync(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);
  var checkedRequirements=false;var checkedFailure=false;
  object Action(string key)=>new{key,tool="prepare_business_action",arguments=new{kind="order",id=new Dictionary<string,string>{{"$ref","draft.id"}},action="confirm",transition=(string?)null,note="",date=(string?)null,fileId=(string?)null}};
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("search_customers",new{search="AGENT-C"})),
   _=>Task.FromResult(RepairCall("get_product",new{id=p.Id,sections=new[]{"parameters","specifications"}})),
   messages=>{var requirements=RepairReceipt(messages).GetProperty("parameterRequirements");Assert.Equal("product_model",requirements.GetProperty("scope").GetString());Assert.Equal(2,requirements.GetProperty("missing").GetArrayLength());checkedRequirements=true;return Task.FromResult(RepairCall("prepare_operations",new{steps=new object[]{new{key="draft",tool="prepare_order",arguments=new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku.Code,quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=13}}}},Action("confirm"),Action("later")}}));},
   messages=>{var receipt=RepairReceipt(messages);Assert.Equal("required_parameters_missing",receipt.GetProperty("code").GetString());var context=receipt.GetProperty("context");Assert.Equal("confirm",context.GetProperty("stepKey").GetString());Assert.Equal(2,context.GetProperty("missingParameters").GetArrayLength());Assert.Equal("later",Assert.Single(context.GetProperty("unvalidatedSteps").EnumerateArray()).GetString());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());checkedFailure=true;return Task.FromResult(new AgentModelReply("需核对参数定义，无业务保存。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备订单并确认");Assert.True(checkedRequirements,brain.Feedback);Assert.True(checkedFailure,brain.Feedback);Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Empty(await f.Workspace.ParameterValuesAsync(p.Id));
 });
 [PostgreSqlFact]public Task Operation_preflight_reports_all_steps_then_saves_two_orders_with_complete_receipt()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);
  object Ref(string path)=>new Dictionary<string,string>{{"$ref",path}};
  object Service(string key)=>new{key,tool="prepare_product",arguments=new{code="PREFLIGHT-"+key,name="第三方服务"+key,kind="service",categoryId=product.CategoryId,unit="人天",unitPrice=(decimal?)null,description="保存产品共用说明"}};
  object Order(string key,string source)=>new{key,tool="prepare_order",arguments=new{customerCode="AGENT-C",date=BusinessDate.Today,terms="合同条款",discountReason="按用户约定的合同服务价格",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=Ref(source+".specifications.0.code"),quantity=1,unitPrice=100,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null,description="本单服务范围"}}}};
  var valid=JsonSerializer.SerializeToNode(new{steps=new object[]{Service("s1"),Service("s2"),new{key="customer",tool="prepare_customer_update",arguments=new{id=f.Customer,changes=new{accountName="测试账户"}}},Order("o1","s1"),Order("o2","s2")}})!;
  var bad=valid.DeepClone();bad["steps"]![0]!["arguments"]!["unexpected"]=true;
  var customer=bad["steps"]![2]!["arguments"]!.AsObject();customer["accountName"]="错误层级";customer.Remove("changes");
  bad["steps"]![3]!["arguments"]!["description"]=null;
  bad["steps"]![3]!["arguments"]!["lines"]![0]!.AsObject().Remove("discountPercent");
  bad["steps"]![4]!["arguments"]!["lines"]![0]!["discountPercent"]="九折";
  var checkedErrors=false;
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("list_product_categories",new{})),
   _=>Task.FromResult(RepairCall("search_customers",new{search="AGENT-C"})),
   _=>Task.FromResult(RepairCall("get_customer",new{id=f.Customer})),
   _=>Task.FromResult(RepairCall("prepare_operations",bad)),
   async messages=>{
    var receipt=RepairReceipt(messages);Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());
    var issues=receipt.GetProperty("errors").EnumerateArray().ToArray();
    Assert.Equal(new[]{"$.steps[0].arguments.unexpected","$.steps[2].arguments.accountName","$.steps[3].arguments.description","$.steps[3].arguments.lines[0].discountPercent","$.steps[4].arguments.lines[0].discountPercent"},issues.Select(e=>e.GetProperty("path").GetString()));
    Assert.Contains("changes.accountName",issues[1].GetProperty("expected").GetString());Assert.Contains("lines[i].description",issues[2].GetProperty("expected").GetString());
    Assert.False(receipt.GetProperty("businessSaved").GetBoolean());
    Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
    Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_proposals"));checkedErrors=true;
    return RepairCall("prepare_operations",valid);
   });
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");
  await agent.SendAsync(chat,Guid.NewGuid(),"按已明确的价格创建两个未定价服务型号，更新客户账户并创建两张订单");
  Assert.True(checkedErrors);var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("confirmed",proposal.State);
  var receipt=JsonSerializer.Deserialize<JsonElement>((await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE tool='commit_proposal' ORDER BY observed_at DESC LIMIT 1"))!);
  var results=receipt.GetProperty("results").EnumerateArray().ToArray();Assert.Equal(5,results.Length);
  foreach(var row in results.Where(r=>r.GetProperty("kind").GetString()=="order")){
   var id=row.GetProperty("resultId").GetGuid();Assert.Equal("confirmed",row.GetProperty("operationState").GetString());
   Assert.Equal(await f.Sql.ExecuteScalarAsync<string>("SELECT number FROM orders WHERE id=@id",new{id}),row.GetProperty("number").GetString());
  }
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var ids=(await f.Sql.QueryAsync<Guid>("SELECT id FROM products WHERE code LIKE 'PREFLIGHT-%'")).ToArray();Assert.Equal(2,ids.Length);
  foreach(var id in ids){var saved=await f.Workspace.ProductAsync(id);Assert.Equal("保存产品共用说明",saved.Description);Assert.Empty(saved.DefaultSkuPrices??[]);}
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
}
