using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static AgentModelReply FluencyCall(string tool,object args)=>new("",new(Guid.NewGuid().ToString(),tool,JsonSerializer.Serialize(args)));
 static object FluencyOrder(string? sku,string? product=null)=>new{customerCode="AGENT-C",date=MonoFlow.Domain.BusinessDate.Today,terms="",discountReason=(string?)null,negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku,productCode=product,quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}};

 [PostgreSqlFact]public Task Fluency_optional_null_selectors_and_generated_codes_prepare_without_missing_input()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  foreach(var input in new[]{FluencyOrder(sku.Code),FluencyOrder(null,"AGENT-P")}){
   var flow=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_order",input));
   Assert.Equal("pending",flow.Proposal.State);
  }
  var p=await f.Workspace.ProductAsync(f.Product);
  var generated=await PrepareSequence(f,("list_product_categories",new{}),("prepare_product",new{code=(string?)null,skuCode=(string?)null,name="可空自动编码",categoryId=p.CategoryId,unit="台",unitPrice=(decimal?)null}));
  var preview=JsonSerializer.Deserialize<SalesProductPreview>(generated.Proposal.PreviewJson)!;Assert.StartsWith("P-",preview.Code);Assert.StartsWith("SKU-",preview.SkuCode);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));
 });

 [PostgreSqlFact]public Task Fluency_unknown_sku_returns_step_path_and_model_can_correct_atomic_plan()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  object Plan(string code)=>new{steps=new object[]{new{key="customer",tool="prepare_customer",dependsOn=Array.Empty<string>(),arguments=new{name="预览客户"}},new{key="order",tool="prepare_order",dependsOn=Array.Empty<string>(),arguments=FluencyOrder(code)}}};
  var brain=new ReplyCheckBrain([NativeCalls(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1})),FluencyCall("prepare_operations",Plan("NOT-A-SKU")),FluencyCall("prepare_operations",Plan(sku.Code)),Final("已准备，请确认。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备组合");
  var failure=JsonDocument.Parse(Content(brain.Requests[2][^1])).RootElement;Assert.Equal("reference_not_in_results",failure.GetProperty("error").GetString());Assert.Equal("$.steps[1].arguments.lines[0].skuCode",failure.GetProperty("path").GetString());Assert.Equal("order",failure.GetProperty("context").GetProperty("stepKey").GetString());Assert.Equal(sku.Code,Assert.Single(failure.GetProperty("context").GetProperty("details").GetProperty("candidates").EnumerateArray()).GetProperty("code").GetString());
  var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var proposal=Assert.Single(view.Proposals);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });

 [PostgreSqlFact]public Task Fluency_adjacent_turn_receipts_allow_preparation_without_requery_but_other_chat_does_not()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  var brain=new ReplyCheckBrain([NativeCalls(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1})),Final("已查到。"),FluencyCall("prepare_order",FluencyOrder(sku.Code)),Final("待确认。"),FluencyCall("prepare_order",FluencyOrder(sku.Code)),Final("还缺查询依据。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查询");await agent.SendAsync(chat,Guid.NewGuid(),"就用这些准备");
  var view=await agent.GetAsync(chat);Assert.Single(view.Proposals);Assert.Equal(4,brain.Requests.Count);Assert.Contains(brain.Requests[2],m=>m.GetProperty("role").GetString()=="tool");Assert.Contains(sku.Code,JsonSerializer.Serialize(brain.Requests[2]));
  var other=await agent.CreateAsync();await agent.SendAsync(other,Guid.NewGuid(),"准备");Assert.Empty((await agent.GetAsync(other)).Proposals);Assert.Contains("reference_not_in_results",Content(brain.Requests[5][^1]));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });

 [PostgreSqlFact]public Task Fluency_reused_versions_reject_changed_data_and_fresh_lookup_recovers()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  var brain=new ReplyCheckBrain([NativeCalls(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1})),Final("已查到。"),FluencyCall("prepare_order",FluencyOrder(sku.Code)),FluencyCall("search_customers",new{search="AGENT-C"}),FluencyCall("prepare_order",FluencyOrder(sku.Code)),Final("已重新核对，待确认。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查询");
  var customer=await f.Workspace.CustomerAsync(f.Customer);customer.ShortName="人工修改";await f.Workspace.SaveCustomerAsync(customer);await agent.SendAsync(chat,Guid.NewGuid(),"准备");
  Assert.Contains("version_conflict",Content(brain.Requests[3][^1]));Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });

 [PostgreSqlFact]public Task Fluency_plain_answer_is_submitted_by_model_without_regenerating_text()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var answer="这是已经完整生成的答复。";
  var brain=new ReplyCheckBrain([new(answer)]);var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"解释一下");
  Assert.Single(brain.Requests);Assert.Equal(answer,(await agent.GetAsync(chat)).Turns.Single().Answer);Assert.Empty((await agent.GetAsync(chat)).Proposals);
 });

 [Fact]public void Query_compaction_retains_prices_and_precise_readback_including_product_details()
 {
  var rows=Enumerable.Range(0,8).Select(i=>new{id=i,description=new string('x',2000),prices=new[]{new{minimum=1,unitPrice=123.45m}}}).ToArray();
  var raw=JsonSerializer.Serialize(new{items=rows,total=8});var turn=Guid.NewGuid();
  var projected=AgentToolResultProjection.Reduce(raw,turn,3);using var json=JsonDocument.Parse(projected);var compact=json.RootElement;
  Assert.Equal(8,compact.GetProperty("items").GetArrayLength());Assert.True(compact.GetProperty("fieldsShortened").GetBoolean());Assert.False(compact.GetProperty("resultTruncated").GetBoolean());Assert.Equal(turn,compact.GetProperty("readback").GetProperty("turnId").GetGuid());Assert.Equal(3,compact.GetProperty("readback").GetProperty("round").GetInt32());Assert.Equal(123.45m,compact.GetProperty("items")[0].GetProperty("prices")[0].GetProperty("unitPrice").GetDecimal());Assert.True(projected.Length<raw.Length);
 }
 [PostgreSqlFact]public Task Failed_eleven_step_group_can_be_locally_repaired_without_resubmitting_the_whole_plan()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();const string marker="LOCAL-REPAIR-MARKER";
  var steps=Enumerable.Range(1,10).Select(i=>(object)new{key="c"+i,tool="prepare_customer",dependsOn=Array.Empty<string>(),arguments=(object)new{name=marker+"客户"+i}}).Append(new{key="order",tool="prepare_order",dependsOn=Array.Empty<string>(),arguments=(object)FluencyOrder("NOT-A-SKU")}).ToArray();
  var brain=new RepairFlowBrain(steps,sku.Code);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备十位客户和一张订单");
  var afterFailure=JsonSerializer.Serialize(brain.Requests[2]);Assert.DoesNotContain(marker,afterFailure);Assert.Contains("repairOf",afterFailure);Assert.Contains("contextOmitted",afterFailure);
  var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!;Assert.Equal(11,plan.Steps.Count);Assert.Equal(10,plan.Steps.Count(s=>s.Key.StartsWith('c')));Assert.Equal("order",plan.Steps[^1].Key);Assert.Contains(sku.Code,plan.Steps[^1].Proposal.PreviewJson);Assert.DoesNotContain("NOT-A-SKU",plan.Steps[^1].Proposal.PreviewJson);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var actor=await f.Workspace.MeAsync();var receipts=await f.Db.RunAsync(db=>db.AgentToolResultsAsync(actor,view.Turns.Single().Id,true));var failed=receipts.Single(r=>r.Tool=="prepare_operations"&&r.Result.Contains("\"repairOf\""));Assert.Contains("NOT-A-SKU",failed.Arguments);
  using var receipt=JsonDocument.Parse(failed.Result);var repair=receipt.RootElement.GetProperty("repairOf");Assert.Equal(10,repair.GetProperty("stepIndex").GetInt32());Assert.Equal("order",repair.GetProperty("stepKey").GetString());Assert.Equal("/lines/0/skuCode",repair.GetProperty("path").GetString());
 });
 [PostgreSqlFact]public Task Chained_local_repairs_replay_earlier_changes_and_keep_the_original_group()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  var steps=new object[]{new{key="customer",tool="prepare_customer",dependsOn=Array.Empty<string>(),arguments=new{name="连续修正客户"}},new{key="order",tool="prepare_order",dependsOn=Array.Empty<string>(),arguments=FluencyOrder("NOT-A-SKU")}};
  var brain=new ChainedRepairBrain(steps,sku.Code);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"连续修正组合");
  var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var proposal=Assert.Single(view.Proposals);var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!;Assert.Equal(2,plan.Steps.Count);
  var order=JsonSerializer.Deserialize<OrderDraft>(plan.Steps[^1].Proposal.PayloadJson)!;Assert.Equal(1,order.Lines.Single().Quantity);Assert.Equal(sku.Id,order.Lines.Single().SpecificationId);Assert.Contains(sku.Code,plan.Steps[^1].Proposal.PreviewJson);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var actor=await f.Workspace.MeAsync();var receipts=await f.Db.RunAsync(db=>db.AgentToolResultsAsync(actor,view.Turns.Single().Id,true));var failures=receipts.Where(r=>r.Tool=="prepare_operations"&&r.Result.Contains("\"repairOf\"")).ToArray();Assert.Equal(2,failures.Length);Assert.Contains(failures,r=>JsonDocument.Parse(r.Result).RootElement.GetProperty("repairOf").GetProperty("path").GetString()=="/lines/0/quantity");
 });
 [PostgreSqlFact]public Task Historical_repair_can_remove_an_unknown_field_but_rechecks_revoked_source_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var steps=new[]{new{key="customer",tool="prepare_customer",arguments=new Dictionary<string,string>{{"name","修正回执客户"},{"unexpected.field/test","误填"}}}};
  var original=new ReplyCheckBrain([FluencyCall("search_sales_skus",new{search="AGENT-P",page=1,includePrices=true}),FluencyCall("prepare_operations",new{steps}),Final("待核对")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(original));
  var chat=await agent.CreateAsync();var source=Guid.NewGuid();await agent.SendAsync(chat,source,"核对价格并准备客户");
  static JsonElement LastReceipt(ReplyCheckBrain brain)=>JsonSerializer.Deserialize<JsonElement>(Content(brain.Requests.Last().Last(m=>m.GetProperty("role").GetString()=="tool")));
  var repair=LastReceipt(original).GetProperty("repairOf");
  var path=repair.GetProperty("path").GetString();
  Assert.Equal("/unexpected.field~1test",path);
  Assert.Contains("remove=true",repair.GetProperty("reason").GetString());
  var nullChange=new{stepKey="customer",path,value=(string?)null};
  var intermediate=new ReplyCheckBrain([FluencyCall("prepare_operations",new{repairOf=repair,changes=new[]{nullChange}}),Final("字段仍需移除")]);
  var intermediateTurn=Guid.NewGuid();
  await new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(intermediate)).SendAsync(chat,intermediateTurn,"核对字段");
  repair=LastReceipt(intermediate).GetProperty("repairOf");
  Assert.Equal(path,repair.GetProperty("path").GetString());
  Assert.Equal(intermediateTurn,repair.GetProperty("turnId").GetGuid());
  var changes=new[]{new{stepKey="customer",path,remove=true}};
  async Task<AgentConversationView> Replay(){
   var brain=new ReplyCheckBrain([FluencyCall("prepare_operations",new{repairOf=repair,changes}),Final("已核对")]);
   var replay=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
   await replay.SendAsync(chat,Guid.NewGuid(),"移除多填字段并重新预演");
   return await replay.GetAsync(chat);
  }
  var allowed=await Replay();
  Assert.Single(allowed.Proposals,p=>p.State=="pending");
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.price.read'");
  var denied=await Replay();
  Assert.True(denied.Turns.Single(t=>t.Id==source).ContentRestricted);
  var latest=denied.Turns.Last();var actor=await f.Workspace.MeAsync();
  var receipts=await f.Db.RunAsync(db=>db.AgentToolResultsAsync(actor,latest.Id,true));
  var rejection=Assert.Single(receipts,r=>r.Tool=="prepare_operations");
  Assert.Equal("repair_not_found",JsonSerializer.Deserialize<JsonElement>(rejection.Result).GetProperty("code").GetString());
  Assert.DoesNotContain(denied.Proposals,p=>p.TurnId==latest.Id);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));
 });
 [PostgreSqlFact]public Task Unlocatable_repair_reference_is_rejected_without_touching_business_data()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  var steps=new object[]{new{key="customer",tool="prepare_customer",arguments=new{name="无法定位客户"}},new{key="order",tool="prepare_order",arguments=FluencyOrder("NOT-A-SKU")}};
  var brain=new ReplyCheckBrain([NativeCalls(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1})),FluencyCall("prepare_operations",new{steps}),FluencyCall("prepare_operations",new{repairOf=new{turnId=Guid.NewGuid(),round=1,stepIndex=1,stepKey="order",path="/lines/0/skuCode"},changes=new[]{new{stepKey="order",path="/lines/0/skuCode",value=sku.Code}}}),Final("回执无法定位，未修改业务数据。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"尝试修正组合");
  var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Empty(view.Proposals);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var actor=await f.Workspace.MeAsync();var receipts=await f.Db.RunAsync(db=>db.AgentToolResultsAsync(actor,view.Turns.Single().Id,true));Assert.Contains(receipts,r=>r.Tool=="prepare_operations"&&r.Result.Contains("\"code\":\"repair_not_found\""));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_proposals"));
 });
 static AgentModelReply RepairFromReceipt(IReadOnlyList<object> messages,params object[] changes)
 {
  var last=JsonSerializer.SerializeToElement(messages).EnumerateArray().Last(m=>m.GetProperty("role").GetString()=="tool");using var result=JsonDocument.Parse(Content(last));var repair=result.RootElement.GetProperty("repairOf").Clone();
  return FluencyCall("prepare_operations",new{repairOf=repair,changes});
 }
 sealed class RepairFlowBrain(object[] steps,string sku):IAgentModel
 {
  int calls;public List<JsonElement[]> Requests=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Requests.Add(JsonSerializer.SerializeToElement(messages).EnumerateArray().Select(m=>m.Clone()).ToArray());
   return Task.FromResult(calls++ switch{
    0=>NativeCalls(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1})),
    1=>FluencyCall("prepare_operations",new{steps}),
    2=>RepairFromReceipt(messages,new{stepKey="order",path="/lines/0/skuCode",value=sku}),
    _=>Final("已按失败回执局部修正整组，请确认。")
   });
  }
 }
 sealed class ChainedRepairBrain(object[] steps,string sku):IAgentModel
 {
  const string patchMarker="REPAIR-VALUE-ONLY-IN-RECEIPT";
  int calls;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(calls==3){
    var request=JsonSerializer.Serialize(messages);
    Assert.DoesNotContain(patchMarker,request);
    Assert.Contains("/name",request);
    Assert.Contains("repairOf",request);
   }
   return Task.FromResult(calls++ switch{
    0=>NativeCalls(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1})),
    1=>FluencyCall("prepare_operations",new{steps}),
    2=>RepairFromReceipt(messages,new{stepKey="order",path="/lines/0/skuCode",value=sku},new{stepKey="customer",path="/name",value=patchMarker},new{stepKey="order",path="/lines/0/quantity",value="two"}),
    3=>RepairFromReceipt(messages,new{stepKey="order",path="/lines/0/quantity",value=1}),
    _=>Final("已连续按回执修正，请确认。")
   });
  }
 }
}
