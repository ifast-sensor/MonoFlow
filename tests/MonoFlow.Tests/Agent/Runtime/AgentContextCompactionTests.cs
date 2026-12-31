using Dapper;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 // Leave headroom for the always-available composition schema; hard-limit behavior has separate tests.
 [PostgreSqlFact]public Task Private_compaction_checkpoint_survives_a_new_run_and_history_edits_invalidate_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET context_window=40000");var probe=new ContextProbeModel(f.Model){AnswerOnly=true};
  var agent=new MonoFlow.Application.AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe),tokenCounter:new MonoFlow.Infrastructure.AgentTokenCounter());var chat=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(chat,first,"first");await SeedLongContext(f,first);probe.Summaries.Clear();
  await agent.SendAsync(chat,Guid.NewGuid(),"继续当前任务");Assert.Single(probe.Summaries);Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
  probe.Summaries.Clear();await agent.SendAsync(chat,Guid.NewGuid(),"沿用刚才结果继续");Assert.Empty(probe.Summaries);Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET input=input||' 约定已更正' WHERE conversation_id=@chat AND input LIKE '已讨论%'",new{chat});
  await agent.SendAsync(chat,Guid.NewGuid(),"按更正后的约定继续");Assert.Single(probe.Summaries);Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
 });
 static async Task SeedLongContext(Fixture f,Guid first,bool group=false)
 {
  await f.Sql.ExecuteAsync("""
   INSERT INTO agent_turns(id,company_id,conversation_id,input,answer,state,model_version_id,policy_json,created_at,deadline,author_id,executor_user_id,guard_json,sequence,context_revision,audience_stamp)
   SELECT gen_random_uuid(),company_id,conversation_id,repeat('已讨论的技术条件与产品规格。',150),'historic answer','ready',model_version_id,policy_json,
    created_at+n*interval '1 microsecond',deadline,author_id,executor_user_id,guard_json,CASE WHEN @group THEN sequence+n ELSE 0 END,context_revision,audience_stamp
   FROM agent_turns CROSS JOIN generate_series(1,80) n WHERE id=@first;
   UPDATE agent_conversations SET message_sequence=CASE WHEN @group THEN 81 ELSE message_sequence END WHERE id=(SELECT conversation_id FROM agent_turns WHERE id=@first)
   """,new{first,group});
 }
}
