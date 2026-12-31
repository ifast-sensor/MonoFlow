using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Mentioning_only_a_colleague_leaves_Xiaoyi_free_to_stay_silent()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var colleague=await GroupUser(f,"colleague");await colleague.Agent.SetPreferenceAsync("direct");
  var brain=new ParticipationBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"同事讨论",[colleague.Id]));
  var message=Guid.NewGuid();await agent.SendGroupMessageAsync(group,message,"请核对",mentions:[ConversationMention.User(colleague.Id)]);var reply=Guid.NewGuid();await agent.ReplyToGroupAsync(group,reply,[message],f.User);
  var view=await agent.GetAsync(group);Assert.Empty(view.Turns.Single(t=>t.Id==reply).Answer);Assert.Contains(view.Events,e=>e.TurnId==reply&&e.Status=="silent");Assert.DoesNotContain("structured_mention",brain.LastContext);
 });
 [PostgreSqlFact]public Task Group_member_mentions_persist_once_notify_recipients_and_locate_old_messages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var colleague=await GroupUser(f,"colleague");await colleague.Agent.SetPreferenceAsync("direct");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"提及验证",[colleague.Id]));var message=Guid.NewGuid();var mention=ConversationMention.User(colleague.Id) with{Name="伪造名称"};
  Assert.True(await f.Agent.SendGroupMessageAsync(group,message,"请核对资料",mentions:[mention,mention,ConversationMention.Xiaoyi]));
  Assert.False(await f.Agent.SendGroupMessageAsync(group,message,"请核对资料",mentions:[mention,ConversationMention.Xiaoyi]));
  var turn=Assert.Single((await colleague.Agent.GetAsync(group)).Turns);var saved=ConversationTurnMetadata.Mentions(turn);
  Assert.Equal(2,saved.Count);Assert.Equal("colleague",saved[0].Name);Assert.Contains(ConversationMention.Xiaoyi,saved);
  var inbox=new BusinessInboxService(new FixedUser(colleague.Id),f.Db);var entry=Assert.Single((await inbox.PageAsync(new())).Items,n=>n.Code=="conversation_mentioned");
  Assert.Equal(message,entry.TurnId);Assert.Equal($"/xiaoyi/{group}?message={message}",entry.Url);Assert.Equal("群聊中有人提到了你",InboxPresentation.Label(entry));
  Assert.DoesNotContain((await new BusinessInboxService(new FixedUser(f.User),f.Db).PageAsync(new())).Items,n=>n.Code=="conversation_mentioned");
  await f.Sql.ExecuteAsync("UPDATE users SET name='新的姓名' WHERE id=@Id",new{colleague.Id});
  Assert.False(await f.Agent.SendGroupMessageAsync(group,message,"请核对资料",mentions:[mention,ConversationMention.Xiaoyi]));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_notices WHERE turn_id=@message",new{message}));
  for(var i=0;i<23;i++)await f.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"后续消息 "+i);
  Assert.DoesNotContain((await colleague.Agent.GetAsync(group,new())).Turns,t=>t.Id==message);
  Assert.Contains((await colleague.Agent.GetAsync(group,new(Target:message))).Turns,t=>t.Id==message);
  await inbox.MarkReadAsync(entry.Id,entry.Source);Assert.DoesNotContain((await inbox.PageAsync(new())).Items,n=>n.Id==entry.Id);Assert.Contains((await inbox.PageAsync(new(),history:true)).Items,n=>n.Id==entry.Id);
  await f.Agent.DeleteExchangeAsync(group,message);Assert.DoesNotContain((await inbox.PageAsync(new(),history:true)).Items,n=>n.Id==entry.Id);
 });
 [PostgreSqlFact]public Task Group_mentions_reject_unavailable_recipients_and_do_not_restore_old_notices_on_rejoin()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var member=await GroupUser(f,"member");var outsider=await GroupUser(f,"outsider");await member.Agent.SetPreferenceAsync("direct");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"成员校验",[member.Id]));
  foreach(var invalid in new[]{ConversationMention.User(outsider.Id),ConversationMention.User(Guid.NewGuid()),new ConversationMention("user","bad-id"),new ConversationMention("assistant","other")})
   await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"无效提及",mentions:[invalid]));
  await f.Sql.ExecuteAsync("UPDATE users SET active=false WHERE id=@Id",new{member.Id});
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"停用成员",mentions:[ConversationMention.User(member.Id)]));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turns WHERE conversation_id=@group",new{group}));
  await f.Sql.ExecuteAsync("UPDATE users SET active=true WHERE id=@Id",new{member.Id});var message=Guid.NewGuid();await f.Agent.SendGroupMessageAsync(group,message,"请看看",mentions:[ConversationMention.User(member.Id)]);
  var inbox=new BusinessInboxService(new FixedUser(member.Id),f.Db);Assert.Contains((await inbox.PageAsync(new())).Items,n=>n.Code=="conversation_mentioned");
  await member.Agent.RemoveMemberAsync(group,member.Id);Assert.DoesNotContain((await inbox.PageAsync(new(),history:true)).Items,n=>n.Code=="conversation_mentioned");
  await f.Agent.InviteAsync(group,member.Id);Assert.DoesNotContain((await inbox.PageAsync(new(),history:true)).Items,n=>n.Code=="conversation_mentioned");
  Assert.DoesNotContain((await member.Agent.GetAsync(group,new(Target:message))).Turns,t=>t.Id==message);
 });
 [PostgreSqlFact]public Task Group_live_supplements_keep_member_mentions_and_create_one_notice()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var colleague=await GroupUser(f,"colleague");await colleague.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"追加提及",[colleague.Id]));
  var brain=new LiveInputBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var input=new AgentRunInput();var root=Guid.NewGuid();var work=agent.SendAsync(group,root,"整理资料",liveInput:input);
  try{
   await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));var added=new AgentRunMessage(Guid.NewGuid(),"请同事一起核对",[],[ConversationMention.User(colleague.Id)]);
   Assert.True(await input.AppendAsync(added));Assert.True(await input.AppendAsync(added));brain.Release.TrySetResult();await work.WaitAsync(TimeSpan.FromSeconds(10));
   var stored=(await agent.GetAsync(group)).Turns.Single(t=>t.Id==added.Key);Assert.Equal("colleague",Assert.Single(ConversationTurnMetadata.Mentions(stored)).Name);
   Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_notices WHERE turn_id=@Key",added));
   Assert.Contains(colleague.Id.ToString(),JsonSerializer.Serialize(brain.Requests.Last()));
   var located=await agent.GetAsync(group,new(Target:added.Key));Assert.Contains(located.Turns,t=>t.Id==root);Assert.Contains(located.Turns,t=>t.Id==added.Key);
  }finally{brain.Release.TrySetResult();await work;}
 });
}
