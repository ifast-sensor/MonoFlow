using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Auxiliary-call facade. Agent execution uses Create() and MAF directly.
public sealed partial class AgentModel(HttpClient http,IModelSecretProtector secrets,IAgentTokenCounter? tokenCounter=null):IAgentModel,IAgentChatClientFactory
{
 const int MaximumResponseBytes=16*1024*1024;
 readonly IAgentTokenCounter tokens=tokenCounter??new AgentTokenCounter();
 static readonly JsonSerializerOptions TransportJson=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
 public IChatClient Create(ModelConnection connection)=>new AgentChatClientFactory(http,secrets,this,tokens).Create(connection);
 public IChatClient CreateSummary(ModelConnection connection)=>new AgentChatClientFactory(http,secrets,this,tokens).CreateSummary(connection);
 public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>Complete(connection,messages,tools,null,token);
 public Task<AgentModelReply> CompleteStreamingAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> textDelta,CancellationToken token)=>Complete(connection,messages,tools,textDelta,token);
 public Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> textDelta,Func<AgentNativeEvent,Task> nativeEvent,CancellationToken token)=>Complete(connection,messages,tools,textDelta,token,nativeEvent:nativeEvent,allowWeb:true);
 public Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,bool granted,Func<string,Task> textDelta,Func<AgentNativeEvent,Task> nativeEvent,CancellationToken token)=>Complete(connection,messages,tools,textDelta,token,nativeEvent:nativeEvent,allowWeb:granted);
 public Task<AgentModelReply> ProbeNativeAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,bool web,CancellationToken token)=>CompleteNativeAsync(connection,messages,tools,null,null,web,token);
 public Task<AgentModelReply> SummarizeAsync(ModelConnection connection,IReadOnlyList<object> messages,CancellationToken token)=>Complete(connection,messages,[],null,token,summary:true);
 async Task<AgentModelReply> Complete(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task>? textDelta,CancellationToken token,bool summary=false,Func<AgentNativeEvent,Task>? nativeEvent=null,bool allowWeb=false)
 {
  if(connection.ApiFormat!=ModelApi.Chat)return await CompleteNativeAsync(connection,messages,tools,textDelta,nativeEvent,allowWeb,token,summary);
  var watch=Stopwatch.StartNew();long? first=null;
  try{
   using var client=new AgentChatClientFactory(http,secrets,this,tokens).Create(connection,summary);var options=new ChatOptions{Tools=tools.Select(t=>(AITool)new AgentBusinessFunction(t,(_,_)=>throw new InvalidOperationException("Declaration only"))).ToList(),AllowMultipleToolCalls=true,ToolMode=ChatToolMode.Auto};
   var input=messages.Select(AgentMessages.FromLegacy).ToArray();ChatResponse response;
   if(textDelta is null)response=await client.GetResponseAsync(input,options,token);
   else{
    ModelObservation? measured=null;var updates=new List<ChatResponseUpdate>();await foreach(var update in client.GetStreamingResponseAsync(input,options,token)){updates.Add(update);if(update.AdditionalProperties?.TryGetValue("monoflow.observation",out var observation)==true&&observation is ModelObservation actual)measured=actual;if(update.Text.Length>0){first??=watch.ElapsedMilliseconds;await textDelta(update.Text);}}
    response=updates.ToChatResponse();if(measured is not null)(response.AdditionalProperties??=new())["monoflow.observation"]=measured;
   }
   if(response.FinishReason==ChatFinishReason.Length){var error=new RuleViolation("模型输出未完整结束，请重新发送。","incomplete_tool_output");if(response.AdditionalProperties?.TryGetValue("monoflow.observation",out var metadata)==true)error.Data[nameof(ModelObservation)]=metadata;throw error;}
   var calls=response.Messages.SelectMany(m=>m.Contents).OfType<FunctionCallContent>().Select(c=>new AgentCall(c.CallId,c.Name,JsonSerializer.Serialize(c.Arguments))).ToArray();
   var observed=response.AdditionalProperties?.TryGetValue("monoflow.observation",out var raw)==true?raw as ModelObservation:null;
   observed??=new(Guid.NewGuid(),response.ModelId??"",response.ResponseId??"",0,watch.ElapsedMilliseconds,response.Usage?.InputTokenCount,response.Usage?.OutputTokenCount){FirstOutputMs=first??watch.ElapsedMilliseconds,FinishReason=response.FinishReason?.Value??"",ToolCallCount=calls.Length};
   if(ValidateToolCalls(calls,tools) is {} diagnostic){var error=new RuleViolation("模型工具响应无效。","invalid_tool_response");error.Data[nameof(ModelObservation)]=observed with{Status="failed",ToolError=diagnostic};throw error;}
   return new(response.Text,calls.FirstOrDefault()){Calls=calls,Observation=observed};
  }
  catch(CryptographicException){throw new RuleViolation("无法读取模型密钥，请联系管理员。");}
  catch(System.ClientModel.ClientResultException ex){throw new RuleViolation(ex.Status is 401 or 403?"模型凭据无效或无权调用，请联系管理员。":"模型服务暂时不可用，请稍后重试。",ex.Status is 408 or 504?"request_timeout":"provider");}
 }
 // Persist only bounded protocol metadata, never raw arguments, response bodies or reasoning.
 static ModelToolError? ValidateToolCalls(IReadOnlyList<AgentCall> calls,IReadOnlyList<AgentTool> authorized)
 {
  if(calls.Count>32)return new("too_many_calls","",0);
  for(var i=0;i<calls.Count;i++){
   var call=calls[i];var code=string.IsNullOrWhiteSpace(call.Id)?"missing_call_id":call.Id.Length>200?"call_id_too_long":string.IsNullOrWhiteSpace(call.Name)?"missing_tool_name":!authorized.Any(t=>t.Name==call.Name)?"unknown_tool":string.IsNullOrWhiteSpace(call.Arguments)?"missing_arguments":null;
   if(code is not null){var name=call.Name.Length<=128&&call.Name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.')?call.Name:"[invalid name]";return new(code,name,i+1);}
  }
  return null;
 }
 static bool TransportTimeout(Exception exception){for(Exception? current=exception;current is not null;current=current.InnerException)if(current is TimeoutException)return true;return false;}
 static bool SupportsFastSummary(ModelConnection connection)=>AgentWebTools.KnownHybrid(connection);
}
