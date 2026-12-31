using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
namespace MonoFlow.Application;
// 统一请求鉴权、容量检查、超时与用量观测，把供应商进度传给界面。
internal sealed class AgentRunChatClient:DelegatingChatClient
{
 readonly Func<string,Task>? textOutput,reasoningOutput;readonly int seconds;readonly Func<Task> starting;readonly Func<ModelObservation,Task> observation;readonly Func<AgentNativeEvent,Task> native;readonly Func<Task>? authorize,ready;readonly Func<IReadOnlyList<ChatMessage>,ChatOptions?,CancellationToken,Task<IReadOnlyList<ChatMessage>>>? prepare;
 public AgentRunChatClient(IChatClient client,int seconds,Func<Task> starting,Func<ModelObservation,Task> observation,Func<AgentNativeEvent,Task> native,Func<Task>? authorize=null,Func<IReadOnlyList<ChatMessage>,ChatOptions?,CancellationToken,Task<IReadOnlyList<ChatMessage>>>? prepare=null,Func<string,Task>? textOutput=null,Func<string,Task>? reasoningOutput=null,Func<Task>? ready=null):base(client)
 {
  this.seconds=seconds;this.starting=starting;this.observation=observation;this.native=native;this.authorize=authorize;this.prepare=prepare;this.textOutput=textOutput;this.reasoningOutput=reasoningOutput;this.ready=ready;
  // 供应商内部续请求同样计费和检查预算，不能绕过外层请求边界。
  if(client.GetService<AgentModelChatClient>() is {} adapter){adapter.AuthorizeRequest=authorize;adapter.ObserveContinuation=observation;if(prepare is not null)adapter.PrepareContinuation=async(messages,options,ct)=>{var result=await Prepare(messages,options,ct);if(ready is not null)await ready();return result;};}
 }
 // 请求准备可能等待历史压缩或上下文服务，沿用单次时限，避免模型请求尚未发出就无限等待。
 async Task<IReadOnlyList<ChatMessage>> Prepare(IReadOnlyList<ChatMessage> messages,ChatOptions? options,CancellationToken token)
 {
  if(prepare is null)return messages;
  using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
  try{return await prepare(messages,options,timeout.Token);}
  catch(OperationCanceledException)when(!token.IsCancellationRequested&&timeout.IsCancellationRequested){throw new MonoFlow.Domain.RuleViolation("准备模型请求超时，请重试或缩小本次需求。","request_preparation_timeout");}
 }
 async Task Starting(){if(authorize is not null)await authorize();await starting();}
 // 传输层自行完成的中间请求单独记账，不占用主请求的轮次记录。
 static IEnumerable<ModelObservation> Absorbed(IDictionary<string,object?>? properties)=>properties?.TryGetValue(AgentModelChatClient.AbsorbedKey,out var raw)==true&&raw is IEnumerable<ModelObservation> items?items:[];
 public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default)
 {
  await Starting();IReadOnlyList<ChatMessage> outgoing=messages.ToArray();outgoing=await Prepare(outgoing,options,cancellationToken);if(ready is not null)await ready();using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);timeout.CancelAfter(TimeSpan.FromSeconds(seconds));var watch=Stopwatch.StartNew();
  ChatResponse response;
  try{response=await base.GetResponseAsync(outgoing,options,timeout.Token);}
  // 区分单次请求超时和用户取消，让 MAF 可在摘要超时后继续降级处理。
  catch(Exception ex)when(ex is not MonoFlow.Domain.RuleViolation||ex.Data[nameof(ModelObservation)] is ModelObservation){
   var timedOut=ex is OperationCanceledException&&!cancellationToken.IsCancellationRequested&&timeout.IsCancellationRequested;
   var failure=ex.Data[nameof(ModelObservation)] as ModelObservation??new(Guid.NewGuid(),options?.ModelId??"","",0,watch.ElapsedMilliseconds,null,null);
   await observation(failure with{Status=timedOut||ex is TimeoutException or MonoFlow.Domain.RuleViolation {Code:"request_timeout"}?"timeout":cancellationToken.IsCancellationRequested?"cancelled":"failed",ToolError=failure.ToolError??new(timedOut?"model_timeout":ex is MonoFlow.Domain.RuleViolation rule?rule.Code:"model_request_failed","",0)});
   if(timedOut)throw new TimeoutException("Model request timed out.",ex);throw;
  }
  foreach(var item in Absorbed(response.AdditionalProperties))await observation(item);
  await observation(response.AdditionalProperties?.TryGetValue("monoflow.observation",out var raw)==true&&raw is ModelObservation measured?measured:new(Guid.NewGuid(),response.ModelId??"",response.ResponseId??"",0,watch.ElapsedMilliseconds,response.Usage?.InputTokenCount,response.Usage?.OutputTokenCount));return response;
 }
 public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,[EnumeratorCancellation]CancellationToken cancellationToken=default)
 {
  await Starting();IReadOnlyList<ChatMessage> outgoing=messages.ToArray();outgoing=await Prepare(outgoing,options,cancellationToken);if(ready is not null)await ready();using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);timeout.CancelAfter(TimeSpan.FromSeconds(seconds));var watch=Stopwatch.StartNew();long? first=null;UsageDetails? usage=null;string model="",id="";var observed=false;var receipted=new HashSet<Guid>();
  await using var iterator=base.GetStreamingResponseAsync(outgoing,options,timeout.Token).GetAsyncEnumerator(timeout.Token);
  while(true){
   bool next;try{next=await iterator.MoveNextAsync();}catch(Exception ex){if(!ex.Data.Contains(nameof(ModelObservation)))ex.Data[nameof(ModelObservation)]=new ModelObservation(Guid.NewGuid(),model,id,0,watch.ElapsedMilliseconds,usage?.InputTokenCount,usage?.OutputTokenCount){FirstOutputMs=first};throw;}if(!next)break;
   var update=iterator.Current;
   // 只展示供应商输出，框架整理历史时产生的内部消息不交给界面。
   if(update.Role is null||update.Role==ChatRole.Assistant)foreach(var content in update.Contents){
    if(content is TextContent text&&text.Text.Length>0&&textOutput is not null)await textOutput(text.Text);
    if(content is TextReasoningContent thought&&thought.Text.Length>0&&reasoningOutput is not null)await reasoningOutput(thought.Text);
   }
   foreach(var receipt in Absorbed(update.AdditionalProperties))if(receipted.Add(receipt.Id))await observation(receipt);
   if(update.Text.Length>0||update.Contents.Any(c=>c is FunctionCallContent))first??=watch.ElapsedMilliseconds;
   if(update.AdditionalProperties?.TryGetValue("monoflow.native",out var item)==true&&item is AgentNativeEvent evt)await native(evt);
   if(update.AdditionalProperties?.TryGetValue("monoflow.observation",out var raw)==true&&raw is ModelObservation value){await observation(value);observed=true;}
   foreach(var details in update.Contents.OfType<UsageContent>())usage=details.Details;
   model=update.ModelId??model;id=update.ResponseId??id;yield return update;
  }
  if(!observed)await observation(new(Guid.NewGuid(),model,id,0,watch.ElapsedMilliseconds,usage?.InputTokenCount,usage?.OutputTokenCount){FirstOutputMs=first});
 }
}
