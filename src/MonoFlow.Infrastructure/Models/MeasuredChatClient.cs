using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using System.ClientModel.Primitives;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Provider parameters and transport metadata; the SDK owns message conversion and streaming parsing.
internal sealed class ChatTransportMetrics(HttpClient inner,ModelConnection connection,bool summary):HttpMessageHandler
{
 readonly System.Collections.Generic.Queue<string> reasoning=new();
 public string[] DrainReasoning(){var result=reasoning.ToArray();reasoning.Clear();return result;}
 public long InputBytes;public long? CacheWriteTokens;public long? CacheReadTokens;public readonly HashSet<string> Fields=[];
 public void Reset(){InputBytes=0;CacheWriteTokens=null;CacheReadTokens=null;Fields.Clear();reasoning.Clear();}
 protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
 {
  var streaming=false;
  if(request.Content is not null){
   var bytes=await request.Content.ReadAsByteArrayAsync(token);
   if(summary||connection.ReasoningEffort.Length>0){
    var body=JsonNode.Parse(bytes)!;
    if(summary&&AgentWebTools.KnownHybrid(connection))body["enable_thinking"]=false;
    else foreach(var parameter in ModelReasoning.Parameters(connection))body[parameter.Key]=JsonSerializer.SerializeToNode(parameter.Value);
    if(summary){var key=body["max_completion_tokens"] is null?"max_tokens":"max_completion_tokens";body[key]=Math.Min(body[key]?.GetValue<int>()??AgentContextPolicy.SummaryOutputTokens,AgentContextPolicy.SummaryOutputTokens);}
    bytes=Encoding.UTF8.GetBytes(body.ToJsonString());request.Content.Dispose();request.Content=new ByteArrayContent(bytes);request.Content.Headers.ContentType=new("application/json");
   }
   InputBytes=bytes.Length;using var sent=JsonDocument.Parse(bytes);streaming=sent.RootElement.TryGetProperty("stream",out var flag)&&flag.ValueKind==JsonValueKind.True;
  }
  using var forwarded=new HttpRequestMessage(request.Method,request.RequestUri){Content=request.Content,Version=request.Version,VersionPolicy=request.VersionPolicy};foreach(var header in request.Headers)forwarded.Headers.TryAddWithoutValidation(header.Key,header.Value);
  var response=await inner.SendAsync(forwarded,HttpCompletionOption.ResponseHeadersRead,token);
  try{
   await PrepareResponseAsync(response,streaming,token);
   return response;
  }catch{response.Dispose();throw;}
 }
 static async Task PrepareResponseAsync(HttpResponseMessage response,bool streaming,CancellationToken token)
 {
  if(response.Content.Headers.ContentLength>16*1024*1024)throw new RuleViolation("模型响应超过大小限制。");
  if(response.IsSuccessStatusCode&&response.Content.Headers.ContentType?.MediaType!="text/event-stream"){
   // net8 has no capped LoadIntoBufferAsync; the SDK still needs a re-readable body afterwards.
   var payload=await ReadCappedAsync(response.Content,token);
   var media=response.Content.Headers.ContentType;response.Content.Dispose();response.Content=new ByteArrayContent(payload);response.Content.Headers.ContentType=media;
   using var json=JsonDocument.Parse(payload);
   if(streaming){
    // Some compatible endpoints return a complete JSON response even when streaming is requested.
    var chunk=JsonNode.Parse(json.RootElement.GetRawText())!.AsObject();chunk["object"]="chat.completion.chunk";
    if(chunk["choices"] is JsonArray choices)foreach(var item in choices){var choice=item!.AsObject();choice["index"]??=0;choice["delta"]=choice["message"]?.DeepClone();choice.Remove("message");if(choice["delta"]?["tool_calls"] is JsonArray calls)for(var i=0;i<calls.Count;i++)calls[i]!["index"]=i;}
    response.Content.Dispose();response.Content=new StringContent("data: "+chunk.ToJsonString()+"\n\ndata: [DONE]\n\n",Encoding.UTF8,"text/event-stream");
   }
  }
  if(response.Content.Headers.ContentType?.MediaType=="text/event-stream"){
   var original=response.Content;var stream=await original.ReadAsStreamAsync(token);
   var limited=new StreamContent(new ResponseLimitStream(stream,original));
   foreach(var header in original.Headers)limited.Headers.TryAddWithoutValidation(header.Key,header.Value);
   response.Content=limited;
  }
 }
 public void Read(object? raw){if(raw is null)return;try{using var json=JsonDocument.Parse(ModelReaderWriter.Write(raw).ToMemory());Read(json.RootElement);}catch(NotSupportedException){} }
 void Read(JsonElement root){
  if(root.TryGetProperty("usage",out var usage)&&usage.ValueKind==JsonValueKind.Object){
   foreach(var name in new[]{"prompt_tokens_details","input_tokens_details"})
    if(usage.TryGetProperty(name,out var details)&&details.ValueKind==JsonValueKind.Object){
     CacheReadTokens=Number(details,"cached_tokens")??CacheReadTokens;
     CacheWriteTokens=Number(details,"cache_creation_input_tokens")??Number(details,"cache_write_tokens")??CacheWriteTokens;
    }
   CacheWriteTokens=Number(usage,"cache_write_tokens")??CacheWriteTokens;
  }
  if(root.TryGetProperty("choices",out var choices))foreach(var choice in choices.EnumerateArray()){
   var message=choice.TryGetProperty("message",out var m)?m:choice.TryGetProperty("delta",out var d)?d:default;
   if(message.ValueKind==JsonValueKind.Object){foreach(var name in new[]{"reasoning_content","reasoning"})if(message.TryGetProperty(name,out var thought)&&thought.ValueKind==JsonValueKind.String&&thought.GetString() is {Length:>0} text){reasoning.Enqueue(text);break;}}
   if(message.ValueKind==JsonValueKind.Object)foreach(var name in new[]{"content","reasoning_content","reasoning","tool_calls"})if(message.TryGetProperty(name,out var field)&&field.ValueKind!=JsonValueKind.Null)Fields.Add(name);
  }
 }
 static long? Number(JsonElement value,string key)=>value.TryGetProperty(key,out var n)&&n.TryGetInt64(out var count)&&count>=0?count:null;
 static async Task<byte[]> ReadCappedAsync(HttpContent content,CancellationToken token){
  await using var source=await content.ReadAsStreamAsync(token);using var buffer=new MemoryStream();var chunk=new byte[81920];int read;
  while((read=await source.ReadAsync(chunk,token))>0){buffer.Write(chunk,0,read);if(buffer.Length>16*1024*1024)throw new RuleViolation("模型响应超过大小限制。");}
  return buffer.ToArray();
 }
}

