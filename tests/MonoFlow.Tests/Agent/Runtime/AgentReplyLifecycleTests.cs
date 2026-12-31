using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Each_tool_result_returns_to_the_model_until_it_chooses_a_final_reply()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ReplyLifecycleBrain(f.Product);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var pushed=new List<AgentProgressEvent>();
  await agent.SendAsync(chat,Guid.NewGuid(),"看看型号与规格怎么规划",progress:async item=>{
   pushed.Add(item);if(item.Kind is "commentary" or "tool_completed")
   {var turn=Assert.Single((await agent.GetAsync(chat)).Turns);Assert.Equal("running",turn.State);Assert.Empty(turn.Answer);Assert.DoesNotContain(pushed,e=>e.Kind=="completed");}
  });
  var view=await agent.GetAsync(chat);Assert.Equal(3,brain.Requests.Count);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Equal("已核对目录与详情，可以按硬件区分型号、按配置区分规格。",view.Turns.Single().Answer);
  Assert.Equal(2,view.Events.Count(e=>e.Kind=="commentary"));Assert.Equal(2,view.Events.Count(e=>e.Kind=="tool_completed"&&e.Tool!="search_tools"));Assert.Equal("已完成",Assert.Single(view.Events,e=>e.Kind=="completed").Text);Assert.DoesNotContain(view.Events,e=>e.Kind=="text_delta");Assert.Empty(view.Proposals);
  Assert.All(brain.ToolNames,names=>Assert.DoesNotContain("respond_to_user",names));
  // Each tool result returns to the model; the model ends with its normal text response.
  Assert.Equal("tool",brain.Requests[1][^1].GetProperty("role").GetString());Assert.Contains("AGENT-P",brain.Requests[1][^1].GetProperty("content").GetString());Assert.Equal("detail",brain.Requests[2][^1].GetProperty("tool_call_id").GetString());
 });
 [PostgreSqlFact]public Task Direct_advice_finishes_in_one_request_without_business_tools()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ReplyLifecycleBrain(f.Product){AdviceOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"解释型号和规格的区别");var view=await agent.GetAsync(chat);
  Assert.Single(brain.Requests);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.DoesNotContain(view.Events,e=>e.Kind is "tool_started" or "tool_completed");Assert.Single(view.Events,e=>e.Kind=="completed");
 });
 sealed class ReplyLifecycleBrain(Guid product):IAgentModel
 {
  public bool AdviceOnly;public List<JsonElement[]> Requests=[];public List<string[]> ToolNames=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Requests.Add(JsonSerializer.SerializeToElement(messages).EnumerateArray().Select(m=>m.Clone()).ToArray());ToolNames.Add(tools.Select(t=>t.Name).ToArray());
   if(AdviceOnly)return Task.FromResult(Final("型号描述产品设计，规格描述可交付配置。"));
   return Task.FromResult(Requests.Count switch{
    1=>new AgentModelReply("先核对产品目录。",new("catalog","list_products","{\"search\":\"\",\"status\":\"all\",\"page\":1}")),
    2=>new AgentModelReply("目录已取得，继续核对型号详情。",new("detail","get_product",JsonSerializer.Serialize(new{id=product}))),
    _=>Final("已核对目录与详情，可以按硬件区分型号、按配置区分规格。")});
  }
 }
}
