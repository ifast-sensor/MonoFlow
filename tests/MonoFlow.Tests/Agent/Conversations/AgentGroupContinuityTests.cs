using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Group_failed_turn_keeps_completed_evidence_and_membership_change_excludes_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new FailedGroupBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"继续处理",[]));var turn=Guid.NewGuid();
  await agent.SendAsync(group,turn,"读取产品后超限");Assert.Equal("failed",(await agent.GetAsync(group)).Turns.Single().State);
  for(var i=0;i<4;i++)await agent.SendGroupMessageAsync(group,Guid.NewGuid(),"补充讨论 "+i);
  var continuation=Guid.NewGuid();await agent.SendGroupMessageAsync(group,continuation,"继续",mentions:[ConversationMention.Xiaoyi]);await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[continuation],f.User);Assert.Contains("AGENT-P",brain.Continuation);Assert.Contains("tool_call_id",brain.Continuation);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results r JOIN agent_turns t ON t.id=r.turn_id WHERE t.conversation_id=@group AND r.tool='search_products'",new{group}));
  var peer=await GroupUser(f,"continuity-peer");await peer.Agent.SetPreferenceAsync("direct");await agent.InviteAsync(group,peer.Id);await agent.SendAsync(group,Guid.NewGuid(),"按当前成员继续");Assert.DoesNotContain("AGENT-P",brain.Continuation);
 });
 [PostgreSqlFact]public Task Group_exchange_delete_enforces_authorship_and_owner_and_preserves_title_and_saved_business()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var member=await GroupUser(f,"delete-member");await member.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"保留群聊名称",[member.Id]));var own=Guid.NewGuid();var others=Guid.NewGuid();
  await member.Agent.SendGroupMessageAsync(group,own,"删除本人消息");await f.Agent.SendGroupMessageAsync(group,others,"群主消息");await Assert.ThrowsAsync<RuleViolation>(()=>member.Agent.DeleteExchangeAsync(group,others));await member.Agent.DeleteExchangeAsync(group,own);
  Assert.Equal(others,Assert.Single((await f.Agent.GetAsync(group)).Turns).Id);Assert.Equal("保留群聊名称",(await f.Agent.GetAsync(group)).Conversation.Title);
  var requested=Guid.NewGuid();await member.Agent.SendAsync(group,requested,"准备报价",default,f.User);var proposal=Assert.Single((await f.Agent.GetAsync(group)).Proposals);await f.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash);
  f.Model.Mode="text";await f.Agent.RespondToProposalAsync(group,proposal.Id,proposal.Hash,true);
  var last=(await member.Agent.GetAsync(group)).Turns.Last();Assert.Equal(proposal.Id,last.ContinuationProposalId);await member.Agent.DeleteExchangeAsync(group,last.Id);
  Assert.DoesNotContain((await f.Agent.GetAsync(group)).Turns,t=>t.Id==requested||t.Id==last.Id);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  var newer=Guid.NewGuid();await member.Agent.SendGroupMessageAsync(group,newer,"群主可删除");await f.Agent.DeleteExchangeAsync(group,newer);await f.Agent.DeleteExchangeAsync(group,others);Assert.Equal("保留群聊名称",(await f.Agent.GetAsync(group)).Conversation.Title);
 });
 [PostgreSqlFact]public Task Group_dissolve_uses_session_file_cleanup_and_blocks_during_running_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"清理群聊",[]));var turn=Guid.NewGuid();var bytes=Encoding.UTF8.GetBytes("group attachment");
  await f.Agent.SendAsync(group,turn,"附件说明",uploads:[new(Guid.NewGuid(),"group.txt",bytes.Length,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),()=>new MemoryStream(bytes))]);var file=Assert.Single((await f.Agent.GetAsync(group)).Turns.Single().Attachments);
  f.Model.During=async()=>{await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.CloseGroupAsync(group));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DeleteExchangeAsync(group,turn));};await f.Agent.SendAsync(group,Guid.NewGuid(),"处理中");f.Model.During=null;
  await f.Agent.CloseGroupAsync(group);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.GetAsync(group));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files WHERE id=@Id",file));Assert.Equal("",await f.Sql.ExecuteScalarAsync<string>("SELECT maf_state_json FROM agent_conversations WHERE id=@group",new{group}));
 });
 [PostgreSqlFact]public Task Group_long_context_reuses_personal_compaction_path()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET context_window=32000");var probe=new ContextProbeModel(f.Model){AnswerOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"长群聊",[]));var first=Guid.NewGuid();await agent.SendAsync(group,first,"first");await SeedLongContext(f,first,true);probe.Snapshots.Clear();
  await agent.SendAsync(group,Guid.NewGuid(),"继续当前任务");Assert.Equal("ready",(await agent.GetAsync(group)).Turns.Last().State);Assert.NotEmpty(probe.Summaries);Assert.Contains(probe.Snapshots.SelectMany(s=>s),m=>Content(m).Contains("继续当前任务",StringComparison.Ordinal));Assert.True(probe.Snapshots.SelectMany(s=>s).Where(m=>m.GetProperty("role").GetString()!="system").Sum(m=>Content(m).Length)<32000);
 });
 // Leave headroom for the always-available composition schema; this tests checkpoint reuse, not capacity exhaustion.
 [PostgreSqlFact]public Task Group_mention_after_long_history_preserves_the_actual_batch_and_speaker_once()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET context_window=48000");var probe=new ContextProbeModel(f.Model){AnswerOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe),tokenCounter:new MonoFlow.Infrastructure.AgentTokenCounter());var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"本次发言保护",[]));var first=Guid.NewGuid();await agent.SendAsync(group,first,"first");await SeedLongContext(f,first,true);probe.Snapshots.Clear();probe.Summaries.Clear();
  var message=Guid.NewGuid();const string content="J20 是 3M 的，底座是 30x30";await agent.SendGroupMessageAsync(group,message,content,mentions:[ConversationMention.Xiaoyi]);await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[message],f.User);
  Assert.Equal("ready",(await agent.GetAsync(group)).Turns.Last().State);Assert.Single(probe.Summaries);var sent=Assert.Single(probe.Snapshots);var user=sent.Last(m=>m.GetProperty("role").GetString()=="user");using var batch=JsonDocument.Parse(Content(user));var source=Assert.Single(batch.RootElement.GetProperty("messages").EnumerateArray());Assert.Equal(content,source.GetProperty("content").GetString());Assert.Equal(f.User,source.GetProperty("authorId").GetGuid());Assert.Equal(message,source.GetProperty("id").GetGuid());Assert.Single(source.GetProperty("mentions").EnumerateArray());Assert.Single(sent,m=>m.GetProperty("role").GetString()=="user"&&Content(m).Contains(content));
  // 自然语言确认的运行时事实也携带原文；它不是第二条群聊输入。
  var confirmationFact=Assert.Single(sent,m=>m.GetProperty("role").GetString()=="system"&&Content(m).Contains("confirmationMessages")&&Content(m).Contains(content));Assert.Contains(message.ToString(),Content(confirmationFact));
  probe.Summaries.Clear();probe.Snapshots.Clear();var next=Guid.NewGuid();await agent.SendGroupMessageAsync(group,next,"按刚才说明继续",mentions:[ConversationMention.Xiaoyi]);await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[next],f.User);Assert.Equal("ready",(await agent.GetAsync(group)).Turns.Last().State);Assert.Empty(probe.Summaries);
 });
 [PostgreSqlFact]public Task Product_overview_and_requested_sections_page_without_authorizing_unread_specifications()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var specs=Enumerable.Range(1,25).Select(i=>new ProductSpecification{Id=Guid.NewGuid(),ProductId=f.Product,Code="PAGED-"+i,Name="规格 "+i,Active=true}).ToArray();await f.Workspace.SaveSpecificationsAsync(f.Product,product.Version,specs);
  object Patch(ProductSpecification spec,string name)=>new{id=spec.Id,name};
  var probe=new HistoryProbe();probe.Plan(new("get_product",new{id=f.Product}),new("prepare_product_specifications",new{id=f.Product,specifications=new[]{Patch(specs[0],"未读规格不允许修改")}}),new("get_product",new{id=f.Product,sections=new[]{"specifications"},page=1}),new("get_products",new{ids=new[]{f.Product},sections=new[]{"specifications"},page=2}),new("prepare_product_specifications",new{id=f.Product,specifications=new[]{Patch(specs[0],"首项"),Patch(specs[^1],"尾项")}}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按需核对规格");
  Assert.Single(probe.Results[0].GetProperty("specifications").EnumerateArray());Assert.False(probe.Results[0].GetProperty("sections").GetProperty("specifications").GetProperty("included").GetBoolean());Assert.Equal("blocked",probe.Results[1].GetProperty("status").GetString());Assert.Equal(20,probe.Results[2].GetProperty("specifications").GetArrayLength());var page2=Assert.Single(probe.Results[3].GetProperty("items").EnumerateArray());Assert.Equal(6,page2.GetProperty("specifications").GetArrayLength());Assert.False(page2.GetProperty("sections").GetProperty("specifications").GetProperty("hasMore").GetBoolean());Assert.Single((await agent.GetAsync(chat)).Proposals);
 });
 sealed class FailedGroupBrain:IAgentModel
 {
  int call;public string Continuation="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){
   if(call++==0)return Task.FromResult(new AgentModelReply("",new("read","search_products","{\"search\":\"AGENT-P\"}")));
   if(call==2)throw new RuleViolation("simulated capacity failure","context_capacity");
   Continuation=JsonSerializer.Serialize(messages);return Task.FromResult(new AgentModelReply("已继续，未重复查询。"));
  }
 }
}
