using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Sidebar_pages_keep_timestamp_ties_and_refresh_only_the_loaded_range()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  for(var n=0;n<43;n++)await f.Agent.CreateAsync(title:"会话 "+n);
  await f.Sql.ExecuteAsync("UPDATE agent_conversations SET last_activity_at='2026-01-01T00:00:00Z',guard_json=@guard",new{guard=new string(' ',10000)+"{}"});
  var first=await f.Agent.ListPageAsync();Assert.Equal(20,first.Items.Count);Assert.True(first.HasMore);
  Assert.All(first.Items,c=>Assert.Equal("{}",c.GuardJson));
  var second=await f.Agent.ListPageAsync(before:AgentConversationCursor.From(first.Items[^1]));
  Assert.Equal(20,second.Items.Count);Assert.True(second.HasMore);Assert.Empty(first.Items.Select(c=>c.Id).Intersect(second.Items.Select(c=>c.Id)));
  var third=await f.Agent.ListPageAsync(before:AgentConversationCursor.From(second.Items[^1]));
  Assert.Equal(3,third.Items.Count);Assert.False(third.HasMore);
  var moved=third.Items[0].Id;await f.Sql.ExecuteAsync("UPDATE agent_conversations SET last_activity_at=clock_timestamp() WHERE id=@moved",new{moved});
  await f.Agent.ArchiveAsync(first.Items[0].Id);
  var refreshed=await f.Agent.ListPageAsync(through:AgentConversationCursor.From(second.Items[^1]));
  Assert.Equal(40,refreshed.Items.Count);Assert.True(refreshed.HasMore);Assert.Equal(moved,refreshed.Items[0].Id);
  Assert.DoesNotContain(refreshed.Items,c=>c.Id==first.Items[0].Id);
  var remainder=await f.Agent.ListPageAsync(before:AgentConversationCursor.From(refreshed.Items[^1]));
  Assert.Equal(2,remainder.Items.Count);Assert.False(remainder.HasMore);
  Assert.Single((await f.Agent.ListPageAsync(archived:true)).Items);
 });
 [PostgreSqlFact]public Task Sidebar_pages_recheck_group_membership_and_never_list_another_users_private_chat()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"sidebar-member");await peer.Agent.SetPreferenceAsync("direct");
  await f.Agent.CreateAsync(title:"PRIVATE");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"SHARED",[peer.Id]));
  var page=await peer.Agent.ListPageAsync();Assert.Equal(group,Assert.Single(page.Items).Id);
  await f.Agent.RemoveMemberAsync(group,peer.Id);
  Assert.Empty((await peer.Agent.ListPageAsync(through:AgentConversationCursor.From(page.Items[^1]))).Items);
 });
 [PostgreSqlFact]public Task Conversation_pages_start_latest_and_keep_stable_boundaries_after_new_messages_and_deletion()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var chat=await f.Agent.CreateAsync();var first=Guid.NewGuid();await f.Agent.SendAsync(chat,first,"历史起点");await SeedLongContext(f,first);
  var latest=await f.Agent.GetAsync(chat,new());Assert.Equal(20,latest.Turns.Count);Assert.True(latest.HasEarlier);Assert.DoesNotContain(latest.Turns,t=>t.Id==first);Assert.All(latest.Events,e=>Assert.Contains(latest.Turns,t=>t.Id==e.TurnId));
  var cursor=AgentTurnCursor.From(latest.Turns[0]);await f.Agent.SendAsync(chat,Guid.NewGuid(),"新消息");var earlier=await f.Agent.GetAsync(chat,new(Before:cursor));Assert.Equal(20,earlier.Turns.Count);Assert.Empty(earlier.Turns.Select(t=>t.Id).Intersect(latest.Turns.Select(t=>t.Id)));Assert.True(earlier.HasEarlier);
  var from=AgentTurnCursor.From(earlier.Turns[0]);var refreshed=await f.Agent.GetAsync(chat,new(From:from));Assert.Equal(41,refreshed.Turns.Count);Assert.Equal("新消息",refreshed.Turns[^1].Input);
  await f.Agent.DeleteExchangeAsync(chat,from.Id);refreshed=await f.Agent.GetAsync(chat,new(From:from));Assert.Equal(40,refreshed.Turns.Count);Assert.DoesNotContain(refreshed.Turns,t=>t.Id==from.Id);
  var all=(await f.Agent.GetAsync(chat)).Turns;var ids=new List<Guid>();AgentTurnCursor? before=null;while(true){var page=await f.Agent.GetAsync(chat,new(Before:before));ids.AddRange(page.Turns.Select(t=>t.Id));if(!page.HasEarlier)break;before=AgentTurnCursor.From(page.Turns[0]);}Assert.Equal(all.Count,ids.Count);Assert.Equal(ids.Count,ids.Distinct().Count());Assert.Equal(all.Select(t=>t.Id).Order(),ids.Order());
 });
 [PostgreSqlFact]public Task Conversation_paging_keeps_confirmation_continuations_with_original_reply()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"前一轮");f.Model.Mode="";await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);await f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);f.Model.Mode="text";await f.Agent.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true);
  var page=await f.Agent.GetAsync(chat,new(Limit:1));Assert.True(page.HasEarlier);Assert.Equal(2,page.Turns.Count);Assert.Null(page.Turns[0].ContinuationProposalId);Assert.Equal(proposal.Id,page.Turns[1].ContinuationProposalId);Assert.Single(ConversationReplyGroup.Build(page.Turns,page.Proposals));Assert.All(page.Events,e=>Assert.Contains(page.Turns,t=>t.Id==e.TurnId));
 });
 [PostgreSqlFact]public Task Group_messages_and_model_requests_continue_above_500_with_membership_cutoff_intact()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"持续交流",[]));await f.Sql.ExecuteAsync("UPDATE agent_conversations SET message_sequence=499 WHERE id=@chat",new{chat});await f.Agent.SendGroupMessageAsync(chat,Guid.NewGuid(),"第 500 条");await f.Agent.SendGroupMessageAsync(chat,Guid.NewGuid(),"第 501 条");
  var peer=await GroupUser(f,"page-member");await peer.Agent.SetPreferenceAsync("direct");await f.Agent.InviteAsync(chat,peer.Id);Assert.Empty((await peer.Agent.GetAsync(chat,new())).Turns);await f.Agent.SendAsync(chat,Guid.NewGuid(),"请小易继续");
  var page=await peer.Agent.GetAsync(chat,new());Assert.True(Assert.Single(page.Turns).Sequence>501);Assert.Equal("ready",page.Turns[0].State);Assert.False(page.HasEarlier);var owner=await f.Agent.GetAsync(chat,new(Limit:1));Assert.True(owner.HasEarlier);Assert.Equal(page.Turns[0].Id,Assert.Single(owner.Turns).Id);
 });
}
