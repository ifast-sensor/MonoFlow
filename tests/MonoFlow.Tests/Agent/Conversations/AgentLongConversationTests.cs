using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Private_conversation_continues_past_50_and_500_with_bounded_context_and_idempotency()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET context_window=128000");var model=new ContextProbeModel(f.Model){AnswerOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  foreach(var count in new[]{50,501})
  {
   var conversation=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(conversation,first,"first");
   await f.Sql.ExecuteAsync("""
    INSERT INTO agent_turns(id,company_id,conversation_id,input,answer,state,error,model_version_id,policy_json,created_at,deadline,author_id,executor_user_id,guard_json)
    SELECT gen_random_uuid(),company_id,conversation_id,'history-'||n,'historic answer',CASE WHEN n<=5 THEN 'failed' ELSE 'ready' END,'',model_version_id,policy_json,
      created_at-(@count-n)*interval '1 minute',deadline,author_id,executor_user_id,guard_json
    FROM agent_turns CROSS JOIN generate_series(1,@count-1) n WHERE id=@first
    """,new{count,first});
   Assert.Equal(count,(await agent.GetAsync(conversation)).Turns.Count);model.Snapshots.Clear();var key=Guid.NewGuid();
   await agent.SendAsync(conversation,key,"continue");var view=await agent.GetAsync(conversation);Assert.Equal(count+1,view.Turns.Count);Assert.Equal("ready",view.Turns.Last().State);Assert.Equal(key,view.Turns.Last().Id);
   var messages=InitialRequest(model);Assert.InRange(messages.Count(m=>m.GetProperty("role").GetString()=="user"&&(m.GetProperty("content").GetString()??"").StartsWith("[历史消息]")),0,count);Assert.True(JsonSerializer.Serialize(messages).Length<128000);
   await agent.SendAsync(conversation,key,"continue");await agent.SendAsync(conversation,first,"first");InitialRequest(model);Assert.Equal(count+1,(await agent.GetAsync(conversation)).Turns.Count);
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='running',deadline=now()+interval '5 minutes' WHERE id=@key",new{key});
   var blocked=await Assert.ThrowsAsync<RuleViolation>(()=>agent.SendAsync(conversation,Guid.NewGuid(),"another"));Assert.Equal("小易正在处理上一条消息，请完成或停止后再发送。",blocked.Message);
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='ready' WHERE id=@key",new{key});
   // Confirmation continuation also remains in this same long conversation.
   model.AnswerOnly=false;await agent.SendAsync(conversation,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await agent.GetAsync(conversation)).Proposals);
   await agent.ConfirmAsync(conversation,proposal.Id,proposal.Hash);model.AnswerOnly=true;await agent.RespondToProposalAsync(conversation,proposal.Id,proposal.Hash,true);
   Assert.Equal(proposal.Id,(await agent.GetAsync(conversation)).Turns.Last().ContinuationProposalId);
  }
 });
}
