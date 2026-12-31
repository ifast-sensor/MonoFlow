using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Framework_iteration_limit_stops_tool_execution_without_synthetic_closing_prompts()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,30);await f.Sql.ExecuteAsync("UPDATE agent_runtime_policies SET maximum_rounds=2");var brain=new RoundBudgetBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查询");var view=await agent.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.NotEmpty(view.Turns.Single().Answer);Assert.InRange(view.Events.Count(e=>e.Kind=="tool_completed"),1,2);Assert.DoesNotContain(brain.Requests.SelectMany(r=>r),m=>Content(m).Contains("剩余工具轮次有限")||Content(m).Contains("即将进入最后一轮整理"));Assert.Empty(view.Proposals);
 });

 // 撞线不是故障：已保存结果、待确认草稿和工具回执都保留，回合以已完成内容收尾。
 [PostgreSqlFact]public Task Reaching_the_round_budget_delivers_completed_work_and_keeps_the_draft_pending()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,30);await f.Sql.ExecuteAsync("UPDATE agent_runtime_policies SET maximum_rounds=4 WHERE company_id=(SELECT company_id FROM agent_runtime_policies LIMIT 1)");
  var agent=new AgentService(new FixedUser(f.User),f.Db,new BudgetDraftBrain());var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"准备报价后继续核对");
  var view=await agent.GetAsync(chat);var data=view.Turns.Single();
  Assert.Equal("ready",data.State);Assert.Equal("",data.Error);Assert.Contains("到了处理上限",data.Answer);Assert.Contains("待确认提案都在",data.Answer);
  var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);Assert.Equal(turn,proposal.TurnId);
  Assert.InRange(view.Events.Count(e=>e.Kind=="tool_completed"),4,5);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Equal(4,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results WHERE turn_id=@turn",new{turn}));
 });

 sealed class BudgetDraftBrain:IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var results=JsonSerializer.SerializeToElement(messages).EnumerateArray().Count(m=>m.GetProperty("role").GetString()=="tool")-1;
   AgentModelReply Call(string name,object args)=>new("",new("b"+results,name,JsonSerializer.Serialize(args)));
   if(results<0)return Task.FromResult(Call("search_tools",new{query="search_customers search_products prepare_quotation list_products",limit=10}));
   if(results==0)return Task.FromResult(Call("search_customers",new{search="AGENT-C"}));
   if(results==1)return Task.FromResult(Call("search_products",new{search="AGENT-P"}));
   if(results==2)return Task.FromResult(Call("prepare_quotation",new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}));
   // 工具已被框架收回仍坚持调用，复现线上那类"收尾轮还在调工具"的失败形状。
   return Task.FromResult(Call("list_products",new{search="",status="all",page=1}));
  }
 }

 [PostgreSqlFact]public Task Interrupted_tool_evidence_can_be_recalled_but_not_across_conversations_or_after_deletion()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new RoundBudgetBrain()));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"读取产品",progress:item=>item.Kind=="tool_completed"?throw new InvalidOperationException("simulated disconnected client"):Task.CompletedTask);Assert.Equal("failed",(await agent.GetAsync(chat)).Turns.Single().State);
  var probe=new HistoryProbe();probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=turn,part="progress",offset=0,limit=8000}));var reader=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));await reader.SendAsync(chat,Guid.NewGuid(),"继续，回查已读取的记录");
  var progress=JsonDocument.Parse(Assert.Single(probe.Results).GetProperty("text").GetString()!).RootElement;Assert.NotEmpty(progress.EnumerateArray());Assert.Contains(progress.EnumerateArray(),call=>call.GetProperty("tool").GetString()=="search_tools");var reads=progress.EnumerateArray().Where(call=>call.GetProperty("tool").GetString()!="search_tools").ToArray();Assert.NotEmpty(reads);
  var read=reads.First();Assert.Equal("list_products",read.GetProperty("tool").GetString());Assert.False(read.TryGetProperty("result",out _));
  Assert.Contains("recentReceipts",probe.LastMessages);
  probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=turn,part="progress",round=read.GetProperty("round").GetInt32(),offset=0,limit=8000}));
  await reader.SendAsync(chat,Guid.NewGuid(),"看该轮结果");Assert.Contains("AGENT-P",Assert.Single(probe.Results).GetProperty("text").GetString());
  var other=await reader.CreateAsync();probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=turn,part="progress",offset=0,limit=8000}));await reader.SendAsync(other,Guid.NewGuid(),"读取其他会话的进度");AssertBlockedReceipt(probe.Results);Assert.Equal("ready",(await reader.GetAsync(other)).Turns.Single().State);
  await reader.DeleteAsync(chat);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results r JOIN agent_turns t ON t.id=r.turn_id WHERE t.conversation_id=@chat",new{chat}));
 });

 [PostgreSqlFact]public Task Batch_product_read_reuses_details_versions_and_all_audience_price_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var probe=new HistoryProbe();probe.Plan(new("list_products",new{search="",status="all",page=1}),new("get_product",new{id=f.Product}),new("get_products",new{ids=new[]{f.Product}}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"批量核对规格");
  var single=probe.Results[1];var batch=Assert.Single(probe.Results[2].GetProperty("items").EnumerateArray());foreach(var key in new[]{"product","specifications","parameters","defaultSkuPrices","defaultSkuPriceVersion"})Assert.Equal(single.GetProperty(key).GetRawText(),batch.GetProperty(key).GetRawText());
  var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Contains(view.Events,e=>e.Tool=="get_products"&&e.Products.Any(p=>p.Id==f.Product));
  var peer=await GroupUser(f,"batch-no-price",[new("product.view",DataScope.All)]);await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"批量价格权限",[peer.Id]));probe.Plan(new("list_products",new{search="",status="all",page=1}),new("get_products",new{ids=new[]{f.Product}}));await agent.SendAsync(group,Guid.NewGuid(),"核对规格");
  batch=Assert.Single(probe.Results.Last().GetProperty("items").EnumerateArray());Assert.Equal("restricted",batch.GetProperty("priceStatus").GetString());Assert.Equal(JsonValueKind.Null,batch.GetProperty("defaultSkuPrices").ValueKind);Assert.DoesNotContain("unitPrice",batch.GetRawText());
  var late=await GroupUser(f,"batch-late");await late.Agent.SetPreferenceAsync("direct");var hidden=(await agent.GetAsync(group)).Turns.Last().Id;await agent.InviteAsync(group,late.Id);probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=hidden,part="progress",offset=0,limit=8000}));await agent.SendAsync(group,Guid.NewGuid(),"回查之前的记录");AssertBlockedReceipt(probe.Results);
 });

 [PostgreSqlFact]public Task Batch_product_read_rejects_unknown_and_duplicate_ids_without_preparing_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var probe=new HistoryProbe();probe.Plan(new("list_products",new{search="",status="all",page=1}),new("get_products",new{ids=new[]{f.Product,f.Product}}),new("get_products",new{ids=new[]{Guid.NewGuid()}}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对规格");
  Assert.Equal(3,probe.Results.Count);Assert.Equal("invalid_arguments",probe.Results[1].GetProperty("status").GetString());Assert.Equal("$.ids",probe.Results[1].GetProperty("path").GetString());Assert.Equal("invalid_arguments",probe.Results[2].GetProperty("status").GetString());Assert.Equal("product_not_found",probe.Results[2].GetProperty("code").GetString());Assert.Equal("$.ids[0]",probe.Results[2].GetProperty("path").GetString());Assert.DoesNotContain(probe.Results.Skip(1),r=>r.TryGetProperty("items",out _));Assert.Empty((await agent.GetAsync(chat)).Proposals);
 });

 [PostgreSqlFact]public Task Batch_product_read_handles_ten_products_and_retains_confirmation_version_checks()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var ids=new List<Guid>{product.Id};
  for(var i=1;i<10;i++)ids.Add(await f.Workspace.SaveProductAsync(new(){CategoryId=product.CategoryId,Code=$"BATCH-{i}",Name=$"批量型号 {i}"}));
  var probe=new HistoryProbe();probe.Plan(new("list_products",new{search="",status="all",page=1}),new("get_products",new{ids}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对这批型号");var result=probe.Results.Last();AssertUncutCatalogResult(result);Assert.Equal(ids.Order(),result.GetProperty("items").EnumerateArray().Select(r=>r.GetProperty("product").GetProperty("id").GetGuid()).Concat(result.GetProperty("remainingIds").EnumerateArray().Select(r=>r.GetGuid())).Order());Assert.Equal(2,(await agent.GetAsync(chat)).Events.Count(e=>e.Kind=="tool_completed"&&e.Tool!="search_tools"));
  var s=await PrepareSequence(f,("search_products",new{search=product.Code}),("get_products",new{ids=new[]{product.Id}}),("prepare_product_update",new{id=product.Id,changes=new{description="核对后修改"}}));
  product.Description="人工已更新";await f.Workspace.SaveProductAsync(product);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Equal("人工已更新",(await f.Workspace.ProductAsync(product.Id)).Description);
 });

 // Every earlier scripted brain answers with a single call, so this is the first case that puts two reads in one
 // model response and requires both to execute: the transport advertises parallel calls and the framework is
 // allowed to fan them out, so a dropped second call would only show up here.
 [PostgreSqlFact]public Task Two_reads_in_one_response_both_execute_and_pair_by_call_index()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ParallelReadBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();
  await agent.SendAsync(chat,turn,"同时查两遍产品目录");
  var view=await agent.GetAsync(chat);
  var started=view.Events.Where(e=>e.TurnId==turn&&e.Kind=="tool_started"&&e.Tool=="list_products").ToArray();
  var completed=view.Events.Where(e=>e.TurnId==turn&&e.Kind=="tool_completed"&&e.Tool=="list_products").ToArray();
  Assert.Equal(2,started.Length);Assert.Equal(2,completed.Length);
  Assert.Equal(2,started.Select(e=>e.CallIndex).Distinct().Count());
  Assert.All(completed,e=>Assert.True(e.CallIndex>0,"完成事件没有回填调用序号"));
  Assert.All(completed,e=>Assert.True(e.DurationMs>0,"完成事件缺少耗时"));
  // Both calls came from a single model response; only the follow-up request produced the answer.
  Assert.Equal(2,brain.Requests);
  // Overlap, not just fan-out: every call must be announced before the first one finishes, otherwise the
  // runtime is quietly serialising what the framework was told to run together.
  Assert.True(started.Max(e=>e.Sequence)<completed.Min(e=>e.Sequence),"两个只读调用没有重叠执行");
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results WHERE turn_id=@turn AND tool='list_products'",new{turn}));
 });

 static string Content(JsonElement message)=>message.TryGetProperty("content",out var c)&&c.ValueKind==JsonValueKind.String?c.GetString()!:"";
 [PostgreSqlFact]public Task Repeated_reads_advise_once_without_removing_tools_or_ending_the_run()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,30);
  var brain=new RoundBudgetBrain(repeat:true);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"反复核对同一页");
  var view=await agent.GetAsync(chat);
  Assert.Equal("ready",Assert.Single(view.Turns).State);
  Assert.Single(brain.Requests.SelectMany(r=>r),m=>Content(m).Contains(AgentReadProgress.Reminder));
  Assert.Contains(brain.Requests[3],m=>Content(m).Contains(AgentReadProgress.Reminder));
  Assert.True(brain.ToolCounts[3]>0);
  Assert.Equal(5,view.Events.Count(e=>e.Kind=="tool_completed"&&e.Tool=="list_products"));
  Assert.Empty(view.Proposals);
 });

 [PostgreSqlFact]public Task Repeated_history_hits_after_interruption_detect_changed_queries_and_stay_in_this_run()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var probe=new HistoryProbe();
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));
  var chat=await agent.CreateAsync();var failed=Guid.NewGuid();
  await agent.SendAsync(chat,failed,"按照老的发货单，使用旧签收单完成发货和签收");
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='failed',answer='' WHERE id=@failed",new{failed});
  HistoryRequest Search(string query)=>new("search_conversation_history",new{query,offset=0,limit=3});
  bool HasReminder()=>JsonSerializer.Deserialize<JsonElement[]>(probe.LastMessages)!.Any(m=>Content(m).Contains(AgentReadProgress.Reminder));
  probe.Plan(Search("发货单"),Search("签收单"),Search("完成发货"));
  await agent.SendAsync(chat,Guid.NewGuid(),"继续");
  Assert.Equal(3,probe.Results.Count);
  Assert.All(probe.Results,r=>Assert.Equal(failed,Assert.Single(r.GetProperty("items").EnumerateArray()).GetProperty("turnId").GetGuid()));
  Assert.True(HasReminder());
  probe.Plan(Search("发货单"),Search("签收单"));
  await agent.SendAsync(chat,Guid.NewGuid(),"重新核对");
  Assert.False(HasReminder());
 });

 sealed class RoundBudgetBrain(bool repeat=false):IAgentModel
 {
  public List<JsonElement[]> Requests=[];public List<int> ToolCounts=[];
  public Task<AgentModelReply> SummarizeAsync(ModelConnection c,IReadOnlyList<object> messages,CancellationToken token)=>Task.FromResult(new AgentModelReply("已查询目录，尚未修改；继续核对。"));
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Requests.Add(JsonSerializer.SerializeToElement(messages).EnumerateArray().Select(m=>m.Clone()).ToArray());ToolCounts.Add(tools.Count);
   if(tools.Count==0||repeat&&Requests.Count>5)return Task.FromResult(new AgentModelReply("已读取目录，未修改产品；仍有待核对事项。"));
   return Task.FromResult(new AgentModelReply("",new("call-"+Requests.Count,"list_products",JsonSerializer.Serialize(new{search="",status="all",page=repeat?1:Requests.Count}))));
  }
 }

// Answers the first tool-bearing request with two read calls inside one response, then closes with text.
sealed class ParallelReadBrain:IAgentModel
{
 public int Requests;
 public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
 {
  Interlocked.Increment(ref Requests);
  if(tools.Count==0)return Task.FromResult(new AgentModelReply("两遍目录都看完了。"));
  if(Requests>1)return Task.FromResult(new AgentModelReply("两遍目录都看完了。"));
  return Task.FromResult(new AgentModelReply("",null){Calls=[new AgentCall("first","list_products","{\"search\":\"\",\"status\":\"all\",\"page\":1}"),new AgentCall("second","list_products","{\"search\":\"\",\"status\":\"all\",\"page\":1}")]});
 }
}
}
