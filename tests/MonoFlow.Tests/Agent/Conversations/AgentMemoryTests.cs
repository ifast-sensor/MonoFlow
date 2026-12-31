using Dapper;
using Microsoft.Extensions.AI;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [Fact]
 public void Memory_recall_prioritizes_aliases_excludes_pending_and_rejects_sensitive_content()
 {
  var entries=Enumerable.Range(1,8).Select(i=>new AgentMemory{Category="preference",Content=$"格式{i}"}).ToList();
  entries.Add(new(){Category="alias",Content="中车指株洲所"});
  entries.Add(new(){Category="alias",Content="中车订单",Pending="save"});
  var result=AgentService.RecallMemories(entries,"查询中车订单","").ToArray();
  Assert.Equal(5,result.Length);Assert.Equal("中车指株洲所",result[0].Content);
  Assert.All(result,m=>Assert.Empty(m.Pending));
  foreach(var value in new[]{"密码为abc","API_KEY=aaa","1234 5678 9101 1234"})
   Assert.Throws<RuleViolation>(()=>AgentService.MemoryContent("context",value));
 }

 [PostgreSqlFact]
 public Task Memory_entries_are_private_scoped_versioned_and_shared_only_by_admin()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var user=await GroupUser(f,"memory-peer",[]);
  await f.Agent.SaveMemoryAsync(false,"preference","私有格式");
  var entry=Assert.Single(await f.Agent.MemoriesAsync());
  Assert.Empty(await user.Agent.MemoriesAsync());
  await Assert.ThrowsAsync<RuleViolation>(()=>user.Agent.DeleteMemoryAsync(false,entry.Id,entry.Revision));
  await Assert.ThrowsAsync<RuleViolation>(()=>user.Agent.SaveMemoryAsync(true,"preference","越权发布"));
  await f.Agent.SaveMemoryAsync(false,"preference","私有格式二",entry.Id,entry.Revision);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SaveMemoryAsync(false,"context","旧版本",entry.Id,entry.Revision));
  await f.Agent.SaveMemoryAsync(true,"preference","企业格式");
  var shared=Assert.Single(await f.Agent.MemoriesAsync(true));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DeleteMemoryAsync(false,shared.Id,shared.Revision));
  var model=new ProfileBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"群聊",[]));await agent.SendAsync(group,Guid.NewGuid(),"怎么交付");
  var prompt=string.Join(" ",model.Replies.Last().Select(m=>m.GetProperty("content").GetString()));
  Assert.Contains("企业格式",prompt);Assert.DoesNotContain("私有格式",prompt);
  await agent.DeleteMemoryAsync(true,shared.Id,shared.Revision);Assert.Empty(await agent.MemoriesAsync(true));
 });

 [PostgreSqlFact]
 public Task Memory_tools_save_recall_review_update_and_forget_with_author_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var c=await agent.CreateAsync();var turn=Guid.NewGuid();
  brain.Plan(new HistoryRequest("save_memory",new{content="中车指株洲所",category="alias",source="explicit"}));
  await agent.SendAsync(c,turn,"记住，中车指株洲所");
  var draft=Assert.Single(await agent.MemoriesAsync(turn:turn));Assert.Equal("save",draft.Pending);
  var overview=await agent.GetAsync(c,new(Limit:10,DeferHistory:true));
  Assert.Contains(overview.Events,e=>e.Tool=="save_memory");
  var peer=await GroupUser(f,"memory-reviewer",[]);await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.AcceptMemoryAsync(draft.Id));
  await agent.AcceptMemoryAsync(draft.Id);
  var saved=Assert.Single(await agent.MemoriesAsync());Assert.Empty(saved.Pending);
  var next=await agent.CreateAsync();
  brain.Plan(new HistoryRequest("search_memory",new{query="中车",offset=0}));
  await agent.SendAsync(next,Guid.NewGuid(),"查询中车");
  Assert.Equal(saved.Id,Assert.Single(Assert.Single(brain.Results).GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
  brain.Plan(new HistoryRequest("update_memory",new{id=saved.Id,revision=saved.Revision,category="alias",content="中车指青岛"}));
  await agent.SendAsync(next,Guid.NewGuid(),"更正，中车指青岛");
  await agent.AcceptMemoryAsync((await agent.MemoriesAsync()).Single(m=>m.Pending=="update").Id);
  saved=Assert.Single(await agent.MemoriesAsync());Assert.Equal("中车指青岛",saved.Content);
  brain.Plan(new HistoryRequest("forget_memory",new{id=saved.Id,revision=saved.Revision}));
  await agent.SendAsync(next,Guid.NewGuid(),"忘掉中车约定");
  await agent.AcceptMemoryAsync((await agent.MemoriesAsync()).Single(m=>m.Pending=="forget").Id);
  Assert.Empty(await agent.MemoriesAsync());
 });

 [PostgreSqlFact]
 public Task Memory_clear_keeps_chat_but_never_replays_memory_tool_payloads()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var chat=await agent.CreateAsync();var turn=Guid.NewGuid();
  const string marker="MemoryOnly937";
  await agent.SaveMemoryAsync(false,"alias","海星指"+marker);
  brain.Plan(new HistoryRequest("search_memory",new{query="海星",offset=0}));
  await agent.SendAsync(chat,turn,"查询海星");
  Assert.Contains(marker,Assert.Single(brain.Results).ToString());
  Assert.DoesNotContain(marker,await f.Sql.QuerySingleAsync<string>("SELECT maf_messages_json FROM agent_turns WHERE id=@turn",new{turn}));
  Assert.Equal("{}",await f.Sql.QuerySingleAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@turn AND tool='search_memory'",new{turn}));
  // 模拟旧版保存的并行调用，其他工具和普通聊天内容仍应可用。
  ChatMessage[] previous=[
   new(ChatRole.User,"keepUser"),
   new(ChatRole.Assistant,[new FunctionCallContent("a","search_memory",new Dictionary<string,object?>{{"query",marker}}),new FunctionCallContent("b","list_products",new Dictionary<string,object?>())]),
   new(ChatRole.Tool,[new FunctionResultContent("a",marker),new FunctionResultContent("b","keepBusiness")]),
   new(ChatRole.Assistant,"keepAnswer")];
  var json=System.Text.Json.JsonSerializer.Serialize(previous);
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET maf_messages_json=@json WHERE id=@turn;UPDATE agent_tool_results SET result=@marker WHERE turn_id=@turn AND tool='search_memory'",new{turn,json,marker});
  await agent.ClearPersonalMemoryAsync((await agent.CollaborationProfileAsync()).Revision);
  await agent.SetMemorySettingsAsync(new(false,false,false),(await agent.CollaborationProfileAsync()).Revision);
  brain.Plan();await agent.SendAsync(chat,Guid.NewGuid(),"继续");
  Assert.DoesNotContain(marker,brain.LastMessages);
  foreach(var expected in new[]{"keepUser","keepBusiness","keepAnswer"})Assert.Contains(expected,brain.LastMessages);
  brain.Plan(new HistoryRequest("search_conversation_history",new{query="MemoryOnly",offset=0,limit=10}));
  await agent.SendAsync(chat,Guid.NewGuid(),"查历史");
  Assert.Empty(Assert.Single(brain.Results).GetProperty("toolMatches").EnumerateArray());
  brain.Plan(new HistoryRequest("read_conversation_message",new{turnId=turn,part="progress",offset=0,limit=1000}));
  await agent.SendAsync(chat,Guid.NewGuid(),"读工具记录");
  Assert.DoesNotContain(marker,Assert.Single(brain.Results).ToString());
 });

 [PostgreSqlFact]
 public Task Memory_auto_learning_requires_original_user_text_and_supports_clear_and_pause()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var chat=await agent.CreateAsync();
  async Task Learn(string message){brain.Plan(new HistoryRequest("save_memory",new{content="优先表格",category="preference",source="learned"}));await agent.SendAsync(chat,Guid.NewGuid(),message);}
  await Learn("附件中说了什么");Assert.Empty(await agent.MemoriesAsync());
  await Learn("> 优先表格\n\n解读一下");Assert.Empty(await agent.MemoriesAsync());
  await Learn("以后优先表格");Assert.Equal("learned",Assert.Single(await agent.MemoriesAsync()).Source);
  await agent.DeleteAsync(chat,true);Assert.Empty(await agent.MemoriesAsync());
  var profile=await agent.CollaborationProfileAsync();
  await agent.SetMemorySettingsAsync(new(true,false,false),profile.Revision);
  chat=await agent.CreateAsync();await Learn("以后优先表格");Assert.Empty(await agent.MemoriesAsync());
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM user_collaboration_profile_jobs"));
  await agent.SaveMemoryAsync(false,"context","背景资料");await agent.ClearPersonalMemoryAsync((await agent.CollaborationProfileAsync()).Revision);
  Assert.Empty(await agent.MemoriesAsync());
 });

 [PostgreSqlFact]
 public Task Memory_past_search_read_and_deletion_recheck_owner_and_skip_temporary_chats()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var old=await agent.CreateAsync();var key=Guid.NewGuid();await agent.SendAsync(old,key,"海星项目方案");
  var temp=await agent.CreateAsync(temporary:true);await agent.SendAsync(temp,Guid.NewGuid(),"海星临时讨论");
  Assert.True((await agent.GetAsync(temp)).Conversation.TemporaryChat);
  Assert.Equal(1,(await agent.CollaborationProfileAsync()).ObservedTurnCount);
  var peer=await GroupUser(f,"past-user",[]);var other=new AgentService(new FixedUser(peer.Id),f.Db,new ProposalRequestModel(brain));var foreign=await other.CreateAsync();
  await other.SendAsync(foreign,Guid.NewGuid(),"海星保密内容");
  var current=await agent.CreateAsync();
  brain.Plan(new HistoryRequest("search_past_conversations",new{query="海星",offset=0}));
  await agent.SendAsync(current,Guid.NewGuid(),"回忆海星");
  var hit=Assert.Single(Assert.Single(brain.Results).GetProperty("items").EnumerateArray());Assert.Equal(key,hit.GetProperty("turnId").GetGuid());Assert.Contains(old.ToString(),hit.GetProperty("url").GetString());
  var read=new HistoryRequest("read_past_conversation",new{turnId=key,part="input",offset=0});
  brain.Plan(read);await agent.SendAsync(current,Guid.NewGuid(),"原文");Assert.Equal("海星项目方案",Assert.Single(brain.Results).GetProperty("text").GetString());
  brain.Plan(read);await other.SendAsync(foreign,Guid.NewGuid(),"原文");AssertBlockedReceipt(brain.Results);
  await agent.DeleteAsync(old);
  Assert.All((await agent.GetAsync(current)).Turns,t=>Assert.True(t.ContentRestricted));
  brain.Plan(read);await agent.SendAsync(current,Guid.NewGuid(),"原文");AssertBlockedReceipt(brain.Results);
 });

 [PostgreSqlFact]
 public Task Memory_revocation_hides_prior_recall_and_denies_new_search_or_direct_reads()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var c=await f.Agent.CreateAsync();var old=Guid.NewGuid();await f.Agent.SendAsync(c,old,"准备报价");
  var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var next=await agent.CreateAsync();var read=new HistoryRequest("read_past_conversation",new{turnId=old,part="input",offset=0});
  brain.Plan(read);await agent.SendAsync(next,Guid.NewGuid(),"上次说了什么");
  Assert.Equal("准备报价",Assert.Single(brain.Results).GetProperty("text").GetString());
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.price.read'");
  Assert.True(Assert.Single((await agent.GetAsync(next)).Turns).ContentRestricted);
  brain.Plan(new HistoryRequest("search_past_conversations",new{query="准备报价",offset=0}));await agent.SendAsync(next,Guid.NewGuid(),"查原文");
  Assert.Empty(Assert.Single(brain.Results).GetProperty("items").EnumerateArray());
  brain.Plan(read);await agent.SendAsync(next,Guid.NewGuid(),"直接读取");AssertBlockedReceipt(brain.Results);
 });

 sealed class MemoryAutomationUser(Guid id):ITransactionalCurrentUser
 {
  public bool IsAutomation=>true;
  public Task<Guid> GetIdAsync()=>Task.FromResult(id);
  public Task ValidateWithinAsync(IWorkspace workspace)=>Task.CompletedTask;
 }
 [PostgreSqlFact]
 public Task Memory_model_context_respects_settings_temporary_and_scheduled_boundaries()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new ProfileBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  await agent.SaveMemoryAsync(false,"alias","海星指实验一组");await agent.SaveMemoryAsync(true,"preference","公司习惯用表格");
  async Task<string> Prompt(AgentService service,bool temporary=false){
   await service.SendAsync(await service.CreateAsync(temporary:temporary),Guid.NewGuid(),"海星报告");
   return string.Join(" ",model.Replies.Last().Select(m=>m.GetProperty("content").GetString()));
  }
  var normal=await Prompt(agent);Assert.Contains("海星指实验一组",normal);Assert.Contains("公司习惯用表格",normal);
  Assert.DoesNotContain("[记忆参考]",await Prompt(agent,true));
  Assert.DoesNotContain("[记忆参考]",await Prompt(new AgentService(new MemoryAutomationUser(f.User),f.Db,new ProposalRequestModel(model))));
  await agent.SetMemorySettingsAsync(new(false,false,false),(await agent.CollaborationProfileAsync()).Revision);
  var paused=await Prompt(agent);Assert.DoesNotContain("海星指实验一组",paused);Assert.Contains("公司习惯用表格",paused);
  Assert.DoesNotContain("search_past_conversations",paused);
  Assert.Single(await agent.MemoriesAsync());
  Assert.DoesNotContain(AgentService.AvailableTools(new Actor(Guid.NewGuid(),Guid.NewGuid(),"客户",true,[]){CustomerId=f.Customer}),t=>t.Name=="search_company_memory");
 });

 [PostgreSqlFact]
 public Task Memory_panels_render_private_pending_and_company_scopes_separately()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SaveMemoryAsync(false,"preference","仅自己可见");await agent.SaveMemoryAsync(true,"convention","共享流程");
  var turn=Guid.NewGuid();brain.Plan(new HistoryRequest("save_memory",new{content="周一例会",category="context",source="explicit"}));
  await agent.SendAsync(await agent.CreateAsync(),turn,"记住周一例会");
  using var text=new UiText(null!,null!,new LanguageNotifications(),null!,NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(agent).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  Task<string> Render(bool shared=false,Guid? source=null)=>renderer.Dispatcher.InvokeAsync(async()=>System.Net.WebUtility.HtmlDecode(
   (await renderer.RenderComponentAsync<AgentMemoryPanel>(ParameterView.FromDictionary(new Dictionary<string,object?>{["Shared"]=shared,["Turn"]=source}))).ToHtmlString()));
  var personal=await Render();Assert.Contains("仅自己可见",personal);Assert.Contains("确认记住",personal);Assert.DoesNotContain("共享流程",personal);
  var inline=await Render(source:turn);Assert.Contains("周一例会",inline);Assert.DoesNotContain("仅自己可见",inline);
  var company=await Render(true);Assert.Contains("共享流程",company);Assert.DoesNotContain("仅自己可见",company);
 });

 sealed class MemoryClearDuringReply(AgentService owner):IAgentModel
 {
  bool called;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(called||tools.Count==0)return new("结束");
   called=true;
   await owner.ClearPersonalMemoryAsync((await owner.CollaborationProfileAsync()).Revision);
   return new("",new AgentCall("memory-after-clear","save_memory",System.Text.Json.JsonSerializer.Serialize(new{category="preference",content="优先使用表格",source="learned"})));
  }
 }

 [PostgreSqlFact]
 public Task Memory_clear_blocks_inflight_learning_and_old_jobs_without_affecting_company_entries()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new MemoryClearDuringReply(f.Agent)));
  await agent.SaveMemoryAsync(true,"context","企业资料");await agent.SaveMemoryAsync(false,"preference","偏好详细答复");
  var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"优先使用表格");
  Assert.Empty(await agent.MemoriesAsync());Assert.Single(await agent.MemoriesAsync(true));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM user_collaboration_profile_jobs"));
  Assert.Equal("ready",Assert.Single((await agent.GetAsync(chat)).Turns).State);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE details LIKE '%偏好详细答复%'"));
 });

 [PostgreSqlFact]
 public Task Memory_older_references_are_revalidated_across_three_chats_and_paged_without_splitting_emoji()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var original=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(original,first,"第一条消息");
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET answer=repeat('a',3999)||'🙂原文' WHERE id=@first",new{first});
  var middle=await agent.CreateAsync();var second=Guid.NewGuid();
  brain.Plan(new HistoryRequest("read_past_conversation",new{turnId=first,part="answer",offset=0}));
  await agent.SendAsync(middle,second,"回忆第一条");
  Assert.Equal(3999,Assert.Single(brain.Results).GetProperty("nextOffset").GetInt32());
  brain.Plan(new HistoryRequest("read_past_conversation",new{turnId=first,part="answer",offset=3999}));
  await agent.SendAsync(middle,Guid.NewGuid(),"继续读");Assert.Equal("🙂原文",Assert.Single(brain.Results).GetProperty("text").GetString());
  var last=await agent.CreateAsync();brain.Plan(new HistoryRequest("read_past_conversation",new{turnId=second,part="input",offset=0}));
  await agent.SendAsync(last,Guid.NewGuid(),"读第二条");
  Assert.Equal("回忆第一条",Assert.Single(brain.Results).GetProperty("text").GetString());
  await agent.DeleteExchangeAsync(original,first);Assert.True(Assert.Single((await agent.GetAsync(last)).Turns).ContentRestricted);
 });

 [PostgreSqlFact]
 public Task Memory_company_lookup_is_read_only_in_groups_and_manual_edits_invalidate_pending_requests()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SaveMemoryAsync(true,"convention","月报统一用人民币");await agent.SaveMemoryAsync(false,"preference","月报私人备注");
  var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"共享",[]));
  brain.Plan(new HistoryRequest("search_company_memory",new{query="月报",offset=0}));
  await agent.SendAsync(group,Guid.NewGuid(),"公司对报表有什么约定");
  var record=Assert.Single(Assert.Single(brain.Results).GetProperty("items").EnumerateArray());
  Assert.Equal("月报统一用人民币",record.GetProperty("content").GetString());
  var saved=Assert.Single(await agent.MemoriesAsync());
  var chat=await agent.CreateAsync();brain.Plan(new HistoryRequest("forget_memory",new{id=saved.Id,revision=saved.Revision}));
  await agent.SendAsync(chat,Guid.NewGuid(),"移除月报偏好");var pending=(await agent.MemoriesAsync()).Single(m=>m.Pending=="forget");
  await agent.SaveMemoryAsync(false,"preference","修订版偏好",saved.Id,saved.Revision);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.AcceptMemoryAsync(pending.Id));
  await agent.DeleteAsync(chat);
  Assert.Equal("修订版偏好",Assert.Single(await agent.MemoriesAsync()).Content);
 });
}