internal sealed class MeasuredChatClient(IChatClient client,HttpClient transport,ChatTransportMetrics metrics,ModelConnection connection,IAgentTokenCounter? counter):DelegatingChatClient(client)
{
 static IReadOnlyList<AgentTool> Definitions(ChatOptions? options)=>options?.Tools?.OfType<AIFunctionDeclaration>().Select(t=>new AgentTool(t.Name,t.Description,t.JsonSchema)).ToArray()??[];
 static IReadOnlyList<object> ProviderInput(IEnumerable<ChatMessage> input,ChatOptions? options)=>AgentMessages.ToProvider(string.IsNullOrWhiteSpace(options?.Instructions)?input:input.Prepend(new ChatMessage(ChatRole.System,options.Instructions)));
 void Preflight(IReadOnlyList<ChatMessage> input,ChatOptions? options){if(counter?.Count(connection,ProviderInput(input,options),Definitions(options))>=AgentContextPolicy.InputCapacity(connection))throw new RuleViolation("对话超出模型上下文容量，请缩小需求。");}
 ModelObservation Observation(Stopwatch watch,string? model,string? id,UsageDetails? usage,long? first,string? finish,int calls)=>new(Guid.NewGuid(),model??"",id??"",metrics.InputBytes,watch.ElapsedMilliseconds,usage?.InputTokenCount,usage?.OutputTokenCount){CachedTokens=usage?.CachedInputTokenCount??metrics.CacheReadTokens,CacheWriteTokens=metrics.CacheWriteTokens,ReasoningTokens=usage?.ReasoningTokenCount,FirstOutputMs=first,FinishReason=finish??"",ToolCallCount=calls,ResponseFields=string.Join(",",metrics.Fields.Order(StringComparer.Ordinal))};
 void Calibrate(IEnumerable<ChatMessage> input,ChatOptions? options,UsageDetails? usage){if(usage?.InputTokenCount is long measured)counter?.Observe(connection,ProviderInput(input,options),Definitions(options),measured);}
 public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default)
 {
  var input=messages.ToArray();Preflight(input,options);metrics.Reset();var watch=Stopwatch.StartNew();
  try{var response=await base.GetResponseAsync(input,options,cancellationToken);metrics.Read(response.RawRepresentation);Calibrate(input,options,response.Usage);(response.AdditionalProperties??=new())["monoflow.observation"]=Observation(watch,response.ModelId,response.ResponseId,response.Usage,watch.ElapsedMilliseconds,response.FinishReason?.Value,response.Messages.SelectMany(m=>m.Contents).OfType<FunctionCallContent>().Count());return response;}
  catch(Exception ex){throw Failure(ex,Observation(watch,null,null,null,null,null,0),cancellationToken);}
 }
 public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,[EnumeratorCancellation]CancellationToken cancellationToken=default)
 {
  var input=messages.ToArray();Preflight(input,options);metrics.Reset();var watch=Stopwatch.StartNew();long? first=null;UsageDetails? usage=null;string? model=null,id=null,finish=null;var calls=new HashSet<string>();
  await using var iterator=base.GetStreamingResponseAsync(input,options,cancellationToken).GetAsyncEnumerator(cancellationToken);
  while(true){bool next;try{next=await iterator.MoveNextAsync();}catch(Exception ex){throw Failure(ex,Observation(watch,model,id,usage,first,finish,calls.Count),cancellationToken);}if(!next)break;
   var update=iterator.Current;metrics.Read(update.RawRepresentation);model=update.ModelId??model;id=update.ResponseId??id;finish=update.FinishReason?.Value??finish;
   if(update.Text.Length>0||update.Contents.Any(c=>c is FunctionCallContent))first??=watch.ElapsedMilliseconds;
   foreach(var call in update.Contents.OfType<FunctionCallContent>())calls.Add(call.CallId);
   foreach(var content in update.Contents.OfType<UsageContent>())usage=content.Details;
   var thought=string.Concat(metrics.DrainReasoning());if(thought.Length>0&&!update.Contents.Any(c=>c is TextReasoningContent))update.Contents.Add(new TextReasoningContent(thought));
   yield return update;
  }
  var observation=Observation(watch,model,id,usage,first,finish,calls.Count);
  if(finish is not("stop" or "tool_calls")){var error=new RuleViolation("模型输出未完整结束，本次工具未执行。","incomplete_tool_output");error.Data[nameof(ModelObservation)]=observation;throw error;}
  Calibrate(input,options,usage);yield return new(){AdditionalProperties=new(){["monoflow.observation"]=observation}};
 }
 static bool HasTimeout(Exception ex){for(Exception? e=ex;e is not null;e=e.InnerException)if(e is TimeoutException)return true;return false;}
 static Exception Failure(Exception ex,ModelObservation observation,CancellationToken token){
  Exception result=ex;
  if(ex is System.ClientModel.ClientResultException provider)result=new RuleViolation(provider.Status is 401 or 403?"模型凭据无效或无权调用，请联系管理员。":"模型服务暂时不可用，请稍后重试。",provider.Status switch{401 or 403=>"credentials",429=>"rate_limit",400 or 422=>"parameters",408 or 504=>"request_timeout",_=>HasTimeout(ex)?"request_timeout":"provider"});
  else if(ex is HttpRequestException or IOException){var timeout=false;for(Exception? e=ex;e is not null;e=e.InnerException)timeout|=e is TimeoutException;result=new RuleViolation(timeout?"模型请求超时。":"模型连接中断，请稍后重试。",timeout?"request_timeout":"network");}
  else if(ex is JsonException or ArgumentException or InvalidOperationException)result=new RuleViolation("模型响应格式无效。","protocol");
  result.Data[nameof(ModelObservation)]=observation;return result;
 }
 protected override void Dispose(bool disposing){base.Dispose(disposing);if(disposing)transport.Dispose();}
}


// Enforce the same byte limit for SDK-parsed streams and ordinary JSON responses.
internal sealed class ResponseLimitStream(Stream source,HttpContent owner):Stream
{
 long bytes;
 int Count(int read){bytes+=read;if(bytes>16*1024*1024)throw new RuleViolation("模型响应超过大小限制。");return read;}
 public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;
 public override long Length=>throw new NotSupportedException();public override long Position{get=>bytes;set=>throw new NotSupportedException();}
 public override int Read(byte[] buffer,int offset,int count)=>Count(source.Read(buffer,offset,count));
 public override int Read(Span<byte> buffer)=>Count(source.Read(buffer));
 public override async Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token)=>Count(await source.ReadAsync(buffer,offset,count,token));
 public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)=>Count(await source.ReadAsync(buffer,token));
 public override void Flush()=>throw new NotSupportedException();
 public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
 public override void SetLength(long value)=>throw new NotSupportedException();
 public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
 protected override void Dispose(bool disposing){if(disposing)owner.Dispose();base.Dispose(disposing);}
}
