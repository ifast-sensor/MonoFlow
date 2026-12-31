using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Native_web_events_and_evidence_survive_reload_without_exposing_raw_results()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var model=new NativeBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();
  await agent.SendAsync(chat,turn,"联网查公开资料");var view=await agent.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(1,model.Calls);Assert.Equal(2,view.Events.Count(e=>e.Kind=="native_tool"));Assert.Contains(view.Events,e=>e.Web.Any(w=>w.Url=="https://example.com/"));Assert.DoesNotContain("PRIVATE_RAW_EVIDENCE",JsonSerializer.Serialize(view.Events));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_native_tool_results WHERE turn_id=@turn",new{turn}));Assert.Equal("PRIVATE_RAW_EVIDENCE",await f.Sql.ExecuteScalarAsync<string>("SELECT evidence FROM agent_native_tool_results WHERE turn_id=@turn",new{turn}));
  await agent.DeleteExchangeAsync(chat,turn);Assert.DoesNotContain((await agent.GetAsync(chat)).Events,e=>e.TurnId==turn);
 });
 sealed class NativeBrain:IAgentModel
 {
  public int Calls;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>Task.FromResult(new AgentModelReply("已查询公开来源，未修改业务。"));
  public async Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> text,Func<AgentNativeEvent,Task> native,CancellationToken token)
  {
   Calls++;if(Calls==1){await native(new("search-1","web_search","running",[]));await native(new("search-1","web_search","completed",[new("https://example.com/","Example Domain","searched",DateTime.UtcNow)],"PRIVATE_RAW_EVIDENCE"));}
   return new("已查询公开来源，未修改业务。");
  }
 }
}
