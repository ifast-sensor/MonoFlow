using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public interface IAgentChatClientFactory
{
 IChatClient Create(ModelConnection connection);
 IChatClient CreateSummary(ModelConnection connection)=>Create(connection);
}

// Compatibility at the provider boundary only. The framework owns tool execution and continuation.
public sealed class AgentModelChatClient(IAgentModel model,ModelConnection connection,bool summary=false):IChatClient
{
 // Three corrected answers to the same slip is the whole allowance for a turn. Beyond that the model is
 // not recovering, and these hidden requests must not outrun the round budget the framework counts.
 const int MaximumToolReceipts=3;
 internal Func<Task>? AuthorizeRequest{get;set;}
 internal Func<ModelObservation,Task>? ObserveContinuation{get;set;}
 internal Func<IReadOnlyList<ChatMessage>,ChatOptions?,CancellationToken,Task<IReadOnlyList<ChatMessage>>>? PrepareContinuation{get;set;}
 public object? GetService(Type serviceType,object? serviceKey=null)=>serviceKey is null&&serviceType.IsInstanceOfType(this)?this:null;
 public void Dispose(){}
 public const string AbsorbedKey="monoflow.absorbed";
 public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default)
 {
  var reply=await Complete(messages,options,null,null,cancellationToken);
  return Response(reply);
 }
 public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,[EnumeratorCancellation] CancellationToken cancellationToken=default)
 {
  var channel=Channel.CreateUnbounded<ChatResponseUpdate>(new(){SingleReader=true,SingleWriter=true});
  using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
  var id=Guid.NewGuid().ToString("N");var streamedText=false;
  async Task Produce()
  {
   try{
    var reply=await Complete(messages,options,delta=>{streamedText|=delta.Length>0;channel.Writer.TryWrite(new(ChatRole.Assistant,delta){MessageId=id});return Task.CompletedTask;},native=>{channel.Writer.TryWrite(new(){MessageId=id,AdditionalProperties=new(){["monoflow.native"]=native}});return Task.CompletedTask;},lifetime.Token);
    foreach(var native in reply.NativeEvents)channel.Writer.TryWrite(new(){MessageId=id,AdditionalProperties=new(){["monoflow.native"]=native}});
    foreach(var update in Response(reply).ToChatResponseUpdates()){
     // Text was already streamed; keep function calls, provider continuation and usage intact.
     if(streamedText)update.Contents=update.Contents.Where(c=>c is not TextContent).ToList();update.MessageId=id;channel.Writer.TryWrite(update);
    }
    channel.Writer.TryComplete();
   }catch(Exception ex){channel.Writer.TryComplete(ex);}
  }
  var producer=Produce();
  try{await foreach(var update in channel.Reader.ReadAllAsync(cancellationToken))yield return update;}
  finally{await lifetime.CancelAsync();await producer;}
 }
 async Task<AgentModelReply> Complete(IEnumerable<ChatMessage> messages,ChatOptions? options,Func<string,Task>? delta,Func<AgentNativeEvent,Task>? native,CancellationToken token)
 {
  var history=messages.ToList();var input=ProviderInput(history,options);var events=new List<AgentNativeEvent>();var definitions=Definitions(options);
  // Measured on MAF 1.25.0: the closing round passes Tools=null and never sets ToolMode, so an empty
  // definition list is the framework's own "no capability this request" signal. Vendor-native tools have
  // to be withdrawn with the business ones, otherwise the model can keep burning the round on searches.
  var granted=definitions.Count>0;var absorbed=new List<ModelObservation>();var toolReceipts=0;
  async Task RecordContinuation(ModelObservation observation){if(ObserveContinuation is not null)await ObserveContinuation(observation);else absorbed.Add(observation);}
  for(var continuation=0;continuation<8;continuation++){
   if(AuthorizeRequest is not null)await AuthorizeRequest();
   // Native continuations append signed provider output outside the MAF loop. Apply
   // the same capacity guard again, preserving that output and its call/result pairs.
   if(continuation>0&&PrepareContinuation is not null){history=(await PrepareContinuation(history,options,token)).ToList();input=ProviderInput(history,options);definitions=Definitions(options);}
   var reply=summary?await model.SummarizeAsync(connection,input,token):delta is null?await model.CompleteAsync(connection,input,definitions,token):await model.CompleteWithEventsAsync(connection,input,definitions,granted,delta,native!,token);
   events.AddRange(reply.NativeEvents);
   if(!reply.NeedsContinuation)
   {
    var outside=reply.Calls.Where(c=>!definitions.Any(tool=>tool.Name==c.Name)).ToArray();
    if(outside.Length>0)
    {
     // Answering that call means putting the provider's own assistant item and a tool output into the next
     // request, so it is only possible with the raw response. Without it, or past the allowance, the round
     // fails exactly as it did before this existed.
     if(reply.ProviderMessage is not {} provider||toolReceipts>=MaximumToolReceipts)throw new RuleViolation("小易这次没有返回可用的操作，请重试。","invalid_tool_response");
     toolReceipts++;
     if(reply.Observation is {} observed)await RecordContinuation(observed with{Phase="tool_receipt"});
     // The provider requires an output for every call in that item, so a mixed response answers all of
     // them: invented names get the reason, the valid ones are told they were skipped, not run.
     input.Add(provider);
     history.AddRange(Response(reply with{Observation=null}).Messages);
     foreach(var call in reply.Calls){var receipt=ToolReceipt(call,outside.Any(o=>o.Id==call.Id),definitions.Any(t=>t.Name=="search_tools"));input.Add(new{role="tool",tool_call_id=call.Id,content=receipt});history.Add(new(ChatRole.Tool,[new FunctionResultContent(call.Id,receipt)]));}
     continue;
    }
    return reply with{NativeEvents=events,Absorbed=absorbed};
   }
   if(reply.Observation is {} continued)await RecordContinuation(continued with{Phase="provider_continuation"});
   if(reply.ProviderMessage is null)break;
   input.Add(reply.ProviderMessage);
   history.AddRange(Response(reply with{NeedsContinuation=false,Observation=null}).Messages);
  }
  throw new RuleViolation("这次处理还没有完整结束，请重试。","provider_continuation");
 }
 static string ToolReceipt(AgentCall call,bool outside,bool canSearch)
 {
  var name=new string(call.Name.Where(c=>!char.IsControl(c)).Take(128).ToArray());
  object feedback=outside
   ?new{status="unknown_tool",tool=name,businessSaved=false,reason=$"当前请求未提供 {name}，该调用未执行，也没有任何业务写入。历史调用或目录摘要不代表当前已加载。",recovery=canSearch?"需要业务能力时，用 search_tools 的 query 填该工具名重新加载（可空格分隔多个名称）；无匹配则按能力搜索，不反复猜名称或用空参数试探。下一次请求按加载的完整 Schema 调用。":"本次请求没有工具发现入口，请依据已有结果答复或说明尚未完成，不再尝试工具调用。",facts=new[]{"工具只能使用当前请求中列出的名称。","向用户补充信息通过回复正文提问，提问不是工具。"}}
   :new{status="not_executed",tool=name,businessSaved=false,reason="同一响应中存在目录外的工具名，本次响应的全部工具调用都未执行。"};
  return JsonSerializer.Serialize(feedback);
 }
 static List<object> ProviderInput(IEnumerable<ChatMessage> messages,ChatOptions? options)
 {
  var input=AgentMessages.ToProvider(messages);
  if(!string.IsNullOrWhiteSpace(options?.Instructions))input.Insert(0,new{role="system",content=options.Instructions});
  return input;
 }
 static IReadOnlyList<AgentTool> Definitions(ChatOptions? options)=>options?.Tools?.OfType<AIFunctionDeclaration>().Select(t=>new AgentTool(t.Name,t.Description,t.JsonSchema)).ToArray()??[];
 static IDictionary<string,object?> ParseArguments(string text)
 {
  using var json=JsonDocument.Parse(text,new(){MaxDepth=16});
  static void Unique(JsonElement value){if(value.ValueKind==JsonValueKind.Object){var names=new HashSet<string>(StringComparer.Ordinal);foreach(var property in value.EnumerateObject()){if(!names.Add(property.Name))throw new JsonException("Duplicate tool argument: "+property.Name);Unique(property.Value);}}else if(value.ValueKind==JsonValueKind.Array)foreach(var item in value.EnumerateArray())Unique(item);}
  Unique(json.RootElement);return json.RootElement.EnumerateObject().ToDictionary(p=>p.Name,p=>(object?)p.Value.Clone(),StringComparer.Ordinal);
 }
 static ChatResponse Response(AgentModelReply reply)
 {
  if(reply.NeedsContinuation)throw new RuleViolation("这次处理还没有完成，请继续。","provider_continuation");
  if(reply.Observation?.FinishReason=="length"){var error=new RuleViolation("模型输出未完整结束，本次工具未执行。","incomplete_tool_output");error.Data[nameof(ModelObservation)]=reply.Observation;throw error;}
  var content=new List<AIContent>();if(reply.Text.Length>0)content.Add(new TextContent(reply.Text));
  foreach(var call in reply.Calls.Count>0?reply.Calls:reply.Call is {} one?[one]:Array.Empty<AgentCall>()){var parsed=FunctionCallContent.CreateFromParsedArguments(call.Arguments,call.Id,call.Name,ParseArguments);content.Add(parsed);}
  var message=new ChatMessage(ChatRole.Assistant,content){MessageId=Guid.NewGuid().ToString("N")};
  if(reply.ProviderMessage is {} native)message.AdditionalProperties=new(){["monoflow.provider"]=JsonSerializer.SerializeToElement(native)};
  AdditionalPropertiesDictionary? properties=null;
  if(reply.Observation is {} observation)properties=new AdditionalPropertiesDictionary(){["monoflow.observation"]=observation};
  if(reply.Absorbed.Count>0)(properties??=new AdditionalPropertiesDictionary())[AbsorbedKey]=reply.Absorbed;
  return new(message){ResponseId=reply.Observation?.ResponseId,ModelId=reply.Observation?.ProviderModel,FinishReason=content.Any(c=>c is FunctionCallContent)?ChatFinishReason.ToolCalls:ChatFinishReason.Stop,Usage=reply.Observation is {} used?new(){InputTokenCount=used.PromptTokens,OutputTokenCount=used.CompletionTokens}:null,AdditionalProperties=properties};
 }
}

