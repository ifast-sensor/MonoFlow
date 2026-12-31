#pragma warning disable MAAI001 // 摘要输入仍按 MAF 工具调用分组裁剪。
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
namespace MonoFlow.Application;

// 同次运行复用成功摘要，失败后延迟重试，避免反复等待同一内容。
internal sealed class AgentSummaryChatClient(IChatClient client,TimeProvider? clock=null,ModelConnection? connection=null,IAgentTokenCounter? counter=null):DelegatingChatClient(client)
{
 readonly TimeProvider time=clock??TimeProvider.System;
 string? completedKey,failedKey;ChatResponse? completed;DateTimeOffset retryAt;
 // 相同输入复用成功结果；失败输入本轮不重试，其他摘要等待 60 秒后再尝试。
 public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default)
 {
  cancellationToken.ThrowIfCancellationRequested();var input=messages.ToArray();
  options=options?.Clone()??new();options.MaxOutputTokens=Math.Min(options.MaxOutputTokens??AgentContextPolicy.SummaryOutputTokens,AgentContextPolicy.SummaryOutputTokens);
  var key=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{messages=AgentMessages.ToProvider(input),options?.Instructions,options?.MaxOutputTokens,options?.ModelId})));
  if(key==completedKey&&completed is not null)return completed;
  if(key==failedKey||time.GetUtcNow()<retryAt)throw new InvalidOperationException("Summary retry deferred for this run.");
  using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);timeout.CancelAfter(TimeSpan.FromSeconds(AgentContextPolicy.SummaryTimeoutSeconds));
  try{
   var (bounded,notice)=await BoundInput(input,timeout.Token);
   ChatResponse response;
   try{response=await base.GetResponseAsync(bounded,options,timeout.Token);}
   catch(OperationCanceledException ex)when(!cancellationToken.IsCancellationRequested&&timeout.IsCancellationRequested){throw new TimeoutException("Context summary timed out.",ex);}
   if(response.FinishReason==ChatFinishReason.Length||string.IsNullOrWhiteSpace(response.Text))throw new InvalidOperationException("Context summary is incomplete.");
   if(notice is not null)response.Messages.Insert(0,new(ChatRole.Assistant,notice));
   completed=response;completedKey=key;return response;
  }
  catch(Exception)when(!cancellationToken.IsCancellationRequested){failedKey=key;retryAt=time.GetUtcNow().AddSeconds(60);throw;}
 }
 // 旧历史再大也不整包送去摘要；保留较近的完整组，明确告知模型遗漏范围和回读入口。
 async Task<(IReadOnlyList<ChatMessage> Messages,string? Notice)> BoundInput(ChatMessage[] input,CancellationToken token)
 {
  if(connection is null)return(input,null);
  var measure=counter??AgentRequestContext.FallbackCounter;
  var limit=Math.Min(AgentContextPolicy.SummaryInputTokens,AgentContextPolicy.RequestLimit(connection)/2);
  var original=measure.CountForCompaction(connection,AgentMessages.ToProvider(input),[]);
  if(original<limit)return(input,null);
  var budget=new AgentCompactionBudget(connection,measure,token);budget.Calibrate(input,original);
  var trigger=new CompactionTrigger(i=>budget.Count(i.GetIncludedMessages())>=limit-1024);
  var kept=(await new TruncationCompactionStrategy(trigger,0).AsChatReducer().ReduceAsync(input,token)).ToArray();
  // MAF 保留最后一个不可分组；摘要来源中的超大单组可整体省略，不能拆开调用与回执。
  if(budget.Count(kept)>=limit-1024)kept=kept.Where(m=>m.Role==ChatRole.System||m.Role.Value=="developer").ToArray();
  if(budget.Count(kept)>=limit-1024)throw new InvalidOperationException("Summary instructions exceed the input budget.");
  var omitted=input.Length-kept.Length;
  var notice=$"[历史范围受限] {omitted} 条较早消息未进入摘要，不代表已处理或已取消。需要时通过 search_conversation_history 检索、read_conversation_message 回读；不能据此猜测业务状态。";
  var messages=kept.ToList();messages.Insert(messages.TakeWhile(m=>m.Role==ChatRole.System||m.Role.Value=="developer").Count(),new(ChatRole.User,notice));
  return(messages,notice);
 }
}
