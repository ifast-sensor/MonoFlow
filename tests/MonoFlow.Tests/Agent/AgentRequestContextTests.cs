using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Agents.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentRequestContextTests
{
 [Fact]public async Task Restored_pending_definitions_are_counted_before_capacity_checks()
 {
  var options=new ChatOptions{Tools=[AIFunctionFactory.Create(()=>"unused","search_tools")]};
  var pending=AIFunctionFactory.Create(()=>"unused","prepare_order",new string('x',8000));
  var pinned=new Dictionary<string,AITool>{{pending.Name,pending}};var measurements=new List<AgentContextTiming>();
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>AgentRequestContext.PrepareAsync([new(ChatRole.User,"确认已有提案")],options,Connection(7000),new Characters(),null,default,report:measurements.Add,pinnedTools:pinned));
  Assert.Equal("context_capacity",error.Code);Assert.Contains(options.Tools,t=>t.Name==pending.Name);
  var measured=Assert.Single(measurements);Assert.Equal(2,measured.ToolCount);Assert.True(measured.ToolEstimatedTokens>8000);Assert.True(measured.ToolDefinitionBytes>8000);
 }
 [Fact]public async Task Closing_request_reports_no_tools_and_does_not_restore_pending_definitions()
 {
  var measurements=new List<AgentContextTiming>();var pending=AIFunctionFactory.Create(()=>"unused","prepare_order");var options=new ChatOptions();
  await AgentRequestContext.PrepareAsync([new(ChatRole.User,"结束")],options,Connection(7000),new Characters(),null,default,report:measurements.Add,pinnedTools:new Dictionary<string,AITool>{{pending.Name,pending}});
  var measured=Assert.Single(measurements);Assert.Null(options.Tools);Assert.Equal(0,measured.ToolCount);Assert.Equal(0,measured.ToolDefinitionBytes);Assert.Equal(0,measured.ToolEstimatedTokens);
 }
 [Fact]public async Task Actual_tool_manifest_is_replaced_after_release_and_never_changes_tool_results()
 {
  var options=new ChatOptions{Tools=Enumerable.Range(0,8).Select(i=>(AITool)AIFunctionFactory.Create(()=>"ok","old_"+i,new string('d',1600))).Append(AIFunctionFactory.Create(()=>"ok","usage_help")).ToList()};
  ChatMessage[] input=[new(ChatRole.User,"继续处理"),new(ChatRole.Assistant,[new FunctionCallContent("saved","commit_proposal",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("saved","{\"businessSaved\":true}")])];
  var result=await AgentRequestContext.PrepareAsync(input,options,Connection(7000),new Characters(),null,default,includeToolAvailability:true);
  var manifest=Assert.Single(result,m=>m.Text.StartsWith("[当前可调用工具]"));
  var names=JsonSerializer.Deserialize<string[]>(manifest.Text.Split('\n')[1])!;
  Assert.Equal(options.Tools.Select(t=>t.Name).Order(),names);Assert.True(names.Length<9);
  Assert.Equal("{\"businessSaved\":true}",Assert.Single(result.SelectMany(m=>m.Contents.OfType<FunctionResultContent>())).Result);
  options.Tools=[AIFunctionFactory.Create(()=>"ok","search_tools")];
  var next=AgentRequestContext.WithToolAvailability(result,options);
  Assert.Equal(1,next.Count(m=>m.Text.StartsWith("[当前可调用工具]")));Assert.DoesNotContain("old_",Assert.Single(next,m=>m.Text.StartsWith("[当前可调用工具]")).Text);
 }
 [Fact]public void Volatile_round_facts_sit_after_history_and_the_prefix_stays_identical_across_rounds()
 {
  var turn=Guid.NewGuid();
  ChatMessage[] history=[new(ChatRole.User,"旧问题"),new(ChatRole.Assistant,"旧回答")];
  ChatMessage[] request=[new(ChatRole.User,"新问题"){MessageId=turn+"/user"}];
  IReadOnlyList<ChatMessage> Prepared(string facts)=>AgentRequestContext.InsertBeforeCurrentRequest([..history,..request],[new(ChatRole.System,facts)],turn);
  var first=Prepared("[本轮运行时事实] 第 1 轮");var second=Prepared("[本轮运行时事实] 第 2 轮，内容更长一些");
  Assert.Equal(JsonSerializer.Serialize(AgentMessages.ToProvider(first.Take(2))),JsonSerializer.Serialize(AgentMessages.ToProvider(second.Take(2))));
  Assert.Equal(ChatRole.System,first[2].Role);Assert.Equal(ChatRole.System,second[2].Role);Assert.Equal("新问题",first[3].Text);
 }
 [Fact]public async Task All_discoveries_in_this_run_survive_compaction_without_restoring_withdrawn_tools()
 {
  var session=new AgentRequestContext.Session();var names=Enumerable.Range(0,6).Select(i=>"loaded_"+i).ToArray();
  var options=new ChatOptions{Tools=names.Select(n=>(AITool)AIFunctionFactory.Create(()=>"ok",n,new string('d',300))).Concat(Enumerable.Range(0,6).Select(i=>(AITool)AIFunctionFactory.Create(()=>"ok","old_"+i,new string('d',1500)))).ToList()};
  var input=new List<ChatMessage>{new(ChatRole.User,"处理当前合同")};
  foreach(var name in names){input.Add(new(ChatRole.Assistant,[new FunctionCallContent(name,"search_tools",new Dictionary<string,object?>())]));input.Add(new(ChatRole.Tool,[new FunctionResultContent(name,JsonSerializer.Serialize(new{loaded=true,items=new[]{new{name}}}))]));}
  await AgentRequestContext.PrepareAsync(input,options,Connection(7000),new Characters(),null,default,session);
  Assert.All(names,n=>Assert.Contains(options.Tools,t=>t.Name==n));Assert.DoesNotContain(options.Tools,t=>t.Name=="old_0");
  await AgentRequestContext.PrepareAsync([input[0]],options,Connection(7000),new Characters(),null,default,session);
  Assert.All(names,n=>Assert.Contains(options.Tools,t=>t.Name==n));
  var closing=new ChatOptions();await AgentRequestContext.PrepareAsync([input[0]],closing,Connection(7000),new Characters(),null,default,session);Assert.Null(closing.Tools);
  Assert.Empty(new AgentRequestContext.Session().ActiveTools);
 }
 [Fact]public async Task Active_operation_children_survive_tool_release_and_are_remembered_for_next_turn()
 {
  var arguments=new Dictionary<string,object?>{["tool"]="prepare_product",["steps"]=new object[]{new{key="product",arguments=new{name="服务"}},new{key="order",tool="prepare_order",arguments=new{}}}};
  var names=AgentToolCatalog.RecentToolNames([new(){Tool="prepare_operations",Arguments=JsonSerializer.Serialize(arguments)}]).ToArray();
  Assert.Equal(new[]{"prepare_operations","prepare_product","prepare_order"},names);
  var options=new ChatOptions{Instructions=new string('i',500),Tools=new[]{"prepare_product","prepare_order","prepare_operations"}.Select(n=>(AITool)AIFunctionFactory.Create(()=>"unused",n,"current")).Concat(Enumerable.Range(0,8).Select(i=>(AITool)AIFunctionFactory.Create(()=>"unused","old_"+i,new string('d',1600)))).ToList()};
  ChatMessage[] input=[new(ChatRole.User,"创建服务与订单"),new(ChatRole.Assistant,[new FunctionCallContent("batch","prepare_operations",arguments)]),new(ChatRole.Tool,[new FunctionResultContent("batch","{\"status\":\"invalid_arguments\"}")])];
  using var summary=new Summary(false);
  var reduced=await AgentRequestContext.PrepareAsync(input,options,Connection(7000),new Characters(),summary,default);
  Assert.Contains(reduced,m=>m.Text.StartsWith("[工具定义调整]"));
  foreach(var name in names)Assert.Contains(options.Tools,t=>t.Name==name);
  Assert.True(options.Tools.Count<11);
 }
 [Fact]public async Task Failed_operation_receipts_replace_full_steps_before_capacity_and_retention()
 {
  const string marker="LOCAL-REPAIR-MARKER";
  var steps=Enumerable.Range(0,11).Select(i=>(object)new{key="step"+i,tool=i==10?"prepare_order":"prepare_customer",arguments=new{description=marker+i}}).ToArray();
  var arguments=new Dictionary<string,object?>{["steps"]=steps};
  var failure=JsonSerializer.Serialize(new{status="invalid_arguments",code="reference_not_in_results",path="$.steps[10].arguments.lines[0].skuCode",repairOf=new{turnId=Guid.NewGuid(),round=1,stepIndex=10,stepKey="step10",tool="prepare_order",path="/lines/0/skuCode"}});
  ChatMessage[] input=[new(ChatRole.User,"修正组合"),new(ChatRole.Assistant,[new FunctionCallContent("batch","prepare_operations",arguments)]),new(ChatRole.Tool,[new FunctionResultContent("batch",failure)])];
  var options=new ChatOptions{Instructions=new string('i',500),Tools=new[]{"prepare_customer","prepare_order","prepare_operations"}.Select(n=>(AITool)AIFunctionFactory.Create(()=>"unused",n,"current")).Concat(Enumerable.Range(0,8).Select(i=>(AITool)AIFunctionFactory.Create(()=>"unused","old_"+i,new string('d',1600)))).ToList()};
  using var summary=new Summary(false);
  var reduced=await AgentRequestContext.PrepareAsync(input,options,Connection(24000),new Characters(),summary,default);
  Assert.DoesNotContain(marker,JsonSerializer.Serialize(reduced));
  var call=reduced.SelectMany(m=>m.Contents).OfType<FunctionCallContent>().Single();
  var callJson=JsonSerializer.Serialize(call.Arguments);
  Assert.Contains("contextOmitted",callJson);Assert.Contains("prepare_order",callJson);Assert.DoesNotContain(marker,callJson);
  Assert.Contains("repairOf",reduced.SelectMany(m=>m.Contents).OfType<FunctionResultContent>().Single().Result!.ToString());
  foreach(var name in new[]{"prepare_customer","prepare_order","prepare_operations"})Assert.Contains(options.Tools,t=>t.Name==name);
 }
 [Fact]public async Task Pending_plan_child_definitions_are_pinned_when_history_has_no_prepare_invocation()
 {
  var names=new[]{"prepare_operations","prepare_customer_update"};
  var pinned=names.ToDictionary(n=>n,n=>(AITool)AIFunctionFactory.Create(()=>"unused",n,"pending plan child"));
  var options=new ChatOptions{Tools=names.Select(n=>(AITool)AIFunctionFactory.Create(()=>"unused",n,"current")).Concat(Enumerable.Range(0,8).Select(i=>(AITool)AIFunctionFactory.Create(()=>"unused","old_"+i,new string('d',1600)))).ToList()};
  ChatMessage[] input=[new(ChatRole.User,"继续处理待确认组合")];
  using var summary=new Summary(false);
  await AgentRequestContext.PrepareAsync(input,options,Connection(7000),new Characters(),summary,default,pinnedTools:pinned);
  foreach(var name in names)Assert.Contains(options.Tools,t=>t.Name==name);
  Assert.DoesNotContain(options.Tools,t=>t.Name=="old_0");
 }
 [Fact]public void Readback_tools_are_always_available_and_recent_tools_are_preloaded()
 {
  static AgentTool Tool(string name)=>new(name,"",JsonSerializer.SerializeToElement(new{type="object"}));
  var tools=new[]{Tool("read_conversation_message"),Tool("usage_help"),Tool("search_customers"),Tool("get_product")};
  Assert.True(AgentToolCatalog.AlwaysAvailable("read_conversation_message"));
  var initial=AgentToolCatalog.InitialTools(tools,["search_customers","unknown","get_product"],100,_=>10);
  Assert.Contains(initial,t=>t.Name=="read_conversation_message");Assert.Contains(initial,t=>t.Name=="usage_help");Assert.Contains(initial,t=>t.Name=="search_customers");Assert.Contains(initial,t=>t.Name=="get_product");Assert.DoesNotContain(initial,t=>t.Name=="unknown");
 }
 [Fact]public void Shortened_fields_keep_paths_and_original_lengths()
 {
  var raw=JsonSerializer.Serialize(new{items=Enumerable.Range(0,8).Select(i=>new{id=i,description=new string('x',500)})});
  using var doc=JsonDocument.Parse(AgentToolResultProjection.Reduce(raw,null,null,3000));var root=doc.RootElement;
  Assert.True(root.GetProperty("fieldsShortened").GetBoolean());Assert.Equal(500,root.GetProperty("shortenedFields").GetProperty("/items/0/description").GetInt32());
 }
 [Fact]public void Tighten_keeps_the_only_reducible_result_full_until_the_budget_forces_it()
 {
  var turn=Guid.NewGuid();var raw=AgentToolResultProjection.Reduce(JsonSerializer.Serialize(new{items=Enumerable.Range(0,10).Select(n=>new{id=n,description=new string('x',600)})}),turn,1);
  ChatMessage[] messages=[new(ChatRole.Assistant,[new FunctionCallContent("a","get_products",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("a",raw)])];
  var kept=AgentToolResultProjection.Tighten(messages).SelectMany(m=>m.Contents).OfType<FunctionResultContent>().Single();
  var forced=AgentToolResultProjection.Tighten(messages,keepLatest:false).SelectMany(m=>m.Contents).OfType<FunctionResultContent>().Single();
  Assert.Equal(raw,kept.Result);Assert.True(forced.Result!.ToString()!.Length<=3000);
 }
 [Fact]public void Tighten_keeps_the_latest_result_when_older_results_can_be_reduced()
 {
  var turn=Guid.NewGuid();string Result(int i)=>AgentToolResultProjection.Reduce(JsonSerializer.Serialize(new{items=Enumerable.Range(0,10).Select(n=>new{id=n,description=new string((char)('a'+i),600)})}),turn,i);
  var older=Result(1);var latest=Result(2);
  ChatMessage[] messages=[new(ChatRole.User,"current"),new(ChatRole.Assistant,[new FunctionCallContent("a","query",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("a",older)]),new(ChatRole.Assistant,[new FunctionCallContent("b","query",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("b",latest)])];
  var results=AgentToolResultProjection.Tighten(messages).SelectMany(m=>m.Contents).OfType<FunctionResultContent>().ToArray();
  Assert.True(results[0].Result!.ToString()!.Length<=3000);Assert.Equal(latest,results[1].Result);
  var all=AgentToolResultProjection.Tighten(messages,keepLatest:false).SelectMany(m=>m.Contents).OfType<FunctionResultContent>().ToArray();
  Assert.All(all,r=>Assert.True(r.Result!.ToString()!.Length<=3000));
 }
 [Fact]public void Oversized_error_receipts_keep_recovery_conditions_and_the_rejected_field()
 {
  var turn=Guid.NewGuid();var raw=JsonSerializer.Serialize(new{status="invalid_arguments",code="invalid_tool_arguments",path="$.visibility",expected="private/shared/customer",actual="company",recovery=new{action="correct_arguments",condition="按 allowedValues 修正后重试。"},errors=Enumerable.Range(0,20).Select(i=>new{path="$.items["+i+"]",expected=new string('x',18000)})});
  foreach(var maximum in new[]{512,3000}){
   var reduced=AgentToolResultProjection.Reduce(raw,turn,1,maximum);Assert.True(reduced.Length<=maximum);using var doc=JsonDocument.Parse(reduced);var root=doc.RootElement;
   Assert.Equal("invalid_tool_arguments",root.GetProperty("code").GetString());Assert.Equal("$.visibility",root.GetProperty("path").GetString());Assert.Equal("correct_arguments",root.GetProperty("recovery").GetProperty("action").GetString());Assert.Equal(turn,root.GetProperty("readback").GetProperty("turnId").GetGuid());Assert.True(root.GetProperty("errorsTruncated").GetBoolean());
  }
 }
 [Fact]public void Oversized_single_nested_and_batch_results_are_valid_bounded_and_have_exact_readback()
 {
  var id=Guid.NewGuid();var raw=JsonSerializer.Serialize(new{product=new{id,version=19},items=Enumerable.Range(0,80).Select(i=>new{id=i,values=new[]{new{name="attribute",value=new string('x',18000)}},prices=new[]{new{minimum=1,unitPrice=123.45m}}})});
  foreach(var maximum in new[]{12000,3000}){
   var reduced=AgentToolResultProjection.Reduce(raw,id,7,maximum);Assert.InRange(reduced.Length,1,maximum);using var doc=JsonDocument.Parse(reduced);var root=doc.RootElement;
   Assert.Equal(id,root.GetProperty("product").GetProperty("id").GetGuid());Assert.Equal(19,root.GetProperty("product").GetProperty("version").GetInt32());Assert.True(root.GetProperty("resultTruncated").GetBoolean());Assert.Equal(id,root.GetProperty("readback").GetProperty("turnId").GetGuid());Assert.Equal(7,root.GetProperty("readback").GetProperty("round").GetInt32());
  }
  var receipt=JsonSerializer.Serialize(new{status="confirmed",businessSaved=true,resultId=id,proposalHash="precise-hash",details=new string('z',30000)});
  using var result=JsonDocument.Parse(AgentToolResultProjection.Reduce(receipt,id,3));Assert.True(result.RootElement.GetProperty("businessSaved").GetBoolean());Assert.Equal(id,result.RootElement.GetProperty("resultId").GetGuid());Assert.Equal("precise-hash",result.RootElement.GetProperty("proposalHash").GetString());
 }
 [Fact]public void Historical_results_reuse_persisted_round_and_tightening_keeps_original_readback()
 {
  var turn=Guid.NewGuid();var raw=JsonSerializer.Serialize(new{items=Enumerable.Range(0,40).Select(i=>new{id=i,name=new string('x',600)})});
  var receipt=new FunctionResultContent("call",JsonSerializer.SerializeToElement(raw));ChatMessage[] messages=[new(ChatRole.Tool,[receipt])];
  AgentToolResultProjection.ReduceHistory(messages,turn,[new(){Round=9,Result=raw}]);var compact=(string)receipt.Result!;
  using var reduced=JsonDocument.Parse(AgentToolResultProjection.Reduce(compact,null,null,2000));Assert.Equal(turn,reduced.RootElement.GetProperty("readback").GetProperty("turnId").GetGuid());Assert.Equal(9,reduced.RootElement.GetProperty("readback").GetProperty("round").GetInt32());Assert.True(compact.Length<=12000);
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Final_budget_counts_tools_and_instructions_and_keeps_request_and_commit_pairs(bool failSummary)
 {
  var input=new List<ChatMessage>();for(var i=0;i<16;i++){input.Add(new(ChatRole.User,"old question "+new string('x',500)));input.Add(new(ChatRole.Assistant,"old answer "+new string('x',500)));}
  input.Add(new(ChatRole.User,"continue current request"){MessageId="current"});
  input.Add(new(ChatRole.Assistant,[new FunctionCallContent("commit","commit_proposal",new Dictionary<string,object?>())]));
  input.Add(new(ChatRole.Tool,[new FunctionResultContent("commit","{\"status\":\"confirmed\",\"businessSaved\":true,\"resultId\":\"saved-once\"}")]));
  for(var i=0;i<10;i++){input.Add(new(ChatRole.Assistant,[new FunctionCallContent("lookup"+i,"query",new Dictionary<string,object?>())]));input.Add(new(ChatRole.Tool,[new FunctionResultContent("lookup"+i,new string('y',300))]));}
  var model=Connection(7000);var counter=new Characters();using var summary=new Summary(failSummary);var measurements=new List<AgentContextTiming>();
  var options=new ChatOptions{Instructions=new string('i',1000),Tools=[AIFunctionFactory.Create(()=>"should not execute","query",new string('t',600))]};
  var reduced=await AgentRequestContext.PrepareAsync(input,options,model,counter,summary,default,report:measurements.Add);
  Assert.Single(measurements,m=>m.Attempted);Assert.InRange(summary.Calls,1,1);Assert.Contains(reduced,m=>m.Text=="continue current request");Assert.Contains(reduced.SelectMany(m=>m.Contents).OfType<FunctionResultContent>(),r=>r.Result!.ToString()!.Contains("saved-once"));
  var calls=reduced.SelectMany(m=>m.Contents).OfType<FunctionCallContent>().Select(c=>c.CallId).ToHashSet();var results=reduced.SelectMany(m=>m.Contents).OfType<FunctionResultContent>().Select(c=>c.CallId).ToHashSet();Assert.True(calls.SetEquals(results));
  var definitions=options.Tools.OfType<AIFunctionDeclaration>().Select(t=>new AgentTool(t.Name,t.Description,t.JsonSchema)).ToArray();Assert.True(counter.Count(model,AgentMessages.ToProvider(reduced.Prepend(new ChatMessage(ChatRole.System,options.Instructions))),definitions)<7000-875);
  Assert.Equal(55,input.Count); // No mutation of the persisted source history.
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task An_oversized_fixed_request_fails_explicitly_without_executing_tools(bool withTools)
 {
  var measurements=new List<AgentContextTiming>();var options=new ChatOptions{Instructions=new string('x',8000),Tools=withTools?[AIFunctionFactory.Create((Func<string>)(()=>throw new InvalidOperationException("must not execute")),"query","read data")]:null};
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>AgentRequestContext.PrepareAsync([new(ChatRole.User,"question")],options,Connection(4000),new Characters(),null,default,report:measurements.Add));Assert.Equal("context_capacity",error.Code);
  var measured=Assert.Single(measurements);Assert.Equal(3500,measured.InputLimit);Assert.True(measured.AfterTokens>=measured.InputLimit);Assert.Equal(8000,measured.InstructionCharacters);Assert.Equal(8,measured.RequestCharacters);
 }
 [Fact]public async Task Conservative_fast_counts_do_not_reject_a_request_that_passes_the_full_check()
 {
  var options=new ChatOptions{Instructions=new string('x',1000),Tools=[AIFunctionFactory.Create(()=>"unused","query","read data")]};
  var measurements=new List<AgentContextTiming>();using var summary=new Summary(false);
  ChatMessage[] input=[new(ChatRole.User,"earlier evidence"),new(ChatRole.Assistant,"checked"),new(ChatRole.User,"keep this request")];
  var result=await AgentRequestContext.PrepareAsync(input,options,Connection(7000),new Conservative(),summary,default,report:measurements.Add);
  Assert.Same(input,result);Assert.False(Assert.Single(measurements).Attempted);Assert.Equal(0,summary.Calls);Assert.Single(options.Tools);
 }
 sealed class Conservative:IAgentTokenCounter
 {
  public int Count(ModelConnection c,IReadOnlyList<object> m,IReadOnlyList<AgentTool> t)=>new Characters().Count(c,m,t);
  public int CountForCompaction(ModelConnection c,IReadOnlyList<object> m,IReadOnlyList<AgentTool> t)=>Count(c,m,t)+10000;
 }
 [Fact]public async Task Ineffective_compaction_defers_small_additions_but_retries_on_growth_and_checks_the_hard_limit()
 {
  var connection=Connection(12000);var options=new ChatOptions{Instructions=new string('x',8200)};var session=new AgentRequestContext.Session();var measurements=new List<AgentContextTiming>();using var summary=new Summary(false);
  ChatMessage[] input=[new(ChatRole.User,"keep the current request")];
  async Task<IReadOnlyList<ChatMessage>> Prepare()=>await AgentRequestContext.PrepareAsync(input,options,connection,new Characters(),summary,default,session,report:measurements.Add);
  await Prepare();Assert.True(measurements[^1].Attempted);Assert.False(measurements[^1].Compacted);Assert.Equal(measurements[^1].BeforeTokens,measurements[^1].AfterTokens);
  for(var i=0;i<3;i++){await Prepare();Assert.True(measurements[^1].Deferred);Assert.False(measurements[^1].Attempted);}
  input=[..input,new(ChatRole.Assistant,[new FunctionCallContent("next","query",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("next","new evidence")])];
  var sent=await Prepare();Assert.True(measurements[^1].Deferred);Assert.Contains(sent.SelectMany(m=>m.Contents).OfType<FunctionResultContent>(),r=>r.CallId=="next");Assert.Equal(0,summary.Calls);
  input=[..input,new(ChatRole.Assistant,new string('y',600))];await Prepare();Assert.True(measurements[^1].Attempted);Assert.False(measurements[^1].Deferred);Assert.Equal(1,summary.Calls);
  options.Instructions=new string('x',15000);
  var error=await Assert.ThrowsAsync<RuleViolation>(Prepare);Assert.Equal("context_capacity",error.Code);Assert.True(measurements[^1].AfterTokens>=measurements[^1].InputLimit);
 }
 [Theory][InlineData("history")][InlineData("tools")][InlineData("scope")][InlineData("turn")][InlineData("budget")]
 public async Task Deferred_compaction_is_invalidated_by_changed_input_or_request_scope(string change)
 {
  var connection=Connection(12000);var options=new ChatOptions{Instructions=new string('x',8200)};var session=new AgentRequestContext.Session();var measurements=new List<AgentContextTiming>();var turn=Guid.NewGuid();
  ChatMessage[] input=[new(ChatRole.User,"current request")];
  await AgentRequestContext.PrepareAsync(input,options,connection,new Characters(),null,default,session,turn,measurements.Add);
  if(change=="history")input[0]=new(ChatRole.User,"corrected request");
  if(change=="tools")options.Tools=[AIFunctionFactory.Create(()=>"unused","query","read data")];
  if(change=="scope")connection=Connection(12000);
  if(change=="turn")turn=Guid.NewGuid();
  if(change=="budget")options.MaxOutputTokens=1400;
  var result=await AgentRequestContext.PrepareAsync(input,options,connection,new Characters(),null,default,session,turn,measurements.Add);
  Assert.True(measurements[^1].Attempted);Assert.False(measurements[^1].Deferred);Assert.Contains(result,m=>m.Text==input[0].Text);
 }
 [Fact]public async Task Changed_runtime_guidance_is_kept_without_repeating_ineffective_compaction()
 {
  var connection=Connection(12000);var options=new ChatOptions{Instructions=new string('x',8200)};var session=new AgentRequestContext.Session();var measurements=new List<AgentContextTiming>();
  ChatMessage[] input=[new(ChatRole.System,"round 1"),new(ChatRole.User,"current request")];
  await AgentRequestContext.PrepareAsync(input,options,connection,new Characters(),null,default,session,report:measurements.Add);
  input[0]=new(ChatRole.System,"round 2");
  var result=await AgentRequestContext.PrepareAsync(input,options,connection,new Characters(),null,default,session,report:measurements.Add);
  Assert.True(measurements[^1].Deferred);Assert.Contains(result,m=>m.Text=="round 2");Assert.DoesNotContain(result,m=>m.Text=="round 1");
 }
 [Fact]public async Task Near_capacity_requests_do_not_defer_even_when_growth_is_small()
 {
  var connection=Connection(12000);var options=new ChatOptions{Instructions=new string('x',9300)};var session=new AgentRequestContext.Session();var measurements=new List<AgentContextTiming>();
  ChatMessage[] input=[new(ChatRole.User,"current request")];
  await AgentRequestContext.PrepareAsync(input,options,connection,new Characters(),null,default,session,report:measurements.Add);
  Assert.True(measurements[^1].AfterTokens<measurements[^1].InputLimit*0.9);
  options.Instructions+=new string('x',200);
  await AgentRequestContext.PrepareAsync(input,options,connection,new Characters(),null,default,session,report:measurements.Add);
  Assert.True(measurements[^1].AfterTokens>=measurements[^1].InputLimit*0.9);Assert.True(measurements[^1].Attempted);Assert.False(measurements[^1].Deferred);
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Accumulated_schemas_release_old_tools_but_keep_newly_loaded_and_permanent_tools(bool related)
 {
  var options=new ChatOptions{Instructions=new string('i',500),Tools=Enumerable.Range(0,8).Select(i=>(AITool)AIFunctionFactory.Create(()=>"unused","old_"+i,new string('d',1600))).Concat(new[]{"search_tools","commit_proposal","new_query"}.Select(name=>(AITool)AIFunctionFactory.Create(()=>"unused",name,"current tool"))).ToList()};
  if(related)options.Tools.Insert(0,AIFunctionFactory.Create(()=>"unused","prepare_operations",new string('d',1600)));
  var discovery=related?"{\"loaded\":true,\"items\":[{\"name\":\"new_query\"}],\"relatedTools\":[{\"name\":\"prepare_operations\"}]}":"{\"loaded\":true,\"items\":[{\"name\":\"new_query\"}]}";
  ChatMessage[] input=[new(ChatRole.User,"核对这次请求"),new(ChatRole.Assistant,[new FunctionCallContent("search","search_tools",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("search",discovery)])];
  if(related){
   options.Tools.Insert(0,AIFunctionFactory.Create(()=>"unused","parallel_query","current tool"));
   input[1].Contents.Add(new FunctionCallContent("parallel-search","search_tools",new Dictionary<string,object?>()));
   input[2].Contents.Add(new FunctionResultContent("parallel-search","{\"loaded\":true,\"items\":[{\"name\":\"parallel_query\"}]}"));
  }
  using var summary=new Summary(false);var reduced=await AgentRequestContext.PrepareAsync(input,options,Connection(7000),new Characters(),summary,default);
  var notice=Assert.Single(reduced,m=>m.Text.StartsWith("[工具定义调整]",StringComparison.Ordinal));
  Assert.Contains("old_0",notice.Text);Assert.Equal(input,reduced.Where(m=>m!=notice));
  Assert.Equal(0,summary.Calls);Assert.True(options.Tools.Count<11);foreach(var name in new[]{"search_tools","commit_proposal","new_query"})Assert.Contains(options.Tools,t=>t.Name==name);
  if(related)foreach(var name in new[]{"prepare_operations","parallel_query"})Assert.Contains(options.Tools,t=>t.Name==name);
 }
 [Fact]public async Task Parallel_medium_receipts_can_be_tightened_without_losing_current_request_or_readback()
 {
  var turn=Guid.NewGuid();var input=new List<ChatMessage>{new(ChatRole.User,"当前规格说明不能丢失")};
  for(var i=0;i<3;i++){var result=AgentToolResultProjection.Reduce(JsonSerializer.Serialize(new{items=Enumerable.Range(0,10).Select(n=>new{id=n,value=new string('x',600)})}),turn,i+1);Assert.Contains("readback",result);input.Add(new(ChatRole.Assistant,[new FunctionCallContent("c"+i,"get_products",new Dictionary<string,object?>())]));input.Add(new(ChatRole.Tool,[new FunctionResultContent("c"+i,result)]));}
  var reduced=await AgentRequestContext.PrepareAsync(input,null,Connection(24000),new Characters(),null,default);
  Assert.Contains(reduced,m=>m.Text=="当前规格说明不能丢失");Assert.Equal(3,reduced.SelectMany(m=>m.Contents).OfType<FunctionResultContent>().Count());Assert.All(reduced.SelectMany(m=>m.Contents).OfType<FunctionResultContent>(),r=>{Assert.Contains(turn.ToString(),r.Result!.ToString());Assert.True(r.Result!.ToString()!.Length<=3000);});
 }
 [Fact]public void Recent_user_messages_are_kept_newest_first_and_returned_in_original_order()
 {
  ChatMessage[] history=[new(ChatRole.User,"u1"),new(ChatRole.Assistant,"a1"),new(ChatRole.User,"u2"),new(ChatRole.Assistant,"a2"),new(ChatRole.User,"u3")];
  Assert.Equal(new[]{"u2","u3"},AgentRequestContext.RecentUserMessages(history,_=>10,25).Select(m=>m.Text));
  Assert.Equal(new[]{"u1","u2"},AgentRequestContext.RecentUserMessages(history,_=>10,25,new HashSet<ChatMessage>(ReferenceEqualityComparer.Instance){history[4]}).Select(m=>m.Text));
  Assert.Equal("huge",Assert.Single(AgentRequestContext.RecentUserMessages([new(ChatRole.User,"huge")],_=>100,10)).Text);
 }
 [Fact]public async Task Compaction_keeps_recent_user_messages_and_puts_the_summary_after_them()
 {
  var connection=Connection(7000);var counter=new PerMessage();using var summary=new Summary(false);
  var input=new List<ChatMessage>();for(var i=0;i<30;i++){input.Add(new(ChatRole.User,$"old user {i}"));input.Add(new(ChatRole.Assistant,$"old answer {i}"));}
  input.Add(new(ChatRole.User,"current request"){MessageId="current"});
  var reduced=await AgentRequestContext.PrepareAsync(input,new(){Instructions="system"},connection,counter,summary,default);
  var texts=reduced.Select(m=>m.Text).ToArray();var summaryIndex=Array.FindIndex(texts,t=>t.Contains("Older work was checked."));
  Assert.True(summaryIndex>0);Assert.Equal("current request",texts[^1]);
  Assert.Contains("old user 3",texts);Assert.DoesNotContain("old user 2",texts);
  Assert.DoesNotContain("old answer 29",texts);
  Assert.True(Array.IndexOf(texts,"old user 29")<summaryIndex);
  Assert.True(Array.IndexOf(texts,"old user 3")<summaryIndex);
 }
 [Fact]public async Task Compaction_leaves_headroom_instead_of_triggering_again_on_a_small_followup()
 {
  var model=Connection(20000);var counter=new Characters();using var summary=new Summary(false);var measurements=new List<AgentContextTiming>();
  var history=Enumerable.Range(0,15).SelectMany(i=>new[]{new ChatMessage(ChatRole.User,new string('q',500)),new ChatMessage(ChatRole.Assistant,new string('a',500))}).Append(new(ChatRole.User,"current request")).ToArray();
  var reduced=await AgentRequestContext.PrepareAsync(history,null,model,counter,summary,default,report:measurements.Add);
  Assert.True(counter.Count(model,AgentMessages.ToProvider(reduced),[])<AgentContextPolicy.RequestLimit(model)*AgentContextPolicy.CompactionTargetRatio);
  await AgentRequestContext.PrepareAsync(reduced.Append(new(ChatRole.Assistant,new string('x',500))).Append(new(ChatRole.User,"continue")).ToArray(),null,model,counter,summary,default,report:measurements.Add);
  Assert.Single(measurements,m=>m.Attempted);Assert.Equal(1,summary.Calls);
 }
 [Fact]public async Task Group_batch_keeps_author_content_and_mentions_in_the_protected_current_request()
 {
  var source=new AgentTurn{Id=Guid.NewGuid(),AuthorId=Guid.NewGuid(),AuthorName="常明亮",Input="J20 是 3M 的，底座是 30x30",PolicyJson=JsonSerializer.Serialize(new{mentions=new[]{ConversationMention.Xiaoyi}})};
  var request=AgentService.GroupRequest([source],[source.Id]);var input=Enumerable.Range(0,20).SelectMany(i=>new[]{new ChatMessage(ChatRole.User,new string('x',500)),new ChatMessage(ChatRole.Assistant,new string('y',500))}).Append(new(ChatRole.User,request)).ToArray();
  var reduced=await AgentRequestContext.PrepareAsync(input,null,Connection(4000),new Characters(),null,default);
  var current=Assert.Single(reduced,m=>m.Text==request);using var json=JsonDocument.Parse(current.Text);var message=Assert.Single(json.RootElement.GetProperty("messages").EnumerateArray());Assert.Equal(source.Input,message.GetProperty("content").GetString());Assert.Equal(source.AuthorId,message.GetProperty("authorId").GetGuid());Assert.Equal(source.AuthorName,message.GetProperty("authorName").GetString());Assert.Single(message.GetProperty("mentions").EnumerateArray());
 }
 [Fact]public async Task Compacted_prefix_is_reused_when_framework_returns_full_history_with_new_receipts()
 {
  var connection=Connection(20000);var counter=new Characters();using var summary=new Summary(false);var session=new AgentRequestContext.Session();var measurements=new List<AgentContextTiming>();
  var history=LongHistory();
  var first=await AgentRequestContext.PrepareAsync(history,null,connection,counter,summary,default,session,report:measurements.Add);
  ChatMessage[] next=[new(ChatRole.System,"current guidance"),..history,new(ChatRole.Assistant,[new FunctionCallContent("next","query",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("next","new evidence")])];
  var second=await AgentRequestContext.PrepareAsync(next,null,connection,counter,summary,default,session,report:measurements.Add);
  Assert.Single(measurements,m=>m.Attempted);Assert.Equal(1,summary.Calls);Assert.Contains(second,m=>m.Text=="current request");Assert.Contains(second,m=>m.Text=="current guidance");
  Assert.Contains(second.SelectMany(m=>m.Contents).OfType<FunctionResultContent>(),r=>r.CallId=="next");Assert.Contains(second.SelectMany(m=>m.Contents).OfType<FunctionCallContent>(),r=>r.CallId=="next");
  Assert.Equal(first.Count+3,second.Count);Assert.Equal(31,history.Length);Assert.Equal(new string('q',500),history[0].Text);
  // A large new receipt still passes through the budget check after prefix reuse.
  next[^1].Contents=[new FunctionResultContent("next",new string('z',30000))];
  await Assert.ThrowsAsync<RuleViolation>(()=>AgentRequestContext.PrepareAsync(next,null,connection,counter,null,default,session,report:measurements.Add));
 }
 [Theory][InlineData("content")][InlineData("user")][InlineData("scope")]
 public async Task Checkpoint_is_invalidated_by_changed_history_current_request_or_model_scope(string change)
 {
  var connection=Connection(20000);var counter=new Characters();using var summary=new Summary(false);var session=new AgentRequestContext.Session();var history=LongHistory();
  await AgentRequestContext.PrepareAsync(history,null,connection,counter,summary,default,session);
  if(change=="content")history[0].Contents=[new TextContent(new string('y',500))];
  if(change=="user")history[^1].Contents=[new TextContent("edited request")];
  if(change=="scope")connection=Connection(20000);
  var measurements=new List<AgentContextTiming>();
  await AgentRequestContext.PrepareAsync(history,null,connection,counter,summary,default,session,report:measurements.Add);Assert.Equal(2,summary.Calls);
  Assert.Equal(change=="scope"?"scope_changed":"history_changed",Assert.Single(measurements).CheckpointStatus);
 }
 static ChatMessage[] LongHistory()=>Enumerable.Range(0,15).SelectMany(i=>new[]{new ChatMessage(ChatRole.User,new string('q',500)){MessageId="u"+i},new ChatMessage(ChatRole.Assistant,new string('a',500)){MessageId="a"+i}}).Append(new(ChatRole.User,"current request"){MessageId="current"}).ToArray();
 [Fact]public async Task One_usage_spike_does_not_repeat_compaction_across_later_tool_rounds()
 {
  var connection=Connection(40000);var counter=new MonoFlow.Infrastructure.AgentTokenCounter();var baseline=new MonoFlow.Infrastructure.AgentTokenCounter();var session=new AgentRequestContext.Session();using var summary=new Summary(false);var history=LongHistory();var measurements=new List<AgentContextTiming>();
  var initial=AgentMessages.ToProvider(history);for(var i=0;i<3;i++)counter.Observe(connection,initial,[],baseline.Count(connection,initial,[]));
  Assert.True(counter.Count(connection,initial,[])<AgentContextPolicy.RequestLimit(connection)*AgentContextPolicy.HistoryTriggerRatio);
  counter.Observe(connection,initial,[],baseline.Count(connection,initial,[])*4);
  for(var i=0;i<5;i++){
   var sent=await AgentRequestContext.PrepareAsync(history,null,connection,counter,summary,default,session,report:measurements.Add);
   Assert.Contains(sent,m=>m.Text=="current request");if(i>0)Assert.Contains(sent.SelectMany(m=>m.Contents).OfType<FunctionResultContent>(),r=>r.CallId=="next"+(i-1));
   var actual=AgentMessages.ToProvider(sent);counter.Observe(connection,actual,[],baseline.Count(connection,actual,[]));
   history=[..history,new(ChatRole.Assistant,[new FunctionCallContent("next"+i,"query",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("next"+i,"new evidence")])];
  }
  Assert.Single(measurements,m=>m.Attempted);Assert.Equal(1,summary.Calls);
 }
 [Fact]public async Task Summary_reuses_identical_success_and_defers_failed_retries_without_swallowing_cancellation()
 {
  using var transport=new Summary(false);using var client=new AgentSummaryChatClient(transport);
  ChatMessage[] input=[new(ChatRole.User,"old context")];var first=await client.GetResponseAsync(input);Assert.Same(first,await client.GetResponseAsync(input));Assert.Equal(1,transport.Calls);
  await client.GetResponseAsync(input,new(){Instructions="different constraints"});Assert.Equal(2,transport.Calls);
  using var failing=new Summary(true);var clock=new TestClock();using var retries=new AgentSummaryChatClient(failing,clock);
  await Assert.ThrowsAsync<InvalidOperationException>(()=>retries.GetResponseAsync(input));
  await Assert.ThrowsAsync<InvalidOperationException>(()=>retries.GetResponseAsync([new(ChatRole.User,"new context")]));Assert.Equal(1,failing.Calls);
  clock.Now=clock.Now.AddMinutes(2);await Assert.ThrowsAsync<InvalidOperationException>(()=>retries.GetResponseAsync(input));Assert.Equal(1,failing.Calls);
  await Assert.ThrowsAsync<InvalidOperationException>(()=>retries.GetResponseAsync([new(ChatRole.User,"new context")]));Assert.Equal(2,failing.Calls);
  using var cancelled=new CancellationTokenSource();cancelled.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>retries.GetResponseAsync(input,cancellationToken:cancelled.Token));
 }
 [Fact]public async Task Summary_limits_output_and_rejects_a_truncated_result_before_it_can_replace_evidence()
 {
  using var transport=new Summary(false);using var client=new AgentSummaryChatClient(transport);var options=new ChatOptions{MaxOutputTokens=8000};
  await client.GetResponseAsync([new(ChatRole.User,"old evidence")],options);Assert.Equal(2048,transport.OutputLimit);Assert.Equal(8000,options.MaxOutputTokens);
  using var incomplete=new AgentSummaryChatClient(new Summary(false,true));
  var reduced=await AgentRequestContext.PrepareAsync(LongHistory(),null,Connection(7000),new Characters(),incomplete,default);
  Assert.Contains(reduced,m=>m.Text=="current request");Assert.DoesNotContain(reduced,m=>m.Text.Contains("Older work was checked"));
 }
 sealed class TestClock:TimeProvider{public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}
 [Fact]public async Task Stored_checkpoint_reuses_the_prefix_across_turns_but_not_a_different_audience_session()
 {
  var connection=Connection(20000);var state=new AgentSessionStateBag();var first=new AgentRequestContext.Session();first.Bind(state);
  using var summary=new Summary(false);var history=LongHistory();var notes=new List<AgentContextTiming>();
  await AgentRequestContext.PrepareAsync(history,null,connection,new Characters(),summary,default,first,report:notes.Add);
  var restored=new AgentRequestContext.Session();restored.Bind(AgentSessionStateBag.Deserialize(state.Serialize()));
  ChatMessage[] next=[new(ChatRole.System,"new rules"),..history,new(ChatRole.Assistant,"finished previous turn"),new(ChatRole.User,"continue on the next turn")];
  var reduced=await AgentRequestContext.PrepareAsync(next,null,connection,new Characters(),summary,default,restored,report:notes.Add);
  Assert.Equal(1,summary.Calls);Assert.True(notes[^1].Reused);Assert.False(notes[^1].Compacted);Assert.Contains(reduced,m=>m.Text=="continue on the next turn");Assert.Contains(reduced,m=>m.Text=="new rules");
  var changedAudience=new AgentRequestContext.Session();changedAudience.Bind(new AgentSessionStateBag());
  await AgentRequestContext.PrepareAsync(next,null,connection,new Characters(),summary,default,changedAudience);Assert.Equal(2,summary.Calls);
 }
 [Fact]public async Task Readable_receipts_are_tightened_before_calling_the_summarizer()
 {
  var turn=Guid.NewGuid();var raw=AgentToolResultProjection.Reduce(JsonSerializer.Serialize(new{productId=turn,businessSaved=false,items=Enumerable.Range(0,10).Select(i=>new{id=i,description=new string('x',600)})}),turn,2);
  ChatMessage[] messages=[new(ChatRole.User,"keep the request"),new(ChatRole.Assistant,[new FunctionCallContent("read","get_products",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("read",raw)])];
  using var summary=new Summary(false);var measurements=new List<AgentContextTiming>();
  var reduced=await AgentRequestContext.PrepareAsync(messages,null,Connection(9000),new Characters(),summary,default,report:measurements.Add);
  Assert.Equal(0,summary.Calls);Assert.Equal(raw,messages[^1].Contents.OfType<FunctionResultContent>().Single().Result);
  var receipt=reduced[^1].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;Assert.Contains(turn.ToString(),receipt);Assert.Contains("businessSaved",receipt);Assert.Contains("readback",receipt);Assert.True(receipt.Length<=3000);
  Assert.True(measurements.Single().Compacted);Assert.True(measurements[0].AfterTokens<measurements[0].BeforeTokens);Assert.Equal(0,measurements[0].SummaryMs);
 }
 [Fact]public async Task Compaction_progress_is_published_only_for_a_real_summary_request()
 {
  var notifications=0;using var transport=new Summary(false);
  using var observed=new AgentRunChatClient(transport,30,()=>Task.CompletedTask,_=>Task.CompletedTask,_=>Task.CompletedTask,ready:()=>{notifications++;return Task.CompletedTask;});
  using var summary=new AgentSummaryChatClient(observed);var connection=Connection(20000);var history=LongHistory();
  await AgentRequestContext.PrepareAsync(history,null,connection,new Characters(),summary,default);
  await AgentRequestContext.PrepareAsync(history,null,connection,new Characters(),summary,default);
  Assert.Equal(1,notifications);Assert.Equal(1,transport.Calls); // 相同摘要复用成功结果，不重复显示整理。
  var raw=AgentToolResultProjection.Reduce(JsonSerializer.Serialize(new{items=Enumerable.Range(0,10).Select(i=>new{id=i,description=new string('x',600)})}),Guid.NewGuid(),1);
  ChatMessage[] receipts=[new(ChatRole.User,"current request"),new(ChatRole.Assistant,[new FunctionCallContent("read","get_products",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("read",raw)])];
  var measurements=new List<AgentContextTiming>();
  await AgentRequestContext.PrepareAsync(receipts,null,Connection(9000),new Characters(),summary,default,report:measurements.Add);
  Assert.True(measurements[^1].Compacted);Assert.Equal(1,notifications);Assert.Equal(1,transport.Calls);
  await AgentRequestContext.PrepareAsync([new(ChatRole.User,"only current request")],new(){Instructions=new string('x',8200)},Connection(12000),new Characters(),summary,default);
  Assert.Equal(1,notifications);Assert.Equal(1,transport.Calls); // 没有可摘要的历史时也不显示整理。
 }
 [Fact]public async Task A_new_user_append_does_not_drop_an_earlier_commit_receipt_from_the_same_turn()
 {
  var turn=Guid.NewGuid();ChatMessage[] history=[..LongHistory(),new(ChatRole.User,"save it"){MessageId=turn+"/user"},new(ChatRole.Assistant,[new FunctionCallContent("saved","commit_proposal",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("saved","{\"businessSaved\":true,\"resultId\":\"do-not-repeat\"}")]),new(ChatRole.User,"also explain the result"){MessageId=turn+"/append/1"},new(ChatRole.Assistant,"working")];
  using var summary=new Summary(false);var reduced=await AgentRequestContext.PrepareAsync(history,null,Connection(7000),new Characters(),summary,default,protectedTurn:turn);
  Assert.Contains(reduced,m=>m.Text=="save it");Assert.Contains(reduced,m=>m.Text=="also explain the result");Assert.Contains(reduced.SelectMany(m=>m.Contents).OfType<FunctionResultContent>(),r=>r.CallId=="saved");Assert.Contains(reduced.SelectMany(m=>m.Contents).OfType<FunctionCallContent>(),r=>r.CallId=="saved");
 }
 [Fact]public void Approval_keeps_a_reusable_prefix_and_native_call_response_intact()
 {
  var connection=Connection(400000);var bag=new AgentSessionStateBag();var session=new AgentRequestContext.Session();session.Bind(bag);
  var call=new FunctionCallContent("commit","commit_proposal",new Dictionary<string,object?>());var approval=new ToolApprovalRequestContent("approval",call);
  var question=new ChatMessage(ChatRole.User,"original goal"){MessageId="old/user"};var summary=new ChatMessage(ChatRole.Assistant,"earlier goal and evidence");
  var pending=new ChatMessage(ChatRole.Assistant,[call,approval]){MessageId="pending"};var response=new ChatMessage(ChatRole.User,[approval.CreateResponse(true)]){MessageId="response"};
  ChatMessage[] source=[question,new(ChatRole.Assistant,"large history"),pending,response];
  session.Remember(source,[summary,pending,response],connection,null);
  var restored=new AgentRequestContext.Session();restored.Bind(AgentSessionStateBag.Deserialize(bag.Serialize()));
  var applied=restored.Apply([..source,new(ChatRole.Tool,[new FunctionResultContent("commit","saved")])],connection);
  Assert.Equal("prefix_reused",restored.CheckpointStatus);Assert.Equal(4,applied.Count);Assert.Same(pending,applied[1]);Assert.Same(response,applied[2]);Assert.Same(approval,applied[1].Contents[1]);
  var changed=source.ToArray();changed[0]=new(ChatRole.User,"changed goal");Assert.Same(changed,restored.Apply(changed,connection));Assert.Equal("history_changed",restored.CheckpointStatus);
 }
 [Fact]public async Task Compaction_protects_approval_tail_and_reuses_it_on_the_next_request()
 {
  var connection=Connection(20000);var session=new AgentRequestContext.Session();session.Bind(new AgentSessionStateBag());using var summary=new Summary(false);
  var call=new FunctionCallContent("commit","commit_proposal",new Dictionary<string,object?>());var approval=new ToolApprovalRequestContent("approval",call);
  var pending=new ChatMessage(ChatRole.Assistant,[call,approval]){MessageId="pending"};var response=new ChatMessage(ChatRole.User,[approval.CreateResponse(true)]){MessageId="response"};
  ChatMessage[] source=[..LongHistory(),pending,response];
  var first=await AgentRequestContext.PrepareAsync(source,null,connection,new Characters(),summary,default,session);
  Assert.Contains(first,m=>m.Contents.Contains(approval));Assert.Contains(first,m=>m.Contents.Contains(response.Contents[0]));
  Assert.True(first.ToList().FindIndex(m=>m.Contents.Contains(approval))<first.ToList().FindIndex(m=>m.Contents.Contains(response.Contents[0])));
  var calls=summary.Calls;var notes=new List<AgentContextTiming>();
  await AgentRequestContext.PrepareAsync(source,null,connection,new Characters(),summary,default,session,report:notes.Add);
  Assert.Equal(calls,summary.Calls);Assert.True(Assert.Single(notes).Reused);
 }
 [Fact]public async Task Old_receipts_stay_full_until_capacity_requires_projection()
 {
  var connection=Connection(400000);var turn=Guid.NewGuid();var raw=AgentToolResultProjection.Reduce(JsonSerializer.Serialize(new{items=Enumerable.Range(0,10).Select(i=>new{id=i,description=new string('x',600)})}),turn,1);
  ChatMessage[] history=[new(ChatRole.User,"old task"),new(ChatRole.Assistant,[new FunctionCallContent("a","get_products",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("a",raw)]),new(ChatRole.Assistant,"completed"),new(ChatRole.User,"new task")];
  using var summary=new Summary(false);var bag=new AgentSessionStateBag();var session=new AgentRequestContext.Session();session.Bind(bag);
  var reduced=await AgentRequestContext.PrepareAsync(history,null,connection,new Characters(),summary,default,session);
  Assert.Equal(0,summary.Calls);Assert.Equal(raw,((FunctionResultContent)history[2].Contents[0]).Result);Assert.Equal(raw,((FunctionResultContent)reduced[2].Contents[0]).Result);Assert.Equal("new task",reduced[^1].Text);Assert.DoesNotContain(reduced,m=>m.Text.StartsWith("[工具回执回读索引]",StringComparison.Ordinal));
  var restored=new AgentRequestContext.Session();restored.Bind(AgentSessionStateBag.Deserialize(bag.Serialize()));var notes=new List<AgentContextTiming>();
  var next=await AgentRequestContext.PrepareAsync([..history,new(ChatRole.Assistant,"done"),new(ChatRole.User,"next")],null,connection,new Characters(),summary,default,restored,report:notes.Add);
  Assert.False(Assert.Single(notes).Reused);Assert.Equal(0,summary.Calls);Assert.Equal(raw,((FunctionResultContent)next[2].Contents[0]).Result);
 }
 [Fact]public async Task Capacity_projection_exposes_a_readback_index_and_keeps_it_in_the_session_checkpoint()
 {
  var turn=Guid.NewGuid();var current=Guid.NewGuid();var raw=AgentToolResultProjection.Reduce(JsonSerializer.Serialize(new{items=Enumerable.Range(0,10).Select(i=>new{id=i,description=new string('x',600)})}),turn,3);
  ChatMessage[] history=[new(ChatRole.User,"old task"),new(ChatRole.Assistant,[new FunctionCallContent("a","get_products",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("a",raw)]),new(ChatRole.Assistant,"completed"),new(ChatRole.User,"new task"){MessageId=current+"/user"}];
  using var summary=new Summary(false);var state=new AgentSessionStateBag();var session=new AgentRequestContext.Session();session.Bind(state);
  var reduced=await AgentRequestContext.PrepareAsync(history,null,Connection(7000),new Characters(),summary,default,session,protectedTurn:current);
  var notice=Assert.Single(reduced,m=>m.Text.StartsWith("[工具回执回读索引]",StringComparison.Ordinal));
  Assert.Contains(turn.ToString(),notice.Text);Assert.Contains("\"round\":3",notice.Text);Assert.Contains("read_conversation_message",notice.Text);
  var restored=new AgentRequestContext.Session();restored.Bind(AgentSessionStateBag.Deserialize(state.Serialize()));
  Assert.Contains(restored.Readbacks,item=>item.TurnId==turn&&item.Round==3);
  var nextTurn=Guid.NewGuid();
  var second=await AgentRequestContext.PrepareAsync([..history,new(ChatRole.Assistant,"done"),new(ChatRole.User,"continue"){MessageId=nextTurn+"/user"}],null,Connection(7000),new Characters(),summary,default,restored,protectedTurn:nextTurn);
  Assert.Contains(second,m=>m.Text.StartsWith("[工具回执回读索引]",StringComparison.Ordinal));
 }
 [Fact]public void Document_read_receipts_expose_pages_and_start_from_the_latest_read()
 {
  var file=Guid.NewGuid();var first=new AgentToolResult{TurnId=Guid.NewGuid(),Round=1,Tool="read_conversation_file",Result=JsonSerializer.Serialize(new{status="read",source=new{id=file,name="合同.pdf"},totalPages=10,readPages="1-4",readPageNumbers=new[]{1,2,3,4},unreadPages=new[]{5,6,7,8,9,10},failedPages=Array.Empty<int>(),isComplete=false})};
  var latest=new AgentToolResult{TurnId=Guid.NewGuid(),Round=2,Tool="read_conversation_file",Result=JsonSerializer.Serialize(new{status="read",source=new{id=file,name="合同.pdf"},totalPages=10,readPages="5-8",readPageNumbers=new[]{1,2,3,4,5,6,7,8},unreadPages=new[]{9,10},failedPages=Array.Empty<int>(),isComplete=false})};
  var reference=new AgentToolResult{TurnId=Guid.NewGuid(),Round=3,Tool="read_conversation_file",Result=JsonSerializer.Serialize(new{status="available",source=new{id=file,name="合同.pdf"},fileSource=new{kind="conversation",id=file},contentIncluded=false})};
  var read=AgentToolResultMemory.DocumentReads([first,latest,reference])[file];
  Assert.Equal("合同.pdf",read.FileName);Assert.Equal(8,read.ReadPageNumbers.Length);Assert.Equal(new[]{9,10},read.UnreadPages);Assert.Equal(latest.TurnId,read.TurnId);Assert.Equal(2,read.Round);
 }
 static ModelConnection Connection(int capacity)=>new(){CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.invalid",Model="fake",Ciphertext="test",ContextWindow=capacity};
 sealed class Characters:IAgentTokenCounter{public int Count(ModelConnection c,IReadOnlyList<object> m,IReadOnlyList<AgentTool> t)=>JsonSerializer.Serialize(m).Length+t.Sum(x=>x.Description.Length+x.Schema.GetRawText().Length);}
 sealed class PerMessage:IAgentTokenCounter
 {
  public int Count(ModelConnection c,IReadOnlyList<object> m,IReadOnlyList<AgentTool> t)=>m.Count*100+t.Sum(x=>x.Description.Length+x.Schema.GetRawText().Length);
  public int CountForCompaction(ModelConnection c,IReadOnlyList<object> m,IReadOnlyList<AgentTool> t)=>Count(c,m,t);
 }
 sealed class Summary(bool fail,bool incomplete=false):IChatClient
 {
  public int Calls;public int? OutputLimit;
  public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default){Calls++;OutputLimit=options?.MaxOutputTokens;if(fail)throw new InvalidOperationException("summary unavailable");return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,"Older work was checked. Preserve current receipts.")){FinishReason=incomplete?ChatFinishReason.Length:ChatFinishReason.Stop});}
  public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m,ChatOptions? o=null,CancellationToken t=default)=>throw new NotSupportedException();
  public object? GetService(Type type,object? key=null)=>null;public void Dispose(){}
 }
}
