using System.Text.Json;
using Dapper;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static string[] UserInputs(IReadOnlyList<object> messages)=>messages.Select(m=>JsonSerializer.SerializeToElement(m)).Where(m=>m.GetProperty("role").GetString()=="user").Select(m=>m.GetProperty("content").GetString()??"").Select(text=>text.StartsWith("{")&&JsonDocument.Parse(text).RootElement.TryGetProperty("content",out var value)?value.GetString()??"":text).ToArray();
 sealed class LiveInputBrain:IAgentModel
 {
  public readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public readonly List<IReadOnlyList<object>> Requests=[];public bool Tool=false;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Requests.Add(messages);if(Requests.Count==1){Started.TrySetResult();await Release.Task.WaitAsync(token);if(Tool)return new("",new("help-call","usage_help","{\"topic\":\"overview\"}"));}
   return new("已按当前要求整理回复。");
  }
 }
 [PostgreSqlFact]public Task Multiple_supplements_are_injected_once_in_order_into_the_same_private_or_group_run()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var group in new[]{false,true}){
   var brain=new LiveInputBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
   var chat=group?await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"连续补充",[])):await f.Agent.CreateAsync();await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"请整理",!group,f.User,[]),group);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
   try{
    var additions=Enumerable.Range(1,3).Select(i=>new ConversationComposerSubmission(Guid.NewGuid(),"补充要求"+i,!group,f.User,[])).ToArray();
    foreach(var addition in additions)await runs.SendAsync(identity,chat,addition,group);await runs.SendAsync(identity,chat,additions[1],group);
    var waiting=await f.Agent.GetAsync(chat);Assert.Single(waiting.Turns,t=>t.InvokeAgent);foreach(var addition in additions)Assert.False(ConversationTurnMetadata.InputReceived(Assert.Single(waiting.Turns,t=>t.Id==addition.Key)));
    brain.Release.TrySetResult();await WaitRun(runs,chat);Assert.Equal(2,brain.Requests.Count);var inputs=UserInputs(brain.Requests.Last());Assert.Equal(additions.Select(a=>a.Text),inputs.Where(t=>additions.Any(a=>a.Text==t)));
    var completed=await f.Agent.GetAsync(chat);Assert.Single(completed.Turns,t=>t.InvokeAgent);foreach(var addition in additions)Assert.True(ConversationTurnMetadata.InputReceived(Assert.Single(completed.Turns,t=>t.Id==addition.Key)));
   }finally{brain.Release.TrySetResult();await WaitRun(runs,chat);}
  }
 });
 sealed class SteeringBusinessBrain(IAgentModel inner):IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
   =>UserInputs(messages).Contains("先不要保存")?Task.FromResult(new AgentModelReply("已暂停保存，等待你的下一步要求。")):inner.CompleteAsync(c,messages,tools,token);
 }
 [PostgreSqlFact]public Task Live_input_after_confirmation_continues_without_replaying_the_saved_operation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  var brain=new LiveInputBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
  try{
   await runs.ConfirmAsync(identity,proposal);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));Assert.True(runs.CanAppend(chat,f.User));await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"回复简洁一些",true,f.User,[]),false);brain.Release.TrySetResult();await WaitRun(runs,chat);
   var view=await f.Agent.GetAsync(chat);Assert.Equal("confirmed",Assert.Single(view.Proposals).State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.True(ConversationTurnMetadata.InputReceived(view.Turns.Single(t=>!t.InvokeAgent)));Assert.Contains("回复简洁一些",UserInputs(brain.Requests.Last()));Assert.Equal(2,brain.Requests.Count);
  }finally{brain.Release.TrySetResult();await WaitRun(runs,chat);}
 });
 [PostgreSqlFact]public Task Live_input_prevents_an_already_generated_automatic_commit_from_saving()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new SteeringBusinessBrain(new ProposalRequestModel(f.Model));await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};var chat=await f.Agent.CreateAsync();await f.Agent.SetConfirmationModeAsync(chat,"automatic");
  var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  runs.Progress+=(_,e)=>{if(e.Kind=="tool_started"&&e.Tool=="commit_proposal"){started.TrySetResult();release.Task.GetAwaiter().GetResult();}};
  try{
   await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"准备报价并保存",true,f.User,[]),false);await started.Task.WaitAsync(TimeSpan.FromSeconds(10));await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"先不要保存",true,f.User,[]),false);release.TrySetResult();await WaitRun(runs,chat);
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));var view=await f.Agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single(t=>t.InvokeAgent).State);Assert.True(ConversationTurnMetadata.InputReceived(view.Turns.Single(t=>!t.InvokeAgent)));
   var receipts=await f.Db.RunAsync(async db=>await db.AgentToolResultsAsync(await db.ActorAsync(f.User),view.Turns.Single(t=>t.InvokeAgent).Id,true));Assert.Contains(receipts,r=>r.Result.Contains("new_input_pending"));
  }finally{release.TrySetResult();await WaitRun(runs,chat);}
 });
 [PostgreSqlFact]public Task Live_input_is_durable_deduplicated_and_continues_the_same_MAF_run()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new LiveInputBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
  var chat=await f.Agent.CreateAsync();var root=Guid.NewGuid();await runs.SendAsync(identity,chat,new(root,"整理产品规格",true,f.User,[]),false);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
  var addition=new ConversationComposerSubmission(Guid.NewGuid(),"只保留代表规格，不要保存",true,f.User,[]);
  try{
   await runs.SendAsync(identity,chat,addition,false);await runs.SendAsync(identity,chat,addition,false);
   var pending=await f.Agent.GetAsync(chat);var message=Assert.Single(pending.Turns,t=>!t.InvokeAgent);Assert.Equal(root,ConversationTurnMetadata.AppendedTo(message));Assert.False(ConversationTurnMetadata.InputReceived(message));Assert.Single(brain.Requests);
   await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(identity,chat,addition with{Text="同一标识不同内容"},false));
   brain.Release.TrySetResult();await WaitRun(runs,chat);var view=await f.Agent.GetAsync(chat);Assert.True(ConversationTurnMetadata.InputReceived(view.Turns.Single(t=>!t.InvokeAgent)));Assert.Equal("ready",view.Turns.Single(t=>t.InvokeAgent).State);Assert.Equal(2,brain.Requests.Count);
   Assert.Contains(addition.Text,UserInputs(brain.Requests[1]));Assert.Contains("整理产品规格",UserInputs(brain.Requests[1]));
   var group=Assert.Single(ConversationReplyGroup.Build(view.Turns,view.Proposals));Assert.Equal(root,group.Last.Id);Assert.Single(group.Inputs);Assert.Equal(2,ConversationReplyGroup.ForDeletion(view.Turns,view.Proposals,root)!.Turns.Count);
   Assert.Equal(2,(await f.Agent.GetAsync(chat,new(Limit:1))).Turns.Count);
   var stored=await f.Sql.ExecuteScalarAsync<string>("SELECT maf_messages_json FROM agent_turns WHERE id=@root",new{root});Assert.Equal(1,(JsonSerializer.Deserialize<List<ChatMessage>>(stored!)??[]).Count(m=>m.MessageId==root+"/append/"+addition.Key));
   await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"继续整理",true,f.User,[]),false);await WaitRun(runs,chat);Assert.Single(UserInputs(brain.Requests.Last()),text=>text==addition.Text);
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));await f.Agent.DeleteExchangeAsync(chat,root);Assert.DoesNotContain((await f.Agent.GetAsync(chat)).Turns,t=>t.Id==addition.Key);
  }finally{brain.Release.TrySetResult();await WaitRun(runs,chat);}
 });
 [PostgreSqlFact]public Task Live_group_input_reuses_the_current_reply_instead_of_queuing_another()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new LiveInputBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"追加验证",[]));
  await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"请帮我整理",false,f.User,[]),true);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
  try{var addition=new ConversationComposerSubmission(Guid.NewGuid(),"只保留代表规格",false,f.User,[]);await runs.SendAsync(identity,chat,addition,true);brain.Release.TrySetResult();await WaitRun(runs,chat);var view=await f.Agent.GetAsync(chat);Assert.Single(view.Turns,t=>t.InvokeAgent);Assert.True(ConversationTurnMetadata.InputReceived(view.Turns.Single(t=>t.Id==addition.Key)));Assert.Equal(2,brain.Requests.Count);}
  finally{brain.Release.TrySetResult();await WaitRun(runs,chat);}
 });
 [PostgreSqlFact]public Task Live_input_after_login_renewal_reuses_private_and_group_runs_but_rejects_expired_sessions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var group in new[]{false,true}){
   var brain=new LiveInputBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();
   var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
   var chat=group?await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"续期插话验证",[])):await f.Agent.CreateAsync();
   await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"请帮我整理产品",!group,f.User,[]),group);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
   try{
    var addition=new ConversationComposerSubmission(Guid.NewGuid(),"只整理在售产品",!group,f.User,[]);
    await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(identity with{SessionVersion=0,ExpiresAt=DateTimeOffset.UtcNow.AddMinutes(-1)},chat,addition,group));
    var renewed=identity with{ExpiresAt=identity.ExpiresAt.AddHours(1)};
    await runs.SendAsync(renewed,chat,addition,group);await runs.SendAsync(renewed,chat,addition,group);
    var pending=await f.Agent.GetAsync(chat);Assert.Single(pending.Turns,t=>t.InvokeAgent);Assert.Equal(pending.Turns.Single(t=>t.InvokeAgent).Id,group?ConversationTurnMetadata.ReceivedByTurn(pending.Turns.Single(t=>t.Id==addition.Key)):ConversationTurnMetadata.AppendedTo(pending.Turns.Single(t=>t.Id==addition.Key)));
    brain.Release.TrySetResult();await WaitRun(runs,chat);Assert.Equal(2,brain.Requests.Count);Assert.Single(UserInputs(brain.Requests.Last()),text=>text==addition.Text);
   }finally{brain.Release.TrySetResult();await WaitRun(runs,chat);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await runs.StopAsync(timeout.Token);}
  }
 });
 [PostgreSqlFact]public Task Stopped_live_input_remains_visible_as_unprocessed()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new LiveInputBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};var chat=await f.Agent.CreateAsync();await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"任务",true,f.User,[]),false);await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
  await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"补充要求",true,f.User,[]),false);await runs.StopAsync(identity,chat);await WaitRun(runs,chat);var view=await f.Agent.GetAsync(chat);Assert.False(ConversationTurnMetadata.InputReceived(view.Turns.Single(t=>!t.InvokeAgent)));Assert.Equal("failed",view.Turns.Single(t=>t.InvokeAgent).State);
 });
 [PostgreSqlFact]public Task Live_input_during_a_tool_preserves_its_result_and_new_attachment()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new LiveInputBrain{Tool=true};brain.Release.TrySetResult();var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await agent.CreateAsync();var root=Guid.NewGuid();var input=new AgentRunInput();
  var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var work=agent.SendAsync(chat,root,"介绍用法",progress:async e=>{if(e.Kind=="tool_started"){started.TrySetResult();await release.Task;}},liveInput:input);
  try{
   await started.Task.WaitAsync(TimeSpan.FromSeconds(10));var bytes=System.Text.Encoding.UTF8.GetBytes("只保留代表规格");var file=new ConversationUpload(Guid.NewGuid(),"补充.txt",bytes.Length,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),()=>new MemoryStream(bytes));
   Assert.True(await input.AppendAsync(new(Guid.NewGuid(),"同时参考附件",[file],[])));release.TrySetResult();await work.WaitAsync(TimeSpan.FromSeconds(10));var view=await agent.GetAsync(chat);Assert.Single(view.Events,e=>e.Kind=="tool_completed");Assert.True(ConversationTurnMetadata.InputReceived(view.Turns.Single(t=>!t.InvokeAgent)));Assert.Single(view.Turns.Single(t=>!t.InvokeAgent).Attachments);
   Assert.Contains(brain.Requests.Last(),m=>JsonSerializer.SerializeToElement(m).GetProperty("role").GetString()=="tool");Assert.Contains("同时参考附件",UserInputs(brain.Requests.Last()));
  }finally{release.TrySetResult();await work;}
 });
}

