using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Search_view_parallel_queries_share_the_vector_and_keep_separate_receipts()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var embedding=new ConcurrentEmbedding();
  var brain=new ReplyCheckBrain([
   NativeCalls(("search_products",new{search="AGENT-P",view="summary"}),("search_products",new{search="AGENT-P",view="count"})),
   FluencyCall("search_products",new{search="AGENT-P"}),Final("已核对。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,brain,embedding);
  var chat=await agent.CreateAsync();var turn=Guid.NewGuid();
  await agent.SendAsync(chat,turn,"核对产品和数量");
  Assert.Equal("ready",Assert.Single((await agent.GetAsync(chat)).Turns).State);
  Assert.Equal(1,embedding.Calls);
  var rows=(await f.Sql.QueryAsync<AgentToolResult>("SELECT arguments,result FROM agent_tool_results WHERE turn_id=@turn AND tool='search_products'",new{turn})).ToArray();
  Assert.Equal(3,rows.Length);
  var count=JsonSerializer.Deserialize<JsonElement>(Assert.Single(rows,r=>r.Arguments.Contains("count")).Result);
  Assert.Equal(1,count.GetProperty("total").GetInt32());Assert.Empty(count.GetProperty("items").EnumerateArray());
  var full=Assert.Single(rows,r=>!r.Arguments.Contains("view")).Result;
  var brief=Assert.Single(rows,r=>r.Arguments.Contains("summary")).Result;
  Assert.Contains("priceStatus",full);Assert.DoesNotContain("priceStatus",brief);Assert.True(brief.Length<full.Length);
 });
 [PostgreSqlFact]public Task Search_view_preserves_group_scope_and_summary_references()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var group in new[]{false,true}){
   var brain=new ReplyCheckBrain([
    FluencyCall("search_customers",new{search="AGENT-C",view="count"}),
    FluencyCall("search_orders",new{search="",page=1,view="count"}),
    FluencyCall("search_shipments",new{search="",page=1,view="count"}),
    FluencyCall("search_products",new{search="AGENT-P",view="summary"}),
    FluencyCall("get_product",new{id=f.Product}),Final("已核对。")]);
   var agent=new AgentService(new FixedUser(f.User),f.Db,brain);
   var chat=group?await agent.CreateGroupAsync(new(Guid.NewGuid(),"查询范围",[])):await agent.CreateAsync();
   var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"查客户和单据数量，再核对型号。");
   Assert.Equal("ready",Assert.Single((await agent.GetAsync(chat)).Turns).State);
   var results=(await f.Sql.QueryAsync<AgentToolResult>("SELECT tool,result FROM agent_tool_results WHERE turn_id=@turn ORDER BY round",new{turn})).ToArray();
   JsonElement Receipt(string tool)=>JsonSerializer.Deserialize<JsonElement>(Assert.Single(results,r=>r.Tool==tool).Result);
   foreach(var tool in new[]{"search_customers","search_orders","search_shipments"}){
    var result=Receipt(tool);
    if(group)Assert.False(result.TryGetProperty("total",out var total)&&total.ValueKind==JsonValueKind.Number);
    else{
     Assert.Equal(tool=="search_customers"?1:0,result.GetProperty("total").GetInt32());
     Assert.Contains("0 也是有效结果",result.GetProperty("guidance").GetString());
     Assert.Equal("count",result.GetProperty("view").GetString());Assert.Empty(result.GetProperty("items").EnumerateArray());
    }
   }
   var summary=Assert.Single(Receipt("search_products").GetProperty("items").EnumerateArray());
   Assert.Equal(f.Product,summary.GetProperty("id").GetGuid());Assert.Equal("台",summary.GetProperty("unit").GetString());
   Assert.False(summary.TryGetProperty("defaultSkuPrices",out _));Assert.False(summary.TryGetProperty("description",out _));
   Assert.Equal(f.Product,Receipt("get_product").GetProperty("product").GetProperty("id").GetGuid());
   Assert.Contains(brain.Requests[0],m=>Content(m).Contains("优先同轮并行"));
  }
 });
}
