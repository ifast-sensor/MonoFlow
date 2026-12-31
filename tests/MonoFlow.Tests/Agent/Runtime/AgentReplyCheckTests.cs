using System.Text.Json;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static AgentModelReply Final(string answer,string title="",string[]? suggestions=null)=>new(answer);
 [PostgreSqlFact]public Task Clarification_finishes_in_one_request_and_has_no_business_tool_steps()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ReplyCheckBrain([Final("这批订单希望哪天交货？")]);var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"帮我准备订单");var view=await agent.GetAsync(chat);Assert.Single(brain.Requests);Assert.Equal("这批订单希望哪天交货？",view.Turns.Single().Answer);Assert.Empty(view.Proposals);Assert.DoesNotContain(view.Events,e=>e.Kind is "tool_started" or "tool_completed");
 });
 sealed class ReplyCheckBrain(IEnumerable<AgentModelReply> steps):IAgentModel
 {
  readonly Queue<AgentModelReply> plan=new(steps);public List<JsonElement[]> Requests=[];public List<string[]> Tools=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Requests.Add(JsonSerializer.SerializeToElement(messages).EnumerateArray().Select(m=>m.Clone()).ToArray());Tools.Add(tools.Select(t=>t.Name).ToArray());
   var reply=plan.Dequeue();return Task.FromResult(reply with{Observation=new(Guid.NewGuid(),"fixture","test-"+Requests.Count,100,10,100,10){FinishReason=reply.Call is null?"stop":"tool_calls",ToolCallCount=reply.Call is null?0:1}});
  }
 }
}