public sealed class AgentRunInputTests
{
 [Fact]public async Task Cancelling_request_preparation_stops_waiting_for_the_input_gate()
 {
  var input=new AgentRunInput();var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var write=input.WriteAsync(async()=>{entered.TrySetResult();await release.Task;return true;});await entered.Task;var inspected=false;
  using var stop=new CancellationTokenSource();
  try{var waiting=input.InspectAsync(()=>{inspected=true;return Task.FromResult(true);},stop.Token);Assert.False(waiting.IsCompleted);stop.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>waiting);Assert.False(inspected);}
  finally{release.TrySetResult();await write;}
  Assert.True(await input.InspectAsync(()=>Task.FromResult(true)));
 }
 [Fact]public async Task Persisting_a_group_supplement_and_its_admission_are_atomic_against_business_writes()
 {
  var input=new AgentRunInput();input.Open(_=>{input.Received();return Task.CompletedTask;});var saving=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var append=input.SaveAndAppendAsync(async()=>{saving.TrySetResult();await release.Task;return true;},new(Guid.NewGuid(),"",[],[]){StoredGroupMessage=true});await saving.Task;
  var writes=0;var write=input.WriteAsync(()=>Task.FromResult(++writes));Assert.False(write.IsCompleted);release.TrySetResult();Assert.True(await append);var error=await Assert.ThrowsAsync<RuleViolation>(()=>write);Assert.Equal("new_input_pending",error.Code);Assert.Equal(0,writes);
 }
 sealed class CharacterCounter:IAgentTokenCounter{public int Count(ModelConnection c,IReadOnlyList<object> m,IReadOnlyList<AgentTool> t)=>JsonSerializer.Serialize(m).Length;}
 [Fact]public async Task Compaction_protects_original_task_all_supplements_and_prior_commit_receipts()
 {
  var turn=Guid.NewGuid();var original=new ChatMessage(ChatRole.User,"original task"){MessageId=turn+"/user"};var first=new ChatMessage(ChatRole.User,"first correction"){MessageId=turn+"/append/"+Guid.NewGuid()};var latest=new ChatMessage(ChatRole.User,"latest correction"){MessageId=turn+"/append/"+Guid.NewGuid()};
  var call=new ChatMessage(ChatRole.Assistant,[new FunctionCallContent("saved","commit_proposal",new Dictionary<string,object?>())]);var receipt=new ChatMessage(ChatRole.Tool,[new FunctionResultContent("saved","{\"businessSaved\":true}")]);
  var history=Enumerable.Range(0,20).SelectMany(i=>new[]{new ChatMessage(ChatRole.User,new string('q',300)),new ChatMessage(ChatRole.Assistant,new string('a',300))}).Concat([original,call,receipt,first,latest]).ToArray();
  var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://fixture.invalid",Model="fixture",Ciphertext="fixture",ContextWindow=5000};var result=await AgentRequestContext.PrepareAsync(history,null,connection,new CharacterCounter(),null,default,protectedTurn:turn);
  foreach(var request in new[]{original,first,latest})Assert.Contains(result,m=>m.MessageId==request.MessageId);Assert.Contains(result,m=>m.Contents.OfType<FunctionCallContent>().Any(c=>c.CallId=="saved"));Assert.Contains(result,m=>m.Contents.OfType<FunctionResultContent>().Any(c=>c.CallId=="saved"));Assert.True(result.Count<history.Length);
  var restored=AgentRequestContext.PreserveRequests([latest],[original,first,latest]);Assert.Equal(new[]{original,first,latest},restored);
 }
 [Fact]public async Task Ending_admission_and_new_input_are_serialized_and_unseen_input_blocks_writes()
 {
  var input=new AgentRunInput();input.Open(_=>{input.Received();return Task.CompletedTask;});Assert.True(await input.AppendAsync(new(Guid.NewGuid(),"新要求",[],[])));Assert.False(await input.TryCloseAsync());var writes=0;
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>input.WriteAsync(()=>Task.FromResult(++writes)));Assert.Equal("new_input_pending",error.Code);Assert.Equal(0,writes);
  input.Observe(1);Assert.Equal(1,await input.WriteAsync(()=>Task.FromResult(++writes)));Assert.True(await input.TryCloseAsync());Assert.False(await input.AppendAsync(new(Guid.NewGuid(),"结束之后",[],[])));
 }
 [Fact]public async Task Failure_before_session_creation_releases_waiting_submitters()
 {
  var input=new AgentRunInput();var waiting=input.AppendAsync(new(Guid.NewGuid(),"消息",[],[]));Assert.False(waiting.IsCompleted);await input.CloseAsync();Assert.False(await waiting);
 }
}
