using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Operation_defaults_match_full_steps_and_preserve_sequential_sku_versions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var original=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  object Ref(string key)=>new Dictionary<string,string>{{"$ref",key}};
  var first=new{key="first",arguments=new{id=(object)f.Product,specifications=new[]{new{id=original.Id,name="中间名称"}}}};
  var second=new{key="second",arguments=new{id=Ref("first.id"),specifications=new[]{new{id=original.Id,name="最终名称"}}}};
  var full=new{steps=new object[]{
   new{first.key,tool="prepare_product_specifications",dependsOn=Array.Empty<string>(),first.arguments},
   new{second.key,tool="prepare_product_specifications",dependsOn=new[]{"first"},second.arguments}
  }};
  var compact=new{tool="prepare_product_specifications",steps=new object[]{first,second}};
  async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal)> Prepare(object input)=>await PrepareSequence(f,("search_sales_skus",new{search="",code=original.Code,page=1,includePrices=false}),("prepare_operations",input));
  var before=await Prepare(full);var after=await Prepare(compact);
  var expected=JsonSerializer.Deserialize<AgentOperationsPlan>(before.Proposal.PayloadJson)!;
  var actual=JsonSerializer.Deserialize<AgentOperationsPlan>(after.Proposal.PayloadJson)!;
  Assert.Equal(2,actual.Steps.Count);
  for(var i=0;i<actual.Steps.Count;i++){
   Assert.Equal(expected.Steps[i].Key,actual.Steps[i].Key);Assert.Equal(expected.Steps[i].Tool,actual.Steps[i].Tool);
   Assert.Equal(expected.Steps[i].DependsOn,actual.Steps[i].DependsOn);Assert.Equal(expected.Steps[i].Proposal.PayloadJson,actual.Steps[i].Proposal.PayloadJson);
  }
  Assert.Equal(original.Name,Assert.Single(await f.Workspace.SpecificationsAsync(f.Product)).Name);
  await after.Agent.ConfirmAsync(after.Chat,after.Proposal.Id,after.Proposal.Hash);
  var saved=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  Assert.Equal("最终名称",saved.Name);Assert.Equal(original.Version+2,saved.Version);Assert.Equal(original.ValuesJson,saved.ValuesJson);Assert.Equal(original.PricesJson,saved.PricesJson);
 });

 [PostgreSqlFact]public Task Operation_defaults_allow_mixed_tools_with_inferred_and_explicit_dependencies()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var input=new{tool="prepare_customer",steps=new object[]{
   new{key="customer",arguments=new{code="DEFAULT-C1",name="公共工具客户一"}},
   new{key="order",tool="prepare_order",arguments=new{customerCode=new Dictionary<string,string>{{"$ref","customer.code"}},date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}},
   new{key="another",dependsOn=new[]{"order"},arguments=new{code="DEFAULT-C2",name="公共工具客户二"}}
  }};
  var flow=await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("prepare_operations",input));
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(flow.Proposal.PayloadJson)!;
  Assert.Equal(new[]{"customer","order","another"},plan.Steps.Select(s=>s.Key));
  Assert.Equal(new[]{"prepare_customer","prepare_order","prepare_customer"},plan.Steps.Select(s=>s.Tool));
  Assert.Empty(plan.Steps[0].DependsOn);Assert.Equal(new[]{"customer"},plan.Steps[1].DependsOn);Assert.Equal(new[]{"order"},plan.Steps[2].DependsOn);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE code IN ('DEFAULT-C1','DEFAULT-C2')"));
  Assert.Equal("DEFAULT-C1",await f.Sql.ExecuteScalarAsync<string>("SELECT c.code FROM orders o JOIN customers c ON c.id=o.customer_id"));
 });

 [PostgreSqlFact]public Task Operation_defaults_append_references_prior_steps_without_inheriting_prior_default()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);Guid proposalId=default;string hash="";
  var amend=new{key="amend",arguments=new{id=new Dictionary<string,string>{{"$ref","customer.id"}},changes=new{shortName="追加简称"}}};
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("prepare_operations",new{tool="prepare_customer",steps=new[]{new{key="customer",arguments=new{code="APPEND-DEFAULT",name="追加公共工具客户"}}}})),
   messages=>{var receipt=RepairReceipt(messages);proposalId=receipt.GetProperty("outcome").GetProperty("proposalId").GetGuid();hash=receipt.GetProperty("proposalHash").GetString()!;return Task.FromResult(RepairCall("prepare_operations",new{appendTo=proposalId,expectedHash=hash,steps=new[]{amend}}));},
   messages=>{
    var receipt=RepairReceipt(messages);Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());Assert.Equal("$.steps[0].tool",receipt.GetProperty("path").GetString());Assert.Equal(hash,receipt.GetProperty("proposalHash").GetString());Assert.False(receipt.GetProperty("proposalChanged").GetBoolean());
    return Task.FromResult(RepairCall("prepare_operations",new{tool="prepare_customer_update",appendTo=proposalId,expectedHash=hash,steps=new[]{amend}}));
   });
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备并追加客户资料");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal(proposalId,proposal.Id);Assert.NotEqual(hash,proposal.Hash);
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!;
  Assert.Equal(new[]{"prepare_customer","prepare_customer_update"},plan.Steps.Select(s=>s.Tool));Assert.Equal(new[]{"customer"},plan.Steps[1].DependsOn);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE code='APPEND-DEFAULT'"));
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,hash));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.Equal("追加简称",await f.Sql.ExecuteScalarAsync<string>("SELECT short_name FROM customers WHERE code='APPEND-DEFAULT'"));
 });

 [PostgreSqlFact]public Task Operation_defaults_reject_invalid_shapes_and_forward_references_without_partial_previews()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var fault in new[]{"missing-tool","null-default","null-tool","null-dependencies","future-dependency","duplicate-dependency","future-reference","self-reference","duplicate-key","unknown-field","missing-key","nested-operations"}){
   var input=JsonSerializer.SerializeToNode(new{tool="prepare_customer",steps=new[]{new{key="first",arguments=new{code="DEFAULT-FAIL-1",name="不能留下的客户一"}},new{key="second",arguments=new{code="DEFAULT-FAIL-2",name="不能留下的客户二"}}}})!.AsObject();
   var first=input["steps"]![0]!.AsObject();var second=input["steps"]![1]!.AsObject();var expected="";
   switch(fault){
    case "missing-tool":input.Remove("tool");first["tool"]="prepare_customer";expected="$.steps[1].tool";break;
    case "null-default":input["tool"]=null;expected="$.tool";break;
    case "null-tool":second["tool"]=null;expected="$.steps[1].tool";break;
    case "null-dependencies":second["dependsOn"]=null;expected="$.steps[1].dependsOn";break;
    case "future-dependency":second["dependsOn"]=new JsonArray("future");expected="$.steps[1].dependsOn";break;
    case "duplicate-dependency":second["dependsOn"]=new JsonArray("first","first");expected="$.steps[1].dependsOn";break;
    case "future-reference":case "self-reference":second["arguments"]!["name"]=new JsonObject{["$ref"]=(fault=="self-reference"?"second":"future")+".code"};expected="$.steps[1].arguments.name";break;
    case "duplicate-key":second["key"]="first";expected="$.steps[1].key";break;
    case "unknown-field":second["unexpected"]=true;expected="$.steps[1].unexpected";break;
    case "missing-key":second.Remove("key");expected="$.steps[1].key";break;
    case "nested-operations":second["tool"]="prepare_operations";break;
   }
   JsonElement failure=default;
   var brain=new CallbackRepairBrain(_=>Task.FromResult(RepairCall("prepare_operations",input)),messages=>{failure=RepairReceipt(messages);return Task.FromResult(Final("核对失败，未保存。"));});
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备组合操作");
   Assert.Empty((await agent.GetAsync(chat)).Proposals);
   if(fault=="nested-operations")Assert.Equal("operation_not_authorized",failure.GetProperty("code").GetString());
   else{Assert.Equal("invalid_arguments",failure.GetProperty("status").GetString());Assert.Equal(expected,failure.GetProperty("path").GetString());}
   Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));
  }
 });

 [PostgreSqlFact]public Task Operation_defaults_recheck_permissions_for_shared_and_overridden_tools()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var user=await GroupUser(f,"default-tool-user",[new("customer.view",DataScope.All),new("customer.write",DataScope.All)]);
  foreach(var atRoot in new[]{true,false}){
   var input=new{tool=atRoot?"prepare_product":"prepare_customer",steps=new[]{new{key="item",tool=atRoot?"prepare_customer":"prepare_product",arguments=new{name="不应新建"}}}};
   JsonElement failure=default;var brain=new CallbackRepairBrain(_=>Task.FromResult(RepairCall("prepare_operations",input)),messages=>{failure=RepairReceipt(messages);return Task.FromResult(Final("权限不足。"));});
   var agent=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备资料");
   Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Equal("operation_not_authorized",failure.GetProperty("code").GetString());
   Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));
  }
 });

 [PostgreSqlFact]public Task Operation_defaults_roll_back_earlier_saves_when_later_version_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var first=await f.Workspace.CustomerAsync(f.Customer);var second=new Customer{Code="DEFAULT-ROLLBACK",Name="第二个客户"};await f.Workspace.SaveCustomerAsync(second);
  var input=new{tool="prepare_customer_update",steps=new[]{new{key="first",arguments=new{id=first.Id,changes=new{shortName="批量修改一"}}},new{key="second",arguments=new{id=second.Id,changes=new{shortName="批量修改二"}}}}};
  var flow=await PrepareSequence(f,("search_customers",new{search=first.Code}),("get_customer",new{id=first.Id}),("search_customers",new{search=second.Code}),("get_customer",new{id=second.Id}),("prepare_operations",input));
  second=await f.Workspace.CustomerAsync(second.Id);second.ShortName="人工修改";await f.Workspace.SaveCustomerAsync(second);
  await Assert.ThrowsAsync<RuleViolation>(()=>flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash));
  Assert.Equal(first.ShortName,(await f.Workspace.CustomerAsync(first.Id)).ShortName);Assert.Equal("人工修改",(await f.Workspace.CustomerAsync(second.Id)).ShortName);
 });

 [Fact]public void Composite_fingerprint_allows_in_plan_versions_but_keeps_external_sources_exact()
 {
  var inPlan=Guid.NewGuid();var external=Guid.NewGuid();var planSet=new HashSet<Guid>{inPlan};
  var prepared=JsonSerializer.Serialize(new{OrderId=inPlan,OrderVersion=3,CustomerId=external,CustomerVersion=5});
  var replayed=JsonSerializer.Serialize(new{OrderId=inPlan,OrderVersion=4,CustomerId=external,CustomerVersion=6});
  Assert.NotEqual(AgentService.OperationPreviewFingerprint(prepared,planSet),AgentService.OperationPreviewFingerprint(replayed,planSet));
  var allInPlan=new HashSet<Guid>{inPlan,external};
  Assert.Equal(AgentService.OperationPreviewFingerprint(prepared,allInPlan),AgentService.OperationPreviewFingerprint(replayed,allInPlan));
  Assert.Contains(AgentService.PreviewDifferences(prepared,replayed,planSet),difference=>difference.Contains("CustomerVersion"));
  var flowPrepared=JsonSerializer.Serialize(new{Id=inPlan,FlowVersion=3});var flowReplayed=JsonSerializer.Serialize(new{Id=inPlan,FlowVersion=4});
  Assert.Equal(AgentService.OperationPreviewFingerprint(flowPrepared,planSet),AgentService.OperationPreviewFingerprint(flowReplayed,planSet));
  Assert.NotEqual(AgentService.OperationPreviewFingerprint(JsonSerializer.Serialize(new{Id=external,FlowVersion=3}),planSet),AgentService.OperationPreviewFingerprint(JsonSerializer.Serialize(new{Id=external,FlowVersion=4}),planSet));
  Assert.Equal(AgentService.OperationPreviewFingerprint(JsonSerializer.Serialize(new{Id=inPlan,Version=2}),planSet),AgentService.OperationPreviewFingerprint(JsonSerializer.Serialize(new{Id=inPlan,Version=3}),planSet));
 }

 [PostgreSqlFact]public Task Operation_precheck_reports_the_conflicting_step_and_does_not_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var first=await f.Workspace.CustomerAsync(f.Customer);var second=new Customer{Code="PRECHECK-2",Name="第二个客户"};await f.Workspace.SaveCustomerAsync(second);
  var input=new{tool="prepare_customer_update",steps=new[]{new{key="first",arguments=new{id=first.Id,changes=new{shortName="预检修改一"}}},new{key="second",arguments=new{id=second.Id,changes=new{shortName="预检修改二"}}}}};
  var flow=await PrepareSequence(f,("search_customers",new{search=first.Code}),("get_customer",new{id=first.Id}),("search_customers",new{search=second.Code}),("get_customer",new{id=second.Id}),("prepare_operations",input));
  var ready=await flow.Agent.PrecheckOperationsAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);
  Assert.True(ready.Ready,ready.Message);Assert.Equal(new[]{"first","second"},ready.Steps.Select(s=>s.Key));Assert.All(ready.Steps,s=>Assert.Equal("ready",s.Status));
  Assert.NotEqual("预检修改一",(await f.Workspace.CustomerAsync(first.Id)).ShortName);
  second=await f.Workspace.CustomerAsync(second.Id);second.ShortName="人工修改";await f.Workspace.SaveCustomerAsync(second);
  var conflict=await flow.Agent.PrecheckOperationsAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);
  Assert.False(conflict.Ready);Assert.Contains(conflict.Code,new[]{"operation_conflict","version_conflict"});
  var failed=Assert.Single(conflict.Steps,s=>s.Status=="conflict");Assert.Equal("second",failed.Key);Assert.Equal("prepare_customer_update",failed.Tool);Assert.False(string.IsNullOrWhiteSpace(failed.Message));
  Assert.NotEqual("预检修改一",(await f.Workspace.CustomerAsync(first.Id)).ShortName);
  await Assert.ThrowsAsync<RuleViolation>(()=>flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash));
  var view=await flow.Agent.GetAsync(flow.Chat);var confirmTurn=view.Turns.Last(t=>t.ContinuationProposalId==flow.Proposal.Id);
  var actor=await f.Workspace.MeAsync();var receipt=JsonSerializer.Deserialize<JsonElement>((await f.Db.RunAsync(db=>db.AgentToolResultsAsync(actor,confirmTurn.Id,true))).Single(r=>r.Tool=="commit_proposal").Result);
  Assert.Equal("blocked",receipt.GetProperty("status").GetString());Assert.Contains(receipt.GetProperty("code").GetString(),new[]{"operation_conflict","version_conflict"});
  var context=receipt.GetProperty("context");Assert.Equal("second",context.GetProperty("stepKey").GetString());Assert.Equal("prepare_customer_update",context.GetProperty("tool").GetString());
  Assert.Equal("superseded",(await flow.Agent.GetAsync(flow.Chat)).Proposals.Single(p=>p.Id==flow.Proposal.Id).State);
  Assert.NotEqual("预检修改一",(await f.Workspace.CustomerAsync(first.Id)).ShortName);
 });
 [PostgreSqlFact]public Task Operation_recheck_runs_the_model_only_on_conflict_and_carries_the_conflicting_step()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var first=await f.Workspace.CustomerAsync(f.Customer);var second=new Customer{Code="RECHECK-2",Name="第二个客户"};await f.Workspace.SaveCustomerAsync(second);
  var input=new{tool="prepare_customer_update",steps=new[]{new{key="first",arguments=new{id=first.Id,changes=new{shortName="重核修改一"}}},new{key="second",arguments=new{id=second.Id,changes=new{shortName="重核修改二"}}}}};
  var flow=await PrepareSequence(f,("search_customers",new{search=first.Code}),("get_customer",new{id=first.Id}),("search_customers",new{search=second.Code}),("get_customer",new{id=second.Id}),("prepare_operations",input));
  var cleanModel=new CapturingAgentModel();var cleanAgent=new AgentService(new FixedUser(f.User),f.Db,cleanModel);var turns=(await cleanAgent.GetAsync(flow.Chat)).Turns.Count;
  var ready=await cleanAgent.RecheckOperationsAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);
  Assert.True(ready.Ready,ready.Message);Assert.Equal(0,cleanModel.Calls);Assert.Equal(turns,(await cleanAgent.GetAsync(flow.Chat)).Turns.Count);
  second=await f.Workspace.CustomerAsync(second.Id);second.ShortName="人工修改";await f.Workspace.SaveCustomerAsync(second);
  var captureModel=new CapturingAgentModel();var captureAgent=new AgentService(new FixedUser(f.User),f.Db,captureModel);
  var conflict=await captureAgent.RecheckOperationsAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);
  Assert.False(conflict.Ready);Assert.Equal(1,captureModel.Calls);
  using var payload=JsonDocument.Parse(captureModel.Payload);var notice=Assert.Single(payload.RootElement.EnumerateArray().Select(e=>e.TryGetProperty("content",out var c)&&c.ValueKind==JsonValueKind.String?c.GetString()??"":JsonSerializer.Serialize(c)),c=>c.Contains("组合提案重新核对预检"));
  Assert.Contains("stepKey",notice);Assert.Contains("second",notice);Assert.Contains("prepare_customer_update",notice);Assert.Contains("differences",notice);Assert.Contains("replaceProposalId",notice);Assert.Contains(flow.Proposal.Hash,notice);
  var view=await captureAgent.GetAsync(flow.Chat);Assert.Equal(turns+1,view.Turns.Count);Assert.Equal("pending",view.Proposals.Single(p=>p.Id==flow.Proposal.Id).State);
  Assert.NotEqual("重核修改一",(await f.Workspace.CustomerAsync(first.Id)).ShortName);Assert.Equal("人工修改",(await f.Workspace.CustomerAsync(second.Id)).ShortName);
 });
 sealed class CapturingAgentModel:IAgentModel
 {
  public int Calls;public string Payload="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {Calls++;Payload=JsonSerializer.Serialize(messages);return Task.FromResult(new AgentModelReply("已按预检差异核对，未修改提案。"));}
 }
}