public static class AgentMessages
{
 public static List<object> ToProvider(IEnumerable<ChatMessage> messages)
 {
  var result=new List<object>();
  foreach(var message in messages){
   if(message.AdditionalProperties?.TryGetValue("monoflow.provider",out var native)==true){var parsed=native is JsonElement json?json.Deserialize<AgentProviderMessage>():native as AgentProviderMessage;if(parsed is not null){result.Add(parsed);continue;}}
   var functions=message.Contents.OfType<FunctionCallContent>().Select(c=>new{id=c.CallId,type="function",function=new{name=c.Name,arguments=JsonSerializer.Serialize(c.Arguments)}}).ToArray();
   foreach(var output in message.Contents.OfType<FunctionResultContent>())result.Add(new{role="tool",tool_call_id=output.CallId,content=output.Result is string text?text:output.Result is JsonElement {ValueKind:JsonValueKind.String} element?element.GetString():JsonSerializer.Serialize(output.Result)});
   if(message.Contents.Any(c=>c is FunctionResultContent)&&functions.Length==0&&message.Text.Length==0)continue;
   if(message.Contents.Any(c=>c is ToolApprovalRequestContent or ToolApprovalResponseContent))continue;
   object? content=message.Text.Length>0?message.Text:null;
   var images=message.Contents.OfType<DataContent>().Where(c=>c.MediaType.StartsWith("image/",StringComparison.Ordinal)).ToArray();
   if(images.Length>0)content=new object[]{new{type="text",text=message.Text}}.Concat(images.Select(i=>(object)new{type="image_url",image_url=new{url=i.Uri??"data:"+i.MediaType+";base64,"+Convert.ToBase64String(i.Data.ToArray())}})).ToArray();
   result.Add(functions.Length>0?(object)new{role=message.Role.Value,content,tool_calls=functions}:new{role=message.Role.Value,content=content??""});
  }
  return result;
 }
 public static ChatMessage FromLegacy(object value)
 {
  var item=JsonSerializer.SerializeToElement(value);var role=new ChatRole(item.GetProperty("role").GetString()!);
  if(role==ChatRole.Tool)return new(role,[new FunctionResultContent(item.GetProperty("tool_call_id").GetString()!,item.GetProperty("content").GetString())]);
  var parts=new List<AIContent>();
  if(item.TryGetProperty("content",out var content)){
   if(content.ValueKind==JsonValueKind.String)parts.Add(new TextContent(content.GetString()));
   else if(content.ValueKind==JsonValueKind.Array)foreach(var part in content.EnumerateArray()){
    if(part.GetProperty("type").GetString()=="text")parts.Add(new TextContent(part.GetProperty("text").GetString()));
    else if(part.GetProperty("type").GetString()=="image_url")parts.Add(new DataContent(part.GetProperty("image_url").GetProperty("url").GetString()!));
   }
  }
  if(item.TryGetProperty("tool_calls",out var calls))foreach(var call in calls.EnumerateArray()){
   var fn=call.GetProperty("function");parts.Add(new FunctionCallContent(call.GetProperty("id").GetString()!,fn.GetProperty("name").GetString()!,JsonSerializer.Deserialize<Dictionary<string,object?>>(fn.GetProperty("arguments").GetString()!)));
  }
  return new(role,parts);
 }

}

public sealed class AgentBusinessFunction(AgentTool definition,Func<AIFunctionArguments,CancellationToken,ValueTask<object?>> invoke):AIFunction
{
 // 同一份策略既供 MonoFlow 自己判断，也镜像到 MAF 的扩展袋；不把受众/权限放进模型可见的工具元数据。
 readonly IReadOnlyDictionary<string,object?> properties=new Dictionary<string,object?>(StringComparer.Ordinal)
 {
  [AgentToolMetadata.Effect]=definition.Effect.ToString(),
  [AgentToolMetadata.SupportsRevision]=definition.SupportsRevision,
  [AgentToolMetadata.Batchable]=definition.Batchable
 };
 public override string Name=>definition.Name;
 public override string Description=>definition.Description;
 public override JsonElement JsonSchema=>definition.Schema;
 public override IReadOnlyDictionary<string,object?> AdditionalProperties=>properties;
 protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,CancellationToken cancellationToken)=>invoke(arguments,cancellationToken);
}
