using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Native_evidence_survives_more_than_eight_turns_without_requery_or_business_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();brain.Plan(new HistoryRequest("list_products",new{search="",status="active",page=1}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var conversation=await agent.CreateAsync();await agent.SendAsync(conversation,Guid.NewGuid(),"读取目录");
  brain.Plan();for(var i=0;i<9;i++)await agent.SendAsync(conversation,Guid.NewGuid(),"继续讨论 "+i);
  Assert.Contains("list_products",brain.LastMessages);Assert.Contains("AGENT-P",brain.LastMessages);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results r JOIN agent_turns t ON t.id=r.turn_id WHERE t.conversation_id=@conversation AND r.tool<>'search_tools'",new{conversation}));
  Assert.Empty((await agent.GetAsync(conversation)).Proposals);
 });

 [PostgreSqlFact]
 public Task History_search_finds_tool_receipts_without_relying_on_message_text()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();var old=Guid.NewGuid();
  brain.Plan(new HistoryRequest("list_products",new{search="",status="active",page=1}));await agent.SendAsync(c,old,"读取目录");
  brain.Plan(new HistoryRequest("search_conversation_history",new{query="AGENT-P",offset=0,limit=10}));await agent.SendAsync(c,Guid.NewGuid(),"查回执");
  var found=Assert.Single(brain.Results);Assert.Equal(0,found.GetProperty("total").GetInt32());var hit=Assert.Single(found.GetProperty("toolMatches").EnumerateArray());Assert.Equal(old,hit.GetProperty("turnId").GetGuid());Assert.Equal("list_products",hit.GetProperty("tool").GetString());Assert.True(hit.GetProperty("round").GetInt32()>0);Assert.Contains("AGENT-P",hit.GetProperty("excerpt").GetString());
  brain.Plan(new HistoryRequest("read_conversation_message",new{turnId=old,part="progress",round=hit.GetProperty("round").GetInt32(),offset=0,limit=8000}));await agent.SendAsync(c,Guid.NewGuid(),"读取回执原文");Assert.Contains("AGENT-P",Assert.Single(brain.Results).GetProperty("text").GetString());
 });

 [PostgreSqlFact]
 public Task History_recent_answers_skip_failed_turns_and_progress_never_nests_readbacks()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var chat=await agent.CreateAsync();var answered=Guid.NewGuid();var failed=Guid.NewGuid();
  await agent.SendAsync(chat,answered,"先给方案");
  await agent.SendAsync(chat,failed,"按照旧单处理");
  // 模拟旧版失败回合，含一个很大的原始回执、一次检索及一次回读。
  await f.Sql.ExecuteAsync("""
   UPDATE agent_turns SET state='failed',answer='' WHERE id=@failed;
   INSERT INTO agent_tool_results(company_id,turn_id,round,tool,arguments,result,outline_json)
   SELECT t.company_id,t.id,r.n,r.tool,'{}',json_build_object('value',r.body)::text,'{}'
   FROM agent_turns t CROSS JOIN (VALUES (101,'get_order',repeat('x',163110)),(102,'search_conversation_history','nested_marker'),(103,'read_conversation_message','nested_marker')) r(n,tool,body)
   WHERE t.id=@failed
   """,new{failed});
  var current=Guid.NewGuid();
  brain.Plan(new("search_conversation_history",new{query="",answersOnly=true,offset=0,limit=1}),
   new("search_conversation_history",new{query="nested_marker",offset=0,limit=5}),
   new("read_conversation_message",new{turnId=failed,part="progress",offset=0,limit=8000}),
   new("read_conversation_message",new{turnId=failed,part="progress",round=101,offset=0,limit=5000}),
   new("read_conversation_message",new{turnId=current,part="progress",offset=0,limit=8000}));
  await agent.SendAsync(chat,current,"继续");
  Assert.Contains("recentReceipts",brain.LastMessages);Assert.Contains("lastAnswer",brain.LastMessages);
  Assert.Equal(answered,Assert.Single(brain.Results[0].GetProperty("items").EnumerateArray()).GetProperty("turnId").GetGuid());
  Assert.Empty(brain.Results[1].GetProperty("toolMatches").EnumerateArray());
  var index=brain.Results[2].GetProperty("text").GetString()!;
  Assert.True(index.Length<1000);Assert.Contains("get_order",index);Assert.DoesNotContain("nested_marker",index);
  Assert.Equal(5000,brain.Results[3].GetProperty("nextOffset").GetInt32());Assert.False(brain.Results[3].TryGetProperty("readback",out _));
  Assert.DoesNotContain("read_conversation_message",brain.Results[4].GetProperty("text").GetString());
  Assert.DoesNotContain("search_conversation_history",brain.Results[4].GetProperty("text").GetString());
  brain.Plan(new HistoryRequest("read_conversation_message",new{turnId=failed,part="progress",round=103,offset=0,limit=100}));
  await agent.SendAsync(chat,Guid.NewGuid(),"查旧检索副本");AssertBlockedReceipt(brain.Results);
 });

 [PostgreSqlFact]
 public Task History_tools_find_and_page_originals_without_replaying_or_crossing_conversations()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();var old=Guid.NewGuid();var original="线缆长度明确为 2 米，来源 contract.pdf 第 5 页。"+new string('甲',1500)+"末尾约定";await agent.SendAsync(c,old,original);
  var elsewhere=await agent.CreateAsync();var hidden=Guid.NewGuid();await agent.SendAsync(elsewhere,hidden,"线缆其他会话秘密");
  brain.Plan(new HistoryRequest("search_conversation_history",new{query="线缆",offset=0,limit=10}),new HistoryRequest("read_conversation_message",new{turnId=old,part="input",offset=0,limit=1000}),new HistoryRequest("read_conversation_message",new{turnId=old,part="input",offset=1000,limit=1000}));
  await agent.SendAsync(c,Guid.NewGuid(),"线缆：请回查原约定，不要保存");Assert.Equal("ready",(await agent.GetAsync(c)).Turns.Last().State);var found=brain.Results[0];Assert.Equal(1,found.GetProperty("total").GetInt32());Assert.Equal(old,Assert.Single(found.GetProperty("items").EnumerateArray()).GetProperty("turnId").GetGuid());
  Assert.Equal(original,brain.Results[1].GetProperty("text").GetString()+brain.Results[2].GetProperty("text").GetString());Assert.Equal(1000,brain.Results[1].GetProperty("nextOffset").GetInt32());Assert.Equal(JsonValueKind.Null,brain.Results[2].GetProperty("nextOffset").ValueKind);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  brain.Plan(new HistoryRequest("read_conversation_message",new{turnId=hidden,part="input",offset=0,limit=1000}));await agent.SendAsync(c,Guid.NewGuid(),"读取其他会话的已知标识");Assert.Equal("ready",(await agent.GetAsync(c)).Turns.Last().State);AssertBlockedReceipt(brain.Results);
 });

 [PostgreSqlFact]
 public Task History_read_returns_actual_confirmed_outcome_and_not_another_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var c=await f.Agent.CreateAsync();var old=Guid.NewGuid();await f.Agent.SendAsync(c,old,"准备报价");var p=Assert.Single((await f.Agent.GetAsync(c)).Proposals);await f.Agent.ConfirmAsync(c,p.Id,p.Hash);
  var brain=new HistoryProbe();brain.Plan(new HistoryRequest("read_conversation_message",new{turnId=old,part="answer",offset=0,limit=8000}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(c,Guid.NewGuid(),"上一轮确认后的情况");var result=Assert.Single(brain.Results);var outcome=Assert.Single(result.GetProperty("outcomes").EnumerateArray());Assert.Equal("confirmed",outcome.GetProperty("state").GetString());Assert.True(outcome.GetProperty("businessSaved").GetBoolean());Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]
 public Task History_recall_enforces_group_join_cutoff_for_search_and_known_ids()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var brain=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"历史边界",[]));var hidden=Guid.NewGuid();await agent.SendAsync(group,hidden,"加入前保密约定");var peer=await GroupUser(f,"history-peer");await peer.Agent.SetPreferenceAsync("direct");await agent.InviteAsync(group,peer.Id);
  var company=await f.Sql.ExecuteScalarAsync<Guid>("SELECT company_id FROM agent_turns WHERE id=@hidden",new{hidden});await f.Sql.ExecuteAsync("INSERT INTO agent_tool_results(company_id,turn_id,round,tool,arguments,result,outline_json) VALUES(@company,@hidden,1,'search_customers','{}',@result,'{}')",new{company,hidden,result="{\"items\":[{\"name\":\"保密约定\"}]}"});
  brain.Plan(new HistoryRequest("search_conversation_history",new{query="保密约定",offset=0,limit=10}));await agent.SendAsync(group,Guid.NewGuid(),"查找旧约定");var found=Assert.Single(brain.Results);Assert.Equal(0,found.GetProperty("total").GetInt32());Assert.Empty(found.GetProperty("toolMatches").EnumerateArray());
  brain.Plan(new HistoryRequest("read_conversation_message",new{turnId=hidden,part="input",offset=0,limit=1000}));await agent.SendAsync(group,Guid.NewGuid(),"读取旧消息标识");AssertBlockedReceipt(brain.Results);Assert.Equal("ready",(await agent.GetAsync(group)).Turns.Last().State);
 });

 [PostgreSqlFact]
 public Task History_recall_rechecks_common_business_visibility_even_if_grants_did_not_change()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,p.Code=="customer.view"?DataScope.Owner:DataScope.All)).ToList();var peer=await GroupUser(f,"history-owner",grants);await peer.Agent.SetPreferenceAsync("direct");await f.Sql.ExecuteAsync("UPDATE customers SET owner_id=@id WHERE id=@customer",new{id=peer.Id,customer=f.Customer});var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"范围变化",[peer.Id]));var old=Guid.NewGuid();await f.Agent.SendAsync(group,old,"保密报价约定");Assert.Equal("ready",(await f.Agent.GetAsync(group)).Turns.Last().State);
  await f.Sql.ExecuteAsync("UPDATE customers SET owner_id=@id WHERE id=@customer",new{id=f.User,customer=f.Customer});var brain=new HistoryProbe();brain.Plan(new HistoryRequest("search_conversation_history",new{query="保密报价约定",offset=0,limit=10}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(group,Guid.NewGuid(),"查历史");Assert.Equal(0,Assert.Single(brain.Results).GetProperty("total").GetInt32());
  brain.Plan(new HistoryRequest("read_conversation_message",new{turnId=old,part="answer",offset=0,limit=8000}));await agent.SendAsync(group,Guid.NewGuid(),"查原文");AssertBlockedReceipt(brain.Results);Assert.Equal("ready",(await agent.GetAsync(group)).Turns.Last().State);
 });
 static void AssertBlockedReceipt(IEnumerable<JsonElement> results){var receipt=Assert.Single(results);Assert.Equal("blocked",receipt.GetProperty("status").GetString());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());Assert.False(receipt.TryGetProperty("text",out _));Assert.False(receipt.TryGetProperty("items",out _));}
 sealed record HistoryRequest(string Tool,object Arguments);
 sealed class HistoryProbe:IAgentModel
 {
  readonly Queue<HistoryRequest> requests=new();public List<JsonElement> Results=[];public string LastMessages="";
  public void Plan(params HistoryRequest[] steps){requests.Clear();foreach(var step in steps)requests.Enqueue(step);Results.Clear();}
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   LastMessages=JsonSerializer.Serialize(messages);if(tools.Count==0)return Task.FromResult(new AgentModelReply("保留原约定，未保存。"));
   var last=JsonSerializer.SerializeToElement(messages.Last());if(last.GetProperty("role").GetString()=="tool")Results.Add(JsonDocument.Parse(last.GetProperty("content").GetString()!).RootElement.Clone());
   return Task.FromResult(requests.TryDequeue(out var step)?new AgentModelReply("",new AgentCall(Guid.NewGuid().ToString(),step.Tool,JsonSerializer.Serialize(step.Arguments))):new AgentModelReply("已核对历史参考，没有执行业务写入。"));
  }
 }
}
