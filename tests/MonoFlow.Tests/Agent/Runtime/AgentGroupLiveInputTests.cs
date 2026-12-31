using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static AgentRunIdentity GroupIdentity(Guid id,long version=1)=>new(id,version){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
 [PostgreSqlFact]public Task Group_attention_during_commit_keeps_parallel_results_latest_proposal_state_and_loaded_tools()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"receipt-peer");await peer.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"回执与插话",[peer.Id]));await f.Agent.SetConfirmationModeAsync(chat,"automatic");
  var brain=new GroupReceiptBrain(new ProposalRequestModel(f.Model));var sessions=new BackgroundSessions(f.User);sessions.OtherUsers.Add(peer.Id);await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();
  var saved=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  runs.Progress+=(_,e)=>{if(e.Kind=="tool_completed"&&e.Tool=="commit_proposal"){saved.TrySetResult();release.Task.GetAwaiter().GetResult();}};
  try{
   await runs.SendAsync(GroupIdentity(f.User,f.SessionVersion),chat,new(Guid.NewGuid(),"准备报价并保存",false,f.User,[]),true);await saved.Task.WaitAsync(TimeSpan.FromSeconds(15));
   await runs.SendAsync(GroupIdentity(peer.Id),chat,new(Guid.NewGuid(),"保存结果简洁说一下",false,peer.Id,[]),true);release.TrySetResult();await WaitRun(runs,chat);
   Assert.True(brain.Checked,brain.Failure+"\n"+JsonSerializer.Serialize((await f.Agent.GetAsync(chat)).Turns.Select(t=>new{t.State,t.Error})));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Single((await f.Agent.GetAsync(chat)).Turns,t=>t.InvokeAgent);
  }finally{release.TrySetResult();await WaitRun(runs,chat);}
 });
 sealed class GroupReceiptBrain(IAgentModel inner):IAgentModel
 {
  public bool Checked;public string Failure="";string? commitId;string[] retained=[];
  public async Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(commitId is not null){try{
    var json=messages.Select(m=>JsonSerializer.SerializeToElement(m)).ToArray();
    var results=json.Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();
    var receipt=JsonDocument.Parse(results.Single(m=>m.GetProperty("tool_call_id").GetString()==commitId).GetProperty("content").GetString()!).RootElement;
    Assert.True(receipt.GetProperty("businessSaved").GetBoolean());Assert.Contains(results,m=>m.GetProperty("tool_call_id").GetString()=="parallel-help");
    Assert.Contains("保存结果简洁说一下",UserInputs(messages));
    var facts=string.Join("\n",json.Where(m=>m.GetProperty("role").GetString()=="system").Select(Content));
    var start=facts.IndexOf("[本轮运行时事实]\n",StringComparison.Ordinal)+"[本轮运行时事实]\n".Length;
    var state=JsonDocument.Parse(facts[start..].Split('\n')[0]).RootElement;Assert.Equal("group",state.GetProperty("conversationKind").GetString());
    Assert.Contains(state.GetProperty("priorProposals").EnumerateArray(),p=>p.GetProperty("proposalId").GetGuid()==receipt.GetProperty("proposalId").GetGuid()&&p.GetProperty("businessSaved").GetBoolean());
    Assert.All(retained,n=>Assert.Contains(tools,t=>t.Name==n));Checked=true;return new("已保存，按你的补充简洁回复。");
   }catch(Exception ex){Failure=ex.ToString();throw;}}
   var reply=await inner.CompleteAsync(connection,messages,tools,token);
   if(reply.Call is {Name:"commit_proposal"} call){commitId=call.Id;retained=tools.Select(t=>t.Name).ToArray();return new(""){Calls=[call,new("parallel-help","usage_help","{\"topic\":\"overview\"}")]};}
   return reply;
  }
 }
 [PostgreSqlFact]public Task Other_group_members_supplement_the_same_run_with_real_authors_and_independent_deletion()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"live-peer");await peer.Agent.SetPreferenceAsync("direct");var second=await GroupUser(f,"second-live-peer");await second.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"多人插话",[peer.Id,second.Id]));
  var brain=new LiveInputBrain();var sessions=new BackgroundSessions(f.User);sessions.OtherUsers.UnionWith([peer.Id,second.Id]);await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();var root=Guid.NewGuid();
  await runs.SendAsync(GroupIdentity(f.User,f.SessionVersion),chat,new(root,"讨论方案",false,f.User,[]),true);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
  var addition=new ConversationComposerSubmission(Guid.NewGuid(),"只整理方案，不要保存",false,peer.Id,[]){Mentions=[ConversationMention.Xiaoyi]};
  try{
   Assert.True(runs.CanAppend(chat,peer.Id,true));Assert.False(runs.CanStop(chat,peer.Id));await Task.WhenAll(runs.SendAsync(GroupIdentity(peer.Id),chat,addition,true),runs.SendAsync(GroupIdentity(second.Id),chat,new(Guid.NewGuid(),"第二位同事的补充",false,second.Id,[]),true));await runs.SendAsync(GroupIdentity(peer.Id),chat,addition,true);
   var view=await f.Agent.GetAsync(chat);var run=Assert.Single(view.Turns,t=>t.InvokeAgent);var message=Assert.Single(view.Turns,t=>t.Id==addition.Key);Assert.Equal(peer.Id,message.AuthorId);Assert.Null(ConversationTurnMetadata.AppendedTo(message));Assert.Equal(run.Id,ConversationTurnMetadata.ReceivedByTurn(message));Assert.False(ConversationTurnMetadata.InputReceived(message));Assert.Equal(f.User,runs.Executor(chat));
   await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(GroupIdentity(peer.Id),chat,addition with{Text="篡改重复消息"},true));
   brain.Release.TrySetResult();await WaitRun(runs,chat);view=await f.Agent.GetAsync(chat);Assert.Single(view.Turns,t=>t.InvokeAgent);Assert.True(ConversationTurnMetadata.InputReceived(view.Turns.Single(t=>t.Id==addition.Key)));Assert.Equal(2,brain.Requests.Count);Assert.Contains("第二位同事的补充",UserInputs(brain.Requests.Last()));
   var body=brain.Requests.Last().Select(m=>JsonSerializer.SerializeToElement(m)).Where(m=>m.GetProperty("role").GetString()=="user").Select(Content).Single(t=>t.Contains(addition.Text));using var json=JsonDocument.Parse(body);Assert.Equal(peer.Id,json.RootElement.GetProperty("authorId").GetGuid());Assert.Equal("live-peer",json.RootElement.GetProperty("authorName").GetString());
   var probe=new ContextProbeModel(f.Model){AnswerOnly=true};await new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe)).SendAsync(chat,Guid.NewGuid(),"继续讨论");Assert.Single(UserInputs(probe.Snapshots.Single().Select(x=>(object)x).ToArray()),t=>t==addition.Text);
   var deleted=ConversationReplyGroup.ForDeletion(view.Turns,view.Proposals,root)!;Assert.DoesNotContain(deleted.Turns,t=>t.Id==addition.Key);await f.Agent.DeleteExchangeAsync(chat,root);Assert.Contains((await peer.Agent.GetAsync(chat)).Turns,t=>t.Id==addition.Key);
  }finally{brain.Release.TrySetResult();await WaitRun(runs,chat);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await runs.QuiesceAsync(timeout.Token);}
 });
 [PostgreSqlFact]public Task Group_supplement_after_confirmation_continues_without_replaying_the_saved_operation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"confirmation-live-peer");await peer.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"确认后插话",[peer.Id]));await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  var brain=new LiveInputBrain();var sessions=new BackgroundSessions(f.User);sessions.OtherUsers.Add(peer.Id);await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();
  try{await runs.ConfirmAsync(GroupIdentity(f.User,f.SessionVersion),proposal);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));await runs.SendAsync(GroupIdentity(peer.Id),chat,new(Guid.NewGuid(),"回复简洁一些",false,peer.Id,[]),true);brain.Release.TrySetResult();await WaitRun(runs,chat);var view=await f.Agent.GetAsync(chat);Assert.Equal("confirmed",Assert.Single(view.Proposals).State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Contains("回复简洁一些",UserInputs(brain.Requests.Last()));Assert.Equal(2,brain.Requests.Count);
   var probe=new ContextProbeModel(f.Model){AnswerOnly=true};await new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe)).SendAsync(chat,Guid.NewGuid(),"接着回复");Assert.Single(UserInputs(probe.Snapshots.Single().Select(x=>(object)x).ToArray()),t=>t=="回复简洁一些");}
  finally{brain.Release.TrySetResult();await WaitRun(runs,chat);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await runs.QuiesceAsync(timeout.Token);}
 });
 [PostgreSqlFact]public Task Other_member_supplement_blocks_a_generated_automatic_commit_before_it_saves()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"stop-save-peer");await peer.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"提交前补充",[peer.Id]));await f.Agent.SetConfirmationModeAsync(chat,"automatic");
  var sessions=new BackgroundSessions(f.User);sessions.OtherUsers.Add(peer.Id);var brain=new SteeringBusinessBrain(new ProposalRequestModel(f.Model));await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();
  var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  runs.Progress+=(_,e)=>{if(e.Kind=="tool_started"&&e.Tool=="commit_proposal"){started.TrySetResult();release.Task.GetAwaiter().GetResult();}};
  try{
   await runs.SendAsync(GroupIdentity(f.User,f.SessionVersion),chat,new(Guid.NewGuid(),"准备报价并保存",false,f.User,[]),true);await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
   await runs.SendAsync(GroupIdentity(peer.Id),chat,new(Guid.NewGuid(),"先不要保存",false,peer.Id,[]),true);release.TrySetResult();await WaitRun(runs,chat);
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));var view=await f.Agent.GetAsync(chat);Assert.All(view.Proposals,p=>{Assert.Equal(f.User,p.RequestedBy);Assert.Equal(f.User,p.ExecutorUserId);});
   var message=Assert.Single(view.Turns,t=>t.Input=="先不要保存");Assert.Equal(peer.Id,message.AuthorId);Assert.True(ConversationTurnMetadata.InputReceived(message));
  }finally{release.TrySetResult();await WaitRun(runs,chat);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await runs.QuiesceAsync(timeout.Token);}
 });
 [PostgreSqlFact]public Task Removing_a_member_after_supplement_does_not_deliver_old_audience_context_to_another_request()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"removed-live-peer");await peer.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"变更边界",[peer.Id]));var brain=new LiveInputBrain();var sessions=new BackgroundSessions(f.User);sessions.OtherUsers.Add(peer.Id);await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();
  await runs.SendAsync(GroupIdentity(f.User,f.SessionVersion),chat,new(Guid.NewGuid(),"讨论方案",false,f.User,[]),true);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
  try{await runs.SendAsync(GroupIdentity(peer.Id),chat,new(Guid.NewGuid(),"未送入模型的补充",false,peer.Id,[]),true);await f.Agent.RemoveMemberAsync(chat,peer.Id);brain.Release.TrySetResult();await WaitRun(runs,chat);Assert.Single(brain.Requests);Assert.Equal("failed",(await f.Agent.GetAsync(chat)).Turns.Single(t=>t.InvokeAgent).State);}
  finally{brain.Release.TrySetResult();await WaitRun(runs,chat);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await runs.QuiesceAsync(timeout.Token);}
 });
 [PostgreSqlFact]public Task Group_supplements_validate_login_membership_and_keep_attachment_authorization()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"attachment-peer");var outsider=await GroupUser(f,"outsider");await peer.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"群附件补充",[peer.Id]));
  var brain=new LiveInputBrain();await using var provider=BackgroundProvider(f,brain,new(f.User),realSessions:true);var runs=provider.GetRequiredService<AgentRunService>();var auth=provider.GetRequiredService<IAuthenticationService>();
  async Task<AgentRunIdentity> Login(Guid user,DateTimeOffset expires){var version=await f.Sql.ExecuteScalarAsync<long>("SELECT security_version FROM users WHERE id=@user",new{user});var identity=new AgentRunIdentity(user,version){ExpiresAt=expires};await auth.CreateSessionAsync(identity.SessionId,user,version,expires);return identity;}
  var ownerLogin=await Login(f.User,DateTimeOffset.UtcNow.AddHours(1));var peerLogin=await Login(peer.Id,DateTimeOffset.UtcNow.AddHours(1));var outsiderLogin=await Login(outsider.Id,DateTimeOffset.UtcNow.AddHours(1));var expiredLogin=await Login(peer.Id,DateTimeOffset.UtcNow.AddMinutes(-1));
  await runs.SendAsync(ownerLogin,chat,new(Guid.NewGuid(),"讨论方案",false,f.User,[]),true);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
  try{
   var bad=new ConversationComposerSubmission(Guid.NewGuid(),"不应进入",false,peer.Id,[]);Assert.Equal("session_expired",(await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(expiredLogin,chat,bad,true))).Code);await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(outsiderLogin,chat,bad,true));
   var bytes=Encoding.UTF8.GetBytes("群讨论参考");var file=new ConversationUpload(Guid.NewGuid(),"群补充.txt",bytes.Length,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),()=>new MemoryStream(bytes));var addition=new ConversationComposerSubmission(Guid.NewGuid(),"参考这份附件",false,peer.Id,[file]);
   await runs.SendAsync(peerLogin with{ExpiresAt=DateTimeOffset.UtcNow.AddMinutes(-1)},chat,addition,true);var view=await f.Agent.GetAsync(chat);Assert.Single(view.Turns.Single(t=>t.Id==addition.Key).Attachments);Assert.DoesNotContain(view.Turns,t=>t.Id==bad.Key);
   await auth.RevokeSessionAsync(peerLogin.SessionId,peer.Id);Assert.Equal("session_revoked",(await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(peerLogin,chat,bad,true))).Code);
   brain.Release.TrySetResult();await WaitRun(runs,chat);Assert.Contains(addition.Text,UserInputs(brain.Requests.Last()));
  }finally{brain.Release.TrySetResult();await WaitRun(runs,chat);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await runs.QuiesceAsync(timeout.Token);}
 });
 [PostgreSqlFact]public Task Group_messages_wait_for_a_database_busy_turn_and_are_answered_once_in_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var peer=await GroupUser(f,"busy-group-peer");await peer.Agent.SetPreferenceAsync("direct");
  var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"群聊排队",[peer.Id]));
  var earlier=new LiveInputBrain();var next=new LiveInputBrain();
  var previous=new AgentService(new FixedUser(f.User),f.Db,earlier);
  var previousId=Guid.NewGuid();var work=previous.SendAsync(chat,previousId,"先处理这一条");
  await using var provider=BackgroundProvider(f,next,new(f.User));
  var runs=provider.GetRequiredService<AgentRunService>();var identity=GroupIdentity(f.User,f.SessionVersion);
  var queued=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  runs.GroupChanged+=id=>{if(id==chat&&runs.Notice(id)?.Phase==GroupReplyPhase.Queued)queued.TrySetResult();};
  var first=new ConversationComposerSubmission(Guid.NewGuid(),"继续处理",false,f.User,[]);
  var second=new ConversationComposerSubmission(Guid.NewGuid(),"请说明原因",false,f.User,[]);
  var timeout=TimeSpan.FromSeconds(15);
  try{
   await earlier.Started.Task.WaitAsync(timeout);
   await runs.SendAsync(identity,chat,first,true);
   await queued.Task.WaitAsync(timeout);
   await runs.SendAsync(identity,chat,second,true);
   await runs.SendAsync(identity,chat,first,true); // Transport retry of the saved message.
   Assert.Equal(GroupReplyPhase.Queued,runs.Notice(chat)?.Phase);
   Assert.Equal("",runs.Status(chat)?.Error);Assert.False(next.Started.Task.IsCompleted);
   earlier.Release.TrySetResult();await work.WaitAsync(timeout);
   await next.Started.Task.WaitAsync(timeout);next.Release.TrySetResult();await WaitRun(runs,chat);
   var turns=(await f.Agent.GetAsync(chat)).Turns;
   Assert.Equal(2,turns.Count(t=>!t.InvokeAgent));
   var reply=Assert.Single(turns,t=>t.InvokeAgent&&t.Id!=previousId);Assert.Equal("ready",reply.State);
   Assert.Equal(new[]{first.Key,second.Key},ConversationTurnMetadata.GroupMessageIds(reply));
  }finally{
   earlier.Release.TrySetResult();next.Release.TrySetResult();await work.WaitAsync(timeout);
   using var stop=new CancellationTokenSource(timeout);await runs.QuiesceAsync(stop.Token);
  }
 });
 [PostgreSqlFact]public Task Pending_group_batch_can_include_multiple_authors_without_multiple_replies()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"batch-peer");await peer.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"多人批次",[peer.Id]));var brain=new LiveInputBrain();var sessions=new BackgroundSessions(f.User);sessions.OtherUsers.Add(peer.Id);await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();
  var other=Guid.NewGuid();try{await runs.SendAsync(GroupIdentity(f.User,f.SessionVersion),chat,new(Guid.NewGuid(),"先讨论",false,f.User,[]),true);await runs.SendAsync(GroupIdentity(peer.Id),chat,new(other,"补充讨论",false,peer.Id,[]),true);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));brain.Release.TrySetResult();await WaitRun(runs,chat);var view=await f.Agent.GetAsync(chat);var run=Assert.Single(view.Turns,t=>t.InvokeAgent);var text=string.Join("\n",brain.Requests.SelectMany(r=>UserInputs(r)));Assert.Contains("先讨论",text);Assert.Contains("补充讨论",text);Assert.DoesNotContain(ConversationReplyGroup.ForDeletion(view.Turns,view.Proposals,other)!.Turns,t=>t.Id==run.Id);}
  finally{brain.Release.TrySetResult();await WaitRun(runs,chat);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await runs.QuiesceAsync(timeout.Token);}
 });
}
