using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static AgentModelReply ReadCall(string tool,object arguments)=>new("",new(Guid.NewGuid().ToString(),tool,JsonSerializer.Serialize(arguments)));
 static JsonElement LatestResult(ReplyCheckBrain brain,int request)=>JsonSerializer.Deserialize<JsonElement>(Content(brain.Requests[request].Last(m=>m.GetProperty("role").GetString()=="tool")));

 static JsonElement[] NativeResults(ReplyCheckBrain brain,int request)
 {
  var messages=brain.Requests[request];var calls=messages.Last(m=>m.TryGetProperty("tool_calls",out _)).GetProperty("tool_calls").EnumerateArray().Select(c=>c.GetProperty("id").GetString()).ToArray();
  return calls.Select(id=>JsonDocument.Parse(Content(messages.Last(m=>m.TryGetProperty("tool_call_id",out var key)&&key.GetString()==id))).RootElement.Clone()).ToArray();
 }
 [PostgreSqlFact]public Task Reference_feedback_reports_exact_rejected_id_and_same_type_candidates_without_selecting_them()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);
  var brain=new ReplyCheckBrain([
   NativeCalls(("search_orders",new{search="",page=1}),("search_quotations",new{search="",page=1})),
   ReadCall("get_order",new{id=ids.Quote}),ReadCall("search_orders",new{search="",page=1}),
   ReadCall("get_order",new{id=ids.Quote}),ReadCall("get_order",new{id=ids.Quote}),ReadCall("get_order",new{id=ids.Quote}),
   ReadCall("get_order",new{id=ids.Order}),Final("已自行选择正确的订单并读取明细。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对订单");var view=await agent.GetAsync(chat);
  var turn=Assert.Single(view.Turns);Assert.True(turn.State=="ready",turn.Error);Assert.Empty(view.Proposals);Assert.DoesNotContain(view.Events,e=>e.Kind=="proposal");
  var failures=new[]{2,4,5,6}.Select(i=>LatestResult(brain,i)).ToArray();Assert.Equal(4,failures.Length);
  foreach(var result in failures){Assert.Equal("blocked",result.GetProperty("status").GetString());Assert.False(result.TryGetProperty("detail",out _));}
  Assert.Contains("get_order",brain.Tools[6]);Assert.Equal(ids.Order,LatestResult(brain,7).GetProperty("detail").GetProperty("summary").GetProperty("id").GetGuid());
 });

 [PostgreSqlFact]public Task Native_parallel_document_searches_and_details_merge_all_references_without_business_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);
   var brain=new ReplyCheckBrain([
    NativeCalls(("search_orders",new{search="",page=1}),("search_quotations",new{search="",page=1}),("search_contracts",new{search="",page=1}),("search_shipments",new{search="",page=1})),
    NativeCalls(("get_order",new{id=ids.Order}),("get_quotation",new{id=ids.Quote}),("get_contract",new{id=ids.Contract}),("get_shipment",new{id=ids.Shipment})),
    Final("四种单据已核对。")]);
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对业务单据");var view=await agent.GetAsync(chat);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);
   foreach(var request in new[]{1,2}){var results=NativeResults(brain,request);Assert.Equal(4,results.Length);Assert.All(results,item=>Assert.False(item.TryGetProperty("error",out _)));}
   var guard=JsonSerializer.Deserialize<AgentGuard>(view.Conversation.GuardJson)!;Assert.Equal(4,guard.Documents.Count);Assert.Contains(ids.Order,guard.ShipmentSources);Assert.Contains(ids.Order,guard.ContractSources);Assert.Contains("order/"+ids.Order,guard.CommercialEdits.Keys);Assert.Contains("quotation/"+ids.Quote,guard.CommercialEdits.Keys);Assert.Contains(ids.Contract,guard.ContractEdits.Keys);Assert.Contains(ids.Shipment,guard.ShipmentEdits.Keys);
   Assert.Equal(4,view.Events.Where(e=>e.Kind=="sources").SelectMany(e=>e.Documents).Select(d=>d.Id).Distinct().Count());
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments"));
 });

 [PostgreSqlFact]public Task Known_document_ids_can_be_read_directly_in_parallel_with_authorization()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);
   var brain=new ReplyCheckBrain([NativeCalls(("search_orders",new{search="",page=1}),("get_order",new{id=ids.Order})),ReadCall("get_order",new{id=ids.Order}),Final("已核对。")]);
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"读取订单");Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Single().State);
   var detail=NativeResults(brain,1)[1];Assert.Equal(ids.Order,detail.GetProperty("detail").GetProperty("summary").GetProperty("id").GetGuid());
   Assert.Equal(ids.Order,LatestResult(brain,2).GetProperty("detail").GetProperty("summary").GetProperty("id").GetGuid());
 });

 [PostgreSqlFact]public Task Repeated_read_observation_keeps_business_tools_available_for_model_choice()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ReplyCheckBrain([ReadCall("search_products",new{search="AGENT-P"}),ReadCall("search_products",new{search="AGENT-P"}),ReadCall("search_products",new{search="AGENT-P"}),ReadCall("get_product",new{id=f.Product}),Final("已选择继续读取详情。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对型号");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Contains("get_product",brain.Tools[4]);Assert.Equal(5,brain.Requests.Count);Assert.Equal(5+view.Events.Count(e=>e.Kind=="tool_completed"&&e.Tool=="search_tools"),view.Events.Last(e=>e.Kind=="completed").Round);
  Assert.Equal(f.Product,LatestResult(brain,3).GetProperty("items")[0].GetProperty("id").GetGuid());
 });

 [PostgreSqlFact]public Task Native_parallel_document_results_are_not_published_after_permission_revocation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await QueryDocumentsFixture(f);var embedding=new ConcurrentEmbedding{During=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.view'")};var brain=new ReplyCheckBrain([NativeCalls(("search_orders",new{search="AGENT-C",page=1}),("usage_help",new{})),Final("业务读取已受权限限制，其余查询已完成。")]);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();var turn=Guid.NewGuid();
  await agent.SendAsync(chat,turn,"查询订单");Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Single().State);using var result=JsonDocument.Parse((await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@turn AND tool='search_orders'",new{turn}))!);Assert.Equal("blocked",result.RootElement.GetProperty("status").GetString());Assert.DoesNotContain(f.Customer.ToString(),result.RootElement.GetRawText());Assert.Equal(2,brain.Requests.Count);Assert.Empty((await agent.GetAsync(chat)).Proposals);
 });

 [PostgreSqlFact]public Task Native_parallel_documents_use_group_common_permissions_without_exposing_amounts()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);var member=await GroupUser(f,"batch-warehouse",[new("order.view",DataScope.All),new("shipment.view",DataScope.All)]);await member.Agent.SetPreferenceAsync("direct");
  var brain=new ReplyCheckBrain([NativeCalls(("search_orders",new{search="",page=1}),("search_shipments",new{search="",page=1})),NativeCalls(("get_order",new{id=ids.Order}),("get_shipment",new{id=ids.Shipment})),Final("已核对共同可见交付资料。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"共同交付",[member.Id]));await agent.SendAsync(chat,Guid.NewGuid(),"核对交付");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);
  var search=NativeResults(brain,1)[0];Assert.False(search.TryGetProperty("total",out _));Assert.False(search.GetProperty("items")[0].GetProperty("amountVisible").GetBoolean());
  var order=NativeResults(brain,2)[0].GetProperty("detail");Assert.False(order.GetProperty("summary").GetProperty("amountVisible").GetBoolean());Assert.False(order.GetProperty("lines")[0].TryGetProperty("unitPrice",out _));Assert.False(order.GetProperty("lines")[0].TryGetProperty("gross",out _));
  Assert.All(view.Documents,d=>Assert.False(d.Amounts));Assert.DoesNotContain("search_quotations",brain.Tools[0]);Assert.Empty(view.Proposals);
 });
}
