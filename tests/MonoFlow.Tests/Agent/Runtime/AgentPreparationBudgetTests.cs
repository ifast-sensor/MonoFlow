using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentPreparationBudgetTests
{
 [Theory][InlineData(false)][InlineData(true)]public async Task Huge_history_bounds_summary_input_and_preserves_current_inputs_and_commit_receipts(bool fail)
 {
  var connection=Connection();var turn=Guid.NewGuid();
  var request=new ChatMessage(ChatRole.User,"核对新合同，只参考这次说明。"){MessageId=turn+"/user"};
  var addition=new ChatMessage(ChatRole.User,"同事补充：收货地址用玉林。"){MessageId=turn+"/append/peer"};
  ChatMessage[] history=[..Enumerable.Range(0,1000).Select(i=>new ChatMessage(i%2==0?ChatRole.User:ChatRole.Assistant,$"历史 {i} "+new string('x',8700))),request,addition,
   new(ChatRole.Assistant,[new FunctionCallContent("commit","commit_proposal",new Dictionary<string,object?>())]),
   new(ChatRole.Tool,[new FunctionResultContent("commit","{\"businessSaved\":true,\"resultId\":\"saved-once\"}")])];
  using var transport=new SummaryProbe(fail);var counter=new AgentTokenCounter();using var summary=new AgentSummaryChatClient(transport,connection:connection,counter:counter);var timings=new List<AgentContextTiming>();
  var result=await AgentRequestContext.PrepareAsync(history,new(){Instructions=new string('i',31000)},connection,counter,summary,default,protectedTurn:turn,report:timings.Add);
  Assert.Equal(1,transport.Calls);Assert.InRange(counter.Count(connection,AgentMessages.ToProvider(transport.Input),[]),1,AgentContextPolicy.SummaryInputTokens);
  Assert.Equal(ChatRole.System,transport.Input[0].Role);
  Assert.Contains(transport.Input,m=>m.Text.Contains("历史范围受限"));Assert.DoesNotContain(transport.Input,m=>m.Text.Contains(request.Text)||m.Text.Contains(addition.Text));
  Assert.Contains(result,m=>m.MessageId==request.MessageId);Assert.Contains(result,m=>m.MessageId==addition.MessageId);
  Assert.Contains(result.SelectMany(m=>m.Contents).OfType<FunctionResultContent>(),r=>r.Result!.ToString()!.Contains("saved-once"));
  Assert.True(timings.Single().BeforeTokens>8_000_000);Assert.True(timings[0].AfterTokens<timings[0].InputLimit);Assert.True(timings[0].DurationMs<15000,$"Local preparation took {timings[0].DurationMs}ms");
  if(!fail)Assert.Contains(result,m=>m.Text.Contains("历史范围受限"));Assert.Equal(1004,history.Length);
 }
 [Fact]public async Task An_indivisible_oversized_summary_group_is_omitted_as_a_whole()
 {
  var connection=Connection();using var transport=new SummaryProbe();using var summary=new AgentSummaryChatClient(transport,connection:connection,counter:new AgentTokenCounter());
  ChatMessage[] input=[new(ChatRole.System,"只摘要所给历史"),new(ChatRole.Assistant,[new FunctionCallContent("large","lookup",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("large",new string('x',100000))])];
  var result=await summary.GetResponseAsync(input);
  Assert.DoesNotContain(transport.Input.SelectMany(m=>m.Contents),c=>c is FunctionCallContent or FunctionResultContent);Assert.Contains("历史范围受限",result.Text);
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Summary_deadline_falls_back_but_user_cancellation_propagates(bool cancelUser)
 {
  var connection=Connection();var request=new ChatMessage(ChatRole.User,"保留本次请求"){MessageId="current"};
  ChatMessage[] input=[..Enumerable.Range(0,40).Select(i=>new ChatMessage(i%2==0?ChatRole.User:ChatRole.Assistant,new string('x',8000))),request];
  using var client=new SummaryProbe(block:true);using var cancellation=new CancellationTokenSource();if(cancelUser)cancellation.CancelAfter(100);
  var watch=Stopwatch.StartNew();var pending=AgentRequestContext.PrepareAsync(input,null,connection,new AgentTokenCounter(),client,cancellation.Token);
  if(cancelUser)await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await pending);
  else{var reduced=await pending;Assert.Contains(reduced,m=>m.MessageId=="current");Assert.True(watch.Elapsed<TimeSpan.FromSeconds(45));}
  Assert.Equal(1,client.Calls);Assert.True(client.Cancelled);Assert.Equal(41,input.Length);
 }
 [Fact]public async Task Deepseek_400k_history_is_locally_reduced_and_reused_without_losing_the_current_request()
 {
  var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://fixture.invalid",Model="deepseek-v4.1-flash-1017",Ciphertext="fixture",ApiFormat="responses",ContextWindow=400000,ReasoningEffort="medium"};
  var turn=Guid.NewGuid();var current=new ChatMessage(ChatRole.User,"仅说明当前请求，不重新执行历史任务。"){MessageId=turn+"/user"};
  var history=Enumerable.Range(0,1000).Select(i=>new ChatMessage(i%2==0?ChatRole.User:ChatRole.Assistant,$"历史讨论 {i}："+new string('x',8700)){MessageId="old/"+i}).Append(current).ToArray();
  var counter=new AgentTokenCounter();var session=new AgentRequestContext.Session();var timings=new List<AgentContextTiming>();var clock=Stopwatch.StartNew();
  var reduced=await AgentRequestContext.PrepareAsync(history,new(),connection,counter,null,default,session,turn,timings.Add,includeToolAvailability:true);var firstMs=clock.ElapsedMilliseconds;
  Assert.True(reduced.Count<history.Length);Assert.Contains(reduced,m=>m.MessageId==current.MessageId&&m.Text==current.Text);Assert.True(timings[0].AfterTokens<timings[0].InputLimit);
  clock.Restart();var next=await AgentRequestContext.PrepareAsync(history,new(),connection,counter,null,default,session,turn,timings.Add,includeToolAvailability:true);var reuseMs=clock.ElapsedMilliseconds;
  Assert.Contains(next,m=>m.MessageId==current.MessageId);Assert.True(timings[^1].Reused);
  if(Environment.GetEnvironmentVariable("MONOFLOW_PREPARATION_BENCHMARK_OUTPUT") is {Length:>0} output)await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{connection.Model,connection.ContextWindow,connection.ReasoningEffort,firstMs,reuseMs,timings},new JsonSerializerOptions{WriteIndented=true}));
 }
 static ModelConnection Connection()=>new(){CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://fixture.invalid",Model="deepseek-v4.1-flash-1017",Ciphertext="fixture",ApiFormat="responses",ContextWindow=400000,ReasoningEffort="medium"};
 sealed class SummaryProbe(bool fail=false,bool block=false):IChatClient
 {
  public ChatMessage[] Input=[];public int Calls;public bool Cancelled;
  public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default){
   Input=messages.ToArray();Calls++;if(fail)throw new InvalidOperationException("summary unavailable");
   if(block)try{await Task.Delay(Timeout.Infinite,cancellationToken);}catch(OperationCanceledException){Cancelled=true;throw;}
   return new(new ChatMessage(ChatRole.Assistant,"仅摘要可见的近期历史，原始证据按需回读。"));
  }
  public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m,ChatOptions? o=null,CancellationToken t=default)=>throw new NotSupportedException();
  public object? GetService(Type type,object? key=null)=>null;public void Dispose(){}
 }
}
