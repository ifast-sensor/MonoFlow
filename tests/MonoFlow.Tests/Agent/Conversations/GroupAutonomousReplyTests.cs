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
 [PostgreSqlFact]public Task Historical_tool_compaction_is_hidden_without_deleting_execution_evidence()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"内部记录展示",[]));var id=Guid.NewGuid();await f.Agent.SendAsync(group,id,"查询产品");
  const string internalText="[Tool Calls] get_products:\n  - {\"items\":[{\"id\":\"internal-id\"}]}";
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET answer=@internalText WHERE id=@id",new{internalText,id});
  await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);await db.AppendAgentEventAsync(actor,new(id,100,1,"commentary","",internalText,"completed"));return true;});
  var view=await f.Agent.GetAsync(group);Assert.Empty(Assert.Single(view.Turns).Answer);Assert.DoesNotContain(view.Events,e=>e.Text==internalText);Assert.Equal(internalText,await f.Sql.ExecuteScalarAsync<string>("SELECT answer FROM agent_turns WHERE id=@id",new{id}));
  const string ordinary="{\"result\":\"用户需要的 JSON\"}";Assert.Equal(ordinary,AgentReplyText.ForDisplay(ordinary));
 });
 [PostgreSqlFact]public Task Echoed_tool_summary_is_not_streamed_and_is_replaced_by_a_readable_reply()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new InternalSummaryBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,model);var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"内部摘要回退",[]));var source=Guid.NewGuid();await agent.SendGroupMessageAsync(group,source,"查询产品",mentions:[ConversationMention.Xiaoyi]);var progress=new List<AgentProgressEvent>();
  await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[source],f.User,progress:e=>{progress.Add(e);return Task.CompletedTask;});var view=await agent.GetAsync(group);
  Assert.Equal("已核对产品资料。",view.Turns.Last().Answer);Assert.Equal("ready",view.Turns.Last().State);Assert.Equal(2,model.Calls);
  Assert.Equal("已核对产品资料。",string.Concat(progress.Where(e=>e.Kind=="text_delta").Select(e=>e.Text)));Assert.DoesNotContain(view.Events,e=>AgentReplyText.IsInternalSummary(e.Text));
 });
 sealed class InternalSummaryBrain:IAgentModel
 {
  public int Calls;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>Task.FromResult(new AgentModelReply(++Calls==1?"[Tool Calls] get_products: INTERNAL_JSON":"已核对产品资料。"));
 }
 [Theory][InlineData("[Tool Calls] get_products: {}")][InlineData("  [Tool Calls]\nget_products: {}")]
 public void Internal_summary_stream_is_hidden_even_when_every_character_arrives_separately(string value)
 {
  var filter=new AgentReplyText.StreamFilter();Assert.Empty(string.Concat(value.Select(c=>filter.Append(c.ToString())))+filter.Complete());Assert.True(filter.Internal);
  filter=new();const string json="{\"result\":\"用户需要的 JSON\"}";Assert.Equal(json,string.Concat(json.Select(c=>filter.Append(c.ToString())))+filter.Complete());
 }
 [Theory][InlineData("@",0)][InlineData("@小",0)][InlineData("hello @XIAOYI",6)][InlineData("hello @xia",6)][InlineData("email@xiaoyi",-1)][InlineData("@other",-1)][InlineData("@小易 quoted",-1)]
 public void Mention_candidates_accept_Chinese_and_English_without_matching_other_text(string text,int start)=>Assert.Equal(start,ConversationMentionInput.Find(text));

 [PostgreSqlFact]public Task Group_autonomous_silence_has_no_answer_or_reasoning_and_only_structured_mentions_require_a_reply()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ParticipationBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"自主回复",[]));
  var plain=Guid.NewGuid();await agent.SendGroupMessageAsync(group,plain,"复制的一句话：@小易 @Xiaoyi");var silent=Guid.NewGuid();var silentProgress=new List<AgentProgressEvent>();await agent.ReplyToGroupAsync(group,silent,[plain],f.User,progress:e=>{silentProgress.Add(e);return Task.CompletedTask;});
  var view=await agent.GetAsync(group);var turn=view.Turns.Single(t=>t.Id==silent);Assert.Equal("ready",turn.State);Assert.Empty(turn.Answer);Assert.Empty(turn.Error);Assert.Contains(view.Events,e=>e.TurnId==silent&&e.Status=="silent");Assert.DoesNotContain(view.Events,e=>e.TurnId==silent&&e.Kind=="reasoning");Assert.Equal(1,brain.Calls);
  var heartbeat=Assert.Single(silentProgress,e=>e.Kind=="model"&&e.Text=="模型正在思考");var silentEvent=Assert.Single(silentProgress,e=>e.Kind=="participation"&&e.Status=="silent");Assert.True(heartbeat.Sequence<silentEvent.Sequence);
  Assert.Contains(view.Events,e=>e.TurnId==silent&&e.Kind=="participation"&&e.Status=="running");Assert.Contains(view.Events,e=>e.TurnId==silent&&e.Kind=="participation"&&e.Status=="silent");
  var mentioned=Guid.NewGuid();await agent.SendGroupMessageAsync(group,mentioned,"帮我看看",mentions:[ConversationMention.Xiaoyi]);var answered=Guid.NewGuid();await agent.ReplyToGroupAsync(group,answered,[mentioned],f.User);
  view=await agent.GetAsync(group);Assert.Equal("收到，我来核对。",view.Turns.Single(t=>t.Id==answered).Answer);Assert.Contains(view.Events,e=>e.TurnId==answered&&e.Kind=="reasoning"&&e.Text=="先检查问题是否需要协助。");
  Assert.Contains("structured_mention",brain.LastContext);Assert.Contains("\"mentions\":[{\"type\":\"assistant\",\"id\":\"xiaoyi\"}]",brain.LastContext);Assert.DoesNotContain("skip_group_reply",brain.LastContext);
  Assert.False(await agent.SendGroupMessageAsync(group,mentioned,"帮我看看",mentions:[ConversationMention.Xiaoyi]));
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.SendGroupMessageAsync(group,mentioned,"帮我看看"));
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.SendGroupMessageAsync(group,Guid.NewGuid(),"伪造",mentions:[new("assistant","小易")]));
  Assert.Equal("帮我看看",Assert.Single(await agent.ListAsync()).Preview);
 });

 [PostgreSqlFact]public Task Group_chatter_and_autonomous_silence_preserve_pending_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"保留确认",[]));await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  var message=Guid.NewGuid();await f.Agent.SendGroupMessageAsync(group,message,"同事在讨论交期");var brain=new ParticipationBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,brain);await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[message],f.User);
  Assert.Equal("pending",Assert.Single((await agent.GetAsync(group)).Proposals).State);await f.Agent.RespondToProposalAsync(group,proposal.Id,proposal.Hash,true);
  var final=await agent.GetAsync(group);Assert.True(final.Proposals.Single().State=="confirmed",JsonSerializer.Serialize(new{State=final.Proposals.Single().State,final.Turns.Last().Error,final.Turns.Last().Answer,Steps=final.Events.Where(e=>e.TurnId==final.Turns.Last().Id).Take(8).Select(e=>new{e.Kind,e.Tool,e.Text})}));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]public Task Group_failed_automatic_reply_preserves_earlier_pending_proposal_and_rejects_nonshared_sources()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"权限和失败",[]));await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  var message=Guid.NewGuid();await f.Agent.SendGroupMessageAsync(group,message,"补充讨论");var brain=new ParticipationBrain{Fail=true};var agent=new AgentService(new FixedUser(f.User),f.Db,brain);await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[message],f.User);
  Assert.Equal("pending",Assert.Single((await agent.GetAsync(group)).Proposals).State);
  var peer=await GroupUser(f,"autonomous-peer");await peer.Agent.SetPreferenceAsync("direct");await f.Agent.InviteAsync(group,peer.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ReplyToGroupAsync(group,Guid.NewGuid(),[message],f.User));
 });

 [PostgreSqlFact]public Task Group_queue_batches_messages_and_accepts_chatter_while_the_model_is_running()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ParticipationBrain{Wait=true};await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"连续发言",[]));var first=Guid.NewGuid();var second=Guid.NewGuid();var third=Guid.NewGuid();
  using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
  try{
   await runs.SendAsync(identity,group,new(first,"第一句",false,f.User,[]),true);await runs.SendAsync(identity,group,new(second,"第二句",false,f.User,[]),true);
   await brain.Started.Task.WaitAsync(timeout.Token);Assert.True(runs.Status(group)!.Running);
   await runs.SendAsync(identity,group,new(third,"处理期间继续发言",false,f.User,[]),true);Assert.Equal(3,(await f.Agent.GetAsync(group)).Turns.Count(t=>!t.InvokeAgent));
   brain.Release.TrySetResult();
   await WaitRun(runs,group);
   var view=await f.Agent.GetAsync(group);Assert.Equal(2,brain.Calls);Assert.All(view.Turns.Where(t=>t.InvokeAgent),t=>Assert.Empty(t.Answer));
   var reply=Assert.Single(view.Turns,t=>t.InvokeAgent);using var metadata=JsonDocument.Parse(reply.PolicyJson);Assert.Equal(2,metadata.RootElement.GetProperty("groupMessageIds").GetArrayLength());Assert.True(ConversationTurnMetadata.InputReceived(view.Turns.Single(t=>t.Id==third)));
  }finally{brain.Release.TrySetResult();await runs.StopAsync(timeout.Token);}
 });

 sealed class ParticipationBrain:IAgentModel
 {
  public int Calls;public bool Fail,Wait;public string LastContext="";
  public TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>CompleteWithEventsAsync(c,messages,tools,_=>Task.CompletedTask,_=>Task.CompletedTask,token);
  public async Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> text,Func<AgentNativeEvent,Task> native,CancellationToken token)
  {
   Interlocked.Increment(ref Calls);LastContext=string.Join("\n",messages.Select(m=>JsonSerializer.SerializeToElement(m).GetProperty("content").ToString()));Started.TrySetResult();if(Wait)await Release.Task.WaitAsync(token);if(Fail)throw new RuleViolation("模拟模型失败");
   await native(new("r","model_reasoning","running",[]){Text="先检查问题是否需要协助。"});
   if(tools.Any(t=>t.Name=="skip_group_reply"))return new("",new("skip","skip_group_reply","{}"));
   await text("收到，我来核对。");return new("收到，我来核对。");
  }
 }
}
