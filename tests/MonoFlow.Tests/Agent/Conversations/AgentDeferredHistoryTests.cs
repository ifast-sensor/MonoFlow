using System.Text.Json;
using Dapper;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Deferred_history_keeps_live_progress_and_reads_finished_stages_in_conversation_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";
  var chat=await f.Agent.CreateAsync();
  var first=Guid.Parse("eeeeeeee-0000-4000-8000-000000000001");
  var second=Guid.Parse("11111111-0000-4000-8000-000000000002");
  await f.Agent.SendAsync(chat,first,"第一轮");await f.Agent.SendAsync(chat,second,"第二轮");
  await f.Db.RunBusinessAsync(async db=>{
   await db.AppendAgentEventsAsync(await db.ActorAsync(f.User),[
    new(first,900,1,"reasoning","","first stage","completed"),
    new(second,900,1,"reasoning","","second stage","completed")]);
   return true;
  });
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='running',deadline=now()+interval '2 minutes' WHERE id=@second",new{second});
  var mixed=await f.Agent.GetAsync(chat,new(Limit:10,DeferHistory:true));
  Assert.Contains(mixed.Events,e=>e.TurnId==second&&e.Text=="second stage");
  Assert.DoesNotContain(mixed.Events,e=>e.Text=="first stage");
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='failed' WHERE id=@second",new{second});
  var details=await f.Agent.HistoryDetailsAsync(chat,[second,first],AgentEventPart.Thoughts);
  Assert.Equal(new[]{"first stage","second stage"},details.Events.Where(e=>e.Sequence==900).Select(e=>e.Text));
 });

 [PostgreSqlFact]
 public Task Deferred_history_returns_deliverables_and_loads_each_detail_under_current_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  f.Model.Mode="text";
  var peer=await GroupUser(f,"history-reader");
  await peer.Agent.SetPreferenceAsync("direct");
  var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"按需读取",[peer.Id]));
  var turn=Guid.NewGuid();
  await f.Agent.SendAsync(chat,turn,"查询");
  var rows=new AgentProgressEvent[]{
   new(turn,901,1,"reasoning","","THOUGHT_BODY","completed"),
   new(turn,902,1,"tool_started","lookup","STEP_BODY","completed"),
   new(turn,903,1,"sources","lookup","","completed"){
    Products=[new(Guid.NewGuid(),"sku","SOURCE_NAME",1,DateTime.UtcNow)],
    GeneratedFiles=[new(Guid.NewGuid(),"result.txt","txt",100)]},
   new(turn,904,1,"commentary","","[Tool Calls] private metadata","completed"),
   new(turn,905,1,"suggestions","","","completed"){Suggestions=["跟进"]},
   new(turn,906,1,"completed","","","completed")
  };
  await f.Db.RunBusinessAsync(async db=>{await db.AppendAgentEventsAsync(await db.ActorAsync(f.User),rows);return true;});
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@guard WHERE id=@turn",new{turn,guard=JsonSerializer.Serialize(new AgentGuard{Customers=[f.Customer]})});
  var window=new AgentTurnWindow(Limit:10,DeferHistory:true);
  Assert.Contains((await peer.Agent.GetAsync(chat)).Events,e=>e.Text=="THOUGHT_BODY");
  var view=await peer.Agent.GetAsync(chat,window);
  Assert.Contains(view.Events,e=>e.Kind=="reasoning"&&e.Text=="");
  Assert.Contains(view.Events,e=>e.HasDeferredSources&&e.GeneratedFiles.Single().Name=="result.txt");
  Assert.Contains(view.Events,e=>e.Suggestions.Contains("跟进"));
  var other=await f.Agent.CreateAsync();
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.HistoryDetailsAsync(other,[turn],AgentEventPart.Progress));
  Assert.Contains(view.Events,e=>e.Sequence==906&&e.CreatedAt==rows[^1].CreatedAt);
  Assert.DoesNotContain(view.Events,e=>e.Products.Count>0||e.Text.Contains("_BODY"));
  async Task<AgentEventDetails> Read(AgentEventPart part)=>await peer.Agent.HistoryDetailsAsync(chat,[turn],part);
  var thoughts=await Read(AgentEventPart.Thoughts);
  Assert.Contains(thoughts.Events,e=>e.Text=="THOUGHT_BODY");Assert.All(thoughts.Events,e=>Assert.Equal("reasoning",e.Kind));
  var progress=await Read(AgentEventPart.Progress);
  Assert.Contains(progress.Events,e=>e.Text=="STEP_BODY");Assert.DoesNotContain(progress.Events,e=>e.Kind=="reasoning"||e.Text.Contains("[Tool Calls]"));
  var sources=await Read(AgentEventPart.Sources);
  Assert.Contains(sources.Events,e=>e.Products.Any(p=>p.Name=="SOURCE_NAME"));Assert.DoesNotContain(sources.Events,e=>e.Text.Contains("_BODY"));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='customer.view' AND role_id IN (SELECT role_id FROM user_roles WHERE user_id=@Id)",new{peer.Id});
  await Assert.ThrowsAsync<RuleViolation>(()=>Read(AgentEventPart.Thoughts));
  var revoked=await peer.Agent.RefreshAsync(chat,view,window);
  Assert.NotEqual(view.EventAccessRevision,revoked.EventAccessRevision);
  Assert.DoesNotContain(revoked.Events,e=>e.TurnId==turn);
  await f.Agent.RemoveMemberAsync(chat,peer.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>Read(AgentEventPart.Sources));
 });
}
