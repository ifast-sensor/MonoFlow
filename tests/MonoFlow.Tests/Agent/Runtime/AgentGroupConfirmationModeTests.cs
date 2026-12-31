using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Group_confirmation_mode_is_persisted_per_member_and_rejoining_resets_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"mode-peer");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"各自确认方式",[peer.Id]));
  Assert.Equal("manual",(await peer.Agent.GetAsync(group)).Conversation.ConfirmationMode);await peer.Agent.SetConfirmationModeAsync(group,"automatic");
  var restored=new AgentService(new FixedUser(peer.Id),f.Db,new ProposalRequestModel(f.Model));
  Assert.Equal("automatic",(await restored.GetAsync(group)).Conversation.ConfirmationMode);Assert.Equal("automatic",Assert.Single(await restored.ListAsync()).ConfirmationMode);
  Assert.Equal("manual",(await f.Agent.GetAsync(group)).Conversation.ConfirmationMode);Assert.Equal("manual",Assert.Single(await f.Agent.ListAsync()).ConfirmationMode);
  Assert.Equal("manual",await f.Sql.ExecuteScalarAsync<string>("SELECT confirmation_mode FROM agent_conversations WHERE id=@group",new{group}));
  await f.Agent.RemoveMemberAsync(group,peer.Id);await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.SetConfirmationModeAsync(group,"automatic"));await f.Agent.InviteAsync(group,peer.Id);
  Assert.Equal("manual",(await peer.Agent.GetAsync(group)).Conversation.ConfirmationMode);
 });
 [PostgreSqlFact]
 public Task Group_automatic_confirmation_uses_the_requester_and_the_native_live_input_path()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"automatic-requester");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"自动提交",[peer.Id]));await peer.Agent.SetConfirmationModeAsync(group,"automatic");
  var message=Guid.NewGuid();var reply=Guid.NewGuid();await peer.Agent.SendGroupMessageAsync(group,message,"准备并保存报价",mentions:[ConversationMention.Xiaoyi]);await peer.Agent.ReplyToGroupAsync(group,reply,[message],peer.Id,liveInput:new AgentRunInput());
  var view=await peer.Agent.GetAsync(group);var proposal=Assert.Single(view.Proposals);Assert.Equal("ready",view.Turns.Single(t=>t.Id==reply).State);Assert.True(AgentService.AutomaticConfirmation(view.Turns.Single(t=>t.Id==reply)));
  Assert.Equal("confirmed",proposal.State);Assert.Equal("automatic",proposal.ConfirmationSource);Assert.Equal(peer.Id,proposal.ExecutorUserId);Assert.Equal(peer.Id,proposal.RequestedBy);
  Assert.Equal(peer.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT owner_id FROM quotations WHERE id=@id",new{id=proposal.ResultId}));
  await peer.Agent.ReplyToGroupAsync(group,reply,[message],peer.Id);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  var own=Guid.NewGuid();await f.Agent.SendGroupMessageAsync(group,own,"再准备报价",mentions:[ConversationMention.Xiaoyi]);await f.Agent.ReplyToGroupAsync(group,Guid.NewGuid(),[own],f.User);
  var pending=(await f.Agent.GetAsync(group)).Proposals.Single(p=>p.State=="pending");Assert.True(pending.ApprovalReady);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Group_automatic_mode_honors_model_confirmation_and_any_authorized_member_can_confirm()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"model-confirmer");await peer.Agent.SetPreferenceAsync("direct");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(f.Model,requireConfirmation:true,confirmationReason:"请先选择交付方案。"));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"模型要求确认",[peer.Id]));await agent.SetConfirmationModeAsync(group,"automatic");
  var message=Guid.NewGuid();await agent.SendGroupMessageAsync(group,message,"先看看报价",mentions:[ConversationMention.Xiaoyi]);await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[message],f.User,liveInput:new AgentRunInput());
  var proposal=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);Assert.Equal("pending",proposal.State);Assert.True(proposal.ApprovalReady);Assert.Equal("请先选择交付方案。",proposal.ConfirmationReason);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await peer.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash);var saved=Assert.Single((await agent.GetAsync(group)).Proposals);Assert.Equal("manual",saved.ConfirmationSource);Assert.Equal(peer.Id,saved.ExecutorUserId);Assert.Equal((f.User,peer.Id,peer.Id),await f.Sql.QuerySingleAsync<(Guid,Guid,Guid)>("SELECT owner_id,created_by,updated_by FROM quotations WHERE id=@id",new{id=saved.ResultId}));
 });
 [PostgreSqlFact]
 public Task Group_queued_messages_cannot_gain_automatic_authorization_from_a_later_mode_change()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var scenario in new[]{"queued-manual","mixed","legacy","disabled-before-run"}){
   var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),scenario,[]));var message=Guid.NewGuid();var sources=new List<Guid>{message};
   if(scenario is "legacy" or "disabled-before-run")await f.Agent.SetConfirmationModeAsync(group,"automatic");
   await f.Agent.SendGroupMessageAsync(group,message,"准备报价",mentions:[ConversationMention.Xiaoyi]);
   await f.Agent.SetConfirmationModeAsync(group,scenario=="disabled-before-run"?"manual":"automatic");
   // 重发同一消息不能改写发送时的授权快照。
   Assert.False(await f.Agent.SendGroupMessageAsync(group,message,"准备报价",mentions:[ConversationMention.Xiaoyi]));
   if(scenario=="legacy")await f.Sql.ExecuteAsync("UPDATE agent_turns SET policy_json=(policy_json::jsonb-'confirmationMode')::text WHERE id=@message",new{message});
   if(scenario=="mixed"){var extra=Guid.NewGuid();sources.Add(extra);await f.Agent.SendGroupMessageAsync(group,extra,"补充交付时间");}
   var reply=Guid.NewGuid();await f.Agent.ReplyToGroupAsync(group,reply,sources,f.User);var view=await f.Agent.GetAsync(group);
   Assert.False(AgentService.AutomaticConfirmation(view.Turns.Single(t=>t.Id==reply)));Assert.True(Assert.Single(view.Proposals).ApprovalReady);Assert.Equal("pending",Assert.Single(view.Proposals).State);
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Group_mode_changes_preserve_old_cards_and_recheck_stays_manual()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"旧卡保留",[]));await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var old=Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  await f.Agent.SetConfirmationModeAsync(group,"automatic");Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.True(Assert.Single((await f.Agent.GetAsync(group)).Proposals).ApprovalReady);
  var stale=new AgentService(new FixedUser(f.User),f.Db,new OperationSequenceBrain(("commit_proposal",new{proposalId=old.Id,expectedHash=old.Hash,requireConfirmation=false})));
  await stale.SendAsync(group,Guid.NewGuid(),"尝试提交旧卡");Assert.Equal("pending",Assert.Single((await stale.GetAsync(group)).Proposals).State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await f.Agent.RecheckProposalAsync(group,old.Id,old.Hash);var view=await f.Agent.GetAsync(group);Assert.False(AgentService.AutomaticConfirmation(view.Turns.Last()));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Group_automatic_confirmation_does_not_borrow_a_different_preparing_actor()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"preparing-peer");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"执行身份",[peer.Id]));await f.Agent.SetConfirmationModeAsync(group,"automatic");await peer.Agent.SetConfirmationModeAsync(group,"automatic");
  var message=Guid.NewGuid();await f.Agent.SendGroupMessageAsync(group,message,"准备报价",mentions:[ConversationMention.Xiaoyi]);await f.Agent.ReplyToGroupAsync(group,Guid.NewGuid(),[message],peer.Id);
  var view=await f.Agent.GetAsync(group);Assert.False(AgentService.AutomaticConfirmation(view.Turns.Last()));Assert.True(Assert.Single(view.Proposals).ApprovalReady);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Group_confirmation_mode_rejects_outsiders_closed_groups_and_changes_during_a_run()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var outsider=await GroupUser(f,"mode-outsider");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"模式权限",[]));await Assert.ThrowsAsync<RuleViolation>(()=>outsider.Agent.SetConfirmationModeAsync(group,"automatic"));
  var rejected=0;f.Model.During=async()=>{await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SetConfirmationModeAsync(group,"automatic"));rejected++;};await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");Assert.True(rejected>0);Assert.Equal("manual",(await f.Agent.GetAsync(group)).Conversation.ConfirmationMode);
  await f.Agent.CloseGroupAsync(group);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SetConfirmationModeAsync(group,"automatic"));
 });
 [PostgreSqlFact]
 public Task Group_automatic_commit_rechecks_current_mode_permissions_and_membership()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var scenario in new[]{"mode","membership","permission"}){
   var peer=await GroupUser(f,"commit-"+scenario);await peer.Agent.SetPreferenceAsync("direct");Guid group=default;
   var brain=new BeforeCommitModel(new ProposalRequestModel(f.Model),async call=>{
    if(scenario=="mode")await f.Sql.ExecuteAsync("UPDATE conversation_members SET confirmation_mode='manual' WHERE conversation_id=@group AND user_id=@user",new{group,user=f.User});
    else if(scenario=="membership")await f.Agent.RemoveMemberAsync(group,peer.Id);
    else await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");
    return call;
   });
   var agent=new AgentService(new FixedUser(f.User),f.Db,brain);group=await agent.CreateGroupAsync(new(Guid.NewGuid(),scenario,[peer.Id]));await agent.SetConfirmationModeAsync(group,"automatic");
   if(scenario=="mode")await agent.SendAsync(group,Guid.NewGuid(),"准备报价");
   else {await Assert.ThrowsAsync<RuleViolation>(()=>agent.SendAsync(group,Guid.NewGuid(),"准备报价"));Assert.Equal("failed",(await agent.GetAsync(group)).Turns.Last().State);}
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.DoesNotContain((await agent.GetAsync(group)).Proposals,p=>p.State=="confirmed");
  }
 });
}
