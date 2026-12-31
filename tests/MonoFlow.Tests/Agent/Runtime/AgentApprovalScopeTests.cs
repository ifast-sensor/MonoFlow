using System.Text.Json;
using Dapper;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Group_approval_scope_is_shared_across_join_boundaries_and_preserves_legacy_cards()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var scenario in new[]{"later-confirms","earlier-confirms","legacy","rejoined"}){
   var peer=await GroupUser(f,"scope-"+scenario);await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),scenario,[]));
   const string secret="PRE_JOIN_CONTEXT_MUST_NOT_REAPPEAR";f.Model.Mode="text";await f.Agent.SendAsync(group,Guid.NewGuid(),secret);await f.Agent.InviteAsync(group,peer.Id);
   if(scenario=="rejoined"){await f.Agent.RemoveMemberAsync(group,peer.Id);await f.Agent.SendAsync(group,Guid.NewGuid(),secret);await f.Agent.InviteAsync(group,peer.Id);}
   f.Model.Mode="normal";var preparing=scenario=="earlier-confirms"?peer.Agent:f.Agent;await preparing.SendAsync(group,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);
   if(scenario=="legacy")await f.Db.RunBusinessAsync(async db=>{
    var actor=await db.ActorAsync(f.User);var c=(await db.AgentConversationAsync(actor,group))!;var members=await db.ConversationMembersAsync(actor,group);var audience=await db.ActorsAsync(members.Select(m=>m.Id).ToArray());var turns=await db.AgentTurnsAsync(actor,group);var turn=turns.Single(t=>t.Id==proposal.TurnId);
    var legacyScope=AgentJson.Hash(new{VersionId=turn.ModelVersionId,Audience=AgentJson.Hash(audience.OrderBy(a=>a.Id).Select(a=>new{a.Id,Stamp=AgentJson.Hash(a.Grants.OrderBy(g=>g.Permission).ThenBy(g=>g.Scope).Distinct().ToArray())}).ToArray()),c.ContextRevision,hidden=turns.Where(t=>t.Sequence<=members.Max(m=>m.JoinedAfter)).Select(t=>t.Id).Order(),c.HasDeletedTurns,unavailableSources=Array.Empty<string>()});
    var approval=(ToolApprovalRequestContent)JsonSerializer.Deserialize<AIContent>((await db.AgentApprovalAsync(actor,group,proposal.Id))!)!;var state=((JsonElement)approval.AdditionalProperties!["monoflow.approvalSession"]!).Deserialize<AgentFrameworkState>()!;Assert.NotEqual(state.Scope,legacyScope);approval.AdditionalProperties["monoflow.approvalSession"]=state with{Scope=legacyScope};await db.SaveAgentApprovalAsync(actor,proposal.Id,proposal.Hash,JsonSerializer.Serialize<AIContent>(approval));return true;
   });
   var confirmer=scenario=="earlier-confirms"?f.User:peer.Id;var probe=new ApprovalScopeProbe(new ProposalRequestModel(f.Model));var agent=new AgentService(new FixedUser(confirmer),f.Db,probe);var result=await agent.ConfirmAsync(group,proposal.Id,proposal.Hash);
   var saved=Assert.Single((await agent.GetAsync(group)).Proposals);Assert.Equal("confirmed",saved.State);Assert.Equal(confirmer,saved.ExecutorUserId);Assert.Equal((proposal.ExecutorUserId!.Value,confirmer,confirmer),await f.Sql.QuerySingleAsync<(Guid,Guid,Guid)>("SELECT owner_id,created_by,updated_by FROM quotations WHERE id=@result",new{result}));Assert.NotEmpty(probe.Requests);Assert.DoesNotContain(secret,string.Join("\n",probe.Requests));Assert.Equal(result,await agent.ConfirmAsync(group,proposal.Id,proposal.Hash));
  }
  Assert.Equal(4,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Group_confirmation_discards_stale_session_but_requires_the_original_card_binding()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"scope-reject");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"范围复核",[peer.Id]));
  await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var p=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);
  var json=await f.Sql.QuerySingleAsync<string>("SELECT maf_approval_json FROM agent_proposals WHERE id=@Id",p);
  var approval=(ToolApprovalRequestContent)JsonSerializer.Deserialize<AIContent>(json)!;
  approval.AdditionalProperties!["monoflow.approvalSession"]=new AgentFrameworkState("UNREADABLE_OLD_SESSION","different-security-scope");
  var call=Assert.IsType<FunctionCallContent>(approval.ToolCall);
  async Task SaveCard()=>await f.Sql.ExecuteAsync("UPDATE agent_proposals SET maf_approval_json=@json WHERE id=@Id",new{p.Id,json=JsonSerializer.Serialize<AIContent>(approval)});
  foreach(var field in new[]{"expectedHash","proposalId"}){
   var original=call.Arguments![field];call.Arguments[field]=Guid.NewGuid().ToString();await SaveCard();
   var blocked=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);
   Assert.Contains("不匹配",blocked.ConfirmationBlockedReason);
   var error=await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.ConfirmAsync(group,p.Id,p.Hash));
   Assert.Equal("proposal_conflict",error.Code);
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
   call.Arguments[field]=original;
  }
  await SaveCard();
  await f.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"LATEST_VISIBLE_MESSAGE");
  var probe=new ContextProbeModel(f.Model){AnswerOnly=true};
  var agent=new AgentService(new FixedUser(peer.Id),f.Db,probe);
  var result=await agent.ConfirmAsync(group,p.Id,p.Hash);
  var messages=Assert.Single(probe.Snapshots);
  Assert.Contains(messages,m=>Content(m).Contains("LATEST_VISIBLE_MESSAGE"));
  Assert.DoesNotContain("UNREADABLE_OLD_SESSION",JsonSerializer.Serialize(messages));
  var receipt=Assert.Single(messages,m=>m.TryGetProperty("tool_call_id",out var id)&&id.GetString()==call.CallId);
  Assert.Equal(result,JsonSerializer.Deserialize<JsonElement>(Content(receipt)).GetProperty("resultId").GetGuid());
  Assert.Contains(RuntimeFacts(messages).GetProperty("priorProposals").EnumerateArray(),item=>item.GetProperty("businessSaved").GetBoolean());
  Assert.Equal(peer.Id,await f.Sql.QuerySingleAsync<Guid>("SELECT created_by FROM quotations"));
 });
 [PostgreSqlFact]public Task Model_switch_keeps_each_card_decision_and_pairs_its_receipt_in_the_new_session()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  var other=await f.Agent.CreateAsync();await f.Agent.SendAsync(other,Guid.NewGuid(),"准备另一份报价");
  var rejected=Assert.Single((await f.Agent.GetAsync(other)).Proposals);
  var endpoints=new ModelEndpointService(new FixedUser(f.User),f.Db,new Secrets(),new Probe());
  var previous=(await endpoints.ListAsync()).Single(e=>e.ActiveVersionId.HasValue);
  var edit=new ModelEndpointEdit{Name="切换后的模型",BaseUrl="https://model.example/v1",Model="other",ApiKey="private",Tools=true,ContextWindow=512000};
  await endpoints.SaveAsync(edit);var endpoint=await endpoints.GetAsync(edit.Id);
  await endpoints.TestAsync(endpoint.Id,endpoint.Version);await endpoints.ActivateAsync(endpoint.Id,endpoint.Version,previous.ActiveVersionId);
  var probe=new ContextProbeModel(f.Model){AnswerOnly=true};
  var agent=new AgentService(new FixedUser(f.User),f.Db,probe);
  await agent.RespondToProposalAsync(other,rejected.Id,rejected.Hash,false);
  Assert.Equal("cancelled",Assert.Single((await agent.GetAsync(other)).Proposals).State);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  probe.Snapshots.Clear();
  var saved=await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var continuation=Assert.Single((await agent.GetAsync(chat)).Turns,t=>t.ContinuationProposalId==proposal.Id);
  Assert.Equal(endpoint.VersionId,continuation.ModelVersionId);Assert.Equal("ready",continuation.State);Assert.Empty(continuation.Input);
  var messages=Assert.Single(probe.Snapshots);
  var call=Assert.Single(messages.Where(m=>m.TryGetProperty("tool_calls",out _)).SelectMany(m=>m.GetProperty("tool_calls").EnumerateArray()),c=>c.GetProperty("function").GetProperty("name").GetString()=="commit_proposal");
  var callId=call.GetProperty("id").GetString();
  var receipt=Assert.Single(messages,m=>m.TryGetProperty("tool_call_id",out var id)&&id.GetString()==callId);
  Assert.Equal(saved,JsonSerializer.Deserialize<JsonElement>(Content(receipt)).GetProperty("resultId").GetGuid());
  var stored=await f.Sql.QuerySingleAsync<string>("SELECT maf_messages_json FROM agent_turns WHERE id=@Id",continuation);
  var native=JsonSerializer.Deserialize<List<ChatMessage>>(stored)!;
  Assert.DoesNotContain(native,m=>m.Role==ChatRole.User&&m.Text.Length>0);
  Assert.Contains(native.SelectMany(m=>m.Contents),c=>c is FunctionResultContent r&&r.CallId==callId);
  probe.Snapshots.Clear();await agent.SendAsync(chat,Guid.NewGuid(),"核对保存结果");
  var history=Assert.Single(probe.Snapshots);
  var callIndex=Array.FindIndex(history,m=>m.TryGetProperty("tool_calls",out var calls)&&calls.EnumerateArray().Any(c=>c.GetProperty("id").GetString()==callId));
  Assert.True(callIndex>=0);Assert.Equal(callId,history[callIndex+1].GetProperty("tool_call_id").GetString());
  Assert.Single(history,m=>m.TryGetProperty("tool_call_id",out var id)&&id.GetString()==callId);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Two_group_members_confirming_the_same_card_save_once_and_can_retry_the_receipt()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"scope-race");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"多人确认",[peer.Id]));await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var p=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);
  async Task<Guid?> Confirm(AgentService agent){try{return await agent.ConfirmAsync(group,p.Id,p.Hash);}catch(RuleViolation){return null;}}
  var results=await Task.WhenAll(Confirm(f.Agent),Confirm(peer.Agent));Assert.Contains(results,id=>id is not null);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal(await f.Agent.ConfirmAsync(group,p.Id,p.Hash),await peer.Agent.ConfirmAsync(group,p.Id,p.Hash));
 });
 [PostgreSqlFact]public Task A_group_message_arriving_during_startup_does_not_invalidate_the_confirmation_snapshot()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"scope-arrival");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"准备时新消息",[peer.Id]));var appended=false;
  await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价",progress:async e=>{if(e.Kind=="started"&&!appended){appended=true;await peer.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"我也在查看这份报价");}});
  var p=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);await peer.Agent.RespondToProposalAsync(group,p.Id,p.Hash,true);var view=await peer.Agent.GetAsync(group);Assert.True(Assert.Single(view.Proposals).State=="confirmed",string.Join("\n",view.Turns.Select(t=>t.Error)));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 sealed class ApprovalScopeProbe(IAgentModel inner):IAgentModel
 {
  public List<string> Requests=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){Requests.Add(JsonSerializer.Serialize(messages));return inner.CompleteAsync(connection,messages,tools,token);}
 }
}
