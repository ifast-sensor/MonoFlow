using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

public sealed partial class AgentModel
{
 static Dictionary<string,object?> NativeRequest(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,bool web,bool stream)
  =>NativeRequestCore(c,messages,tools,web,stream,false);
 static Dictionary<string,object?> NativeRequestCore(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,bool web,bool stream,bool webRead)
 {
  var definitions=new List<object>();
  foreach(var tool in tools)
   definitions.Add(c.ApiFormat==ModelApi.Responses?(object)new{type="function",name=tool.Name,description=tool.Description,parameters=tool.Schema,strict=false}:new{name=tool.Name,description=tool.Description,input_schema=tool.Schema});
  var detached=AgentWebTools.Enabled(c)&&!webRead;
  if(web)definitions.AddRange(ModelApi.WebTools(c.ApiFormat,c.WebToolsJson).EnumerateArray().Where(t=>!detached||t.GetProperty("type").GetString()!="web_extractor").Select(t=>(object)t.Clone()));
  var body=new Dictionary<string,object?>{["model"]=c.Model,["stream"]=stream};
  foreach(var parameter in ModelReasoning.Parameters(c))body[parameter.Key]=parameter.Value;
  if(c.ApiFormat==ModelApi.Responses)
  {
   body["input"]=ResponsesInput(c,messages);body["store"]=false;body["include"]=new[]{"reasoning.encrypted_content","web_search_call.action.sources"};
   if(definitions.Count>0){body["tools"]=definitions;body["tool_choice"]="auto";body["parallel_tool_calls"]=true;}
  }
  else
  {
   var (system,input)=MessagesInput(c,messages);body["messages"]=input;
   if(system.Count>0)body["system"]=system;
   // Messages requires an output bound. This is independent of the application's round/deadline budget.
   body["max_tokens"]=Math.Clamp(c.ContextWindow/4,1024,8192);
   if(definitions.Count>0){body["tools"]=definitions;body["tool_choice"]=new{type="auto",disable_parallel_tool_use=false};}
  }
  return body;
 }
 static List<object> ResponsesInput(ModelConnection c,IReadOnlyList<object> messages)
 {
  var input=new List<object>();
  foreach(var message in messages)
  {
   if(message is AgentProviderMessage native)
   {
    if(native.ApiFormat!=c.ApiFormat)throw new RuleViolation("模型续行协议不匹配。");
    input.AddRange(native.Output.EnumerateArray().Select(x=>(object)x.Clone()));continue;
   }
   var item=JsonSerializer.SerializeToElement(message);var role=String(item,"role");
   if(role=="tool"){input.Add(new{type="function_call_output",call_id=String(item,"tool_call_id"),output=String(item,"content")});continue;}
   if(item.TryGetProperty("content",out var content)&&content.ValueKind!=JsonValueKind.Null)
   {
    if(content.ValueKind==JsonValueKind.String)input.Add(new{role,content=content.GetString()});
    else
    {
     var parts=new List<object>();foreach(var part in content.EnumerateArray())
     {
      if(String(part,"type")=="text")parts.Add(new{type=role=="assistant"?"output_text":"input_text",text=String(part,"text")});
      else if(String(part,"type")=="image_url")parts.Add(new{type="input_image",image_url=String(part.GetProperty("image_url"),"url")});
      else throw new RuleViolation("当前接口不支持此消息内容。");
     }
     input.Add(new{role,content=parts});
    }
   }
   if(item.TryGetProperty("tool_calls",out var calls))foreach(var call in calls.EnumerateArray()){var function=call.GetProperty("function");input.Add(new{type="function_call",call_id=String(call,"id"),name=String(function,"name"),arguments=String(function,"arguments")});}
  }
  return input;
 }
 static (List<object> System,List<object> Messages) MessagesInput(ModelConnection c,IReadOnlyList<object> messages)
 {
  var system=new List<object>();var input=new List<object>();string lastRole="";List<object>? lastParts=null;
  void Add(string role,IEnumerable<object> parts){if(lastRole==role&&lastParts is not null)lastParts.AddRange(parts);else{lastParts=parts.ToList();input.Add(new{role,content=lastParts});lastRole=role;}}
  foreach(var message in messages)
  {
   if(message is AgentProviderMessage native)
   {
    if(native.ApiFormat!=c.ApiFormat)throw new RuleViolation("模型续行协议不匹配。");
    Add("assistant",native.Output.EnumerateArray().Select(x=>(object)x.Clone()));continue;
   }
   var item=JsonSerializer.SerializeToElement(message);var role=String(item,"role");
   if(role is "system" or "developer"){system.Add(new{type="text",text=String(item,"content")});continue;}
   if(role=="tool"){Add("user",[new{type="tool_result",tool_use_id=String(item,"tool_call_id"),content=String(item,"content")}]);continue;}
   var parts=new List<object>();
   if(item.TryGetProperty("content",out var content)&&content.ValueKind!=JsonValueKind.Null)
   {
    if(content.ValueKind==JsonValueKind.String){if(content.GetString() is {Length:>0} text)parts.Add(new{type="text",text});}
    else foreach(var part in content.EnumerateArray())
    {
     if(String(part,"type")=="text")parts.Add(new{type="text",text=String(part,"text")});
     else if(String(part,"type")=="image_url")
     {
      var url=String(part.GetProperty("image_url"),"url");var comma=url.IndexOf(',');
      if(url.StartsWith("data:image/",StringComparison.Ordinal)&&comma>0&&url[..comma].EndsWith(";base64",StringComparison.Ordinal))parts.Add(new{type="image",source=new{type="base64",media_type=url[5..url.IndexOf(';')],data=url[(comma+1)..]}});
      else parts.Add(new{type="image",source=new{type="url",url}});
     }
     else throw new RuleViolation("当前接口不支持此消息内容。");
    }
   }
   if(item.TryGetProperty("tool_calls",out var calls))foreach(var call in calls.EnumerateArray()){var function=call.GetProperty("function");using var args=JsonDocument.Parse(String(function,"arguments"));parts.Add(new{type="tool_use",id=String(call,"id"),name=String(function,"name"),input=args.RootElement.Clone()});}
   if(parts.Count>0)Add(role,parts);
  }
  return(system,input);
 }

 sealed class NativeReplyState(string api,IReadOnlyList<AgentTool> authorized)
 {
  JsonElement response;JsonObject? message;readonly SortedDictionary<int,JsonObject> blocks=[];readonly Dictionary<int,StringBuilder> arguments=[];
  readonly List<AgentNativeEvent> pending=[];readonly Dictionary<string,AgentNativeEvent> events=[];
  public string ProviderModel="",ResponseId="",FinishReason="";public long? PromptTokens,CompletionTokens,CachedTokens,CacheWriteTokens,ReasoningTokens;public int BusinessCallCount;public bool Terminal;public ModelToolError? ToolError;
  public HashSet<string> Fields{get;}=[];
  public IReadOnlyList<AgentNativeEvent> DrainEvents(){var output=pending.ToArray();pending.Clear();return output;}
  readonly Dictionary<string,StringBuilder> thoughts=[];readonly Dictionary<string,string> thoughtChannels=[];
  void Thinking(string id,string text,bool snapshot=false,string channel="")
  {
   if(text.Length==0)return;
   if(channel.Length>0){if(thoughtChannels.TryGetValue(id,out var selected)&&selected!=channel)return;thoughtChannels[id]=channel;}
   if(!thoughts.TryGetValue(id,out var buffer))thoughts[id]=buffer=new();else if(snapshot)return;
   if(buffer.Length>=32000)return;buffer.Append(text.AsSpan(0,Math.Min(text.Length,32000-buffer.Length)));
   Event(new(id,"model_reasoning","running",[]){Text=buffer.ToString()});
  }
  readonly HashSet<string> activity=[];
  void Activity(string stage){if(activity.Add(stage))pending.Add(new(ResponseId.Length>0?ResponseId:"response","model_activity",stage,[]));}
  void Event(AgentNativeEvent item){var key=item.Id+"/"+item.Tool;if(events.TryGetValue(key,out var old)&&old==item)return;events[key]=item;pending.Add(item);}
  static string Status(JsonElement item)=>String(item,"status") is "failed"?"failed":String(item,"status") is "completed"?"completed":"running";
  void OutputItem(JsonElement item,bool done)
  {
   var type=String(item,"type");Fields.Add(type);var id=String(item,"id");if(id.Length==0)return;
   if(type=="reasoning"&&done){foreach(var name in new[]{"summary","content"})if(item.TryGetProperty(name,out var reasonParts)&&reasonParts.ValueKind==JsonValueKind.Array){var text=string.Join("\n",reasonParts.EnumerateArray().Select(p=>String(p,"text")));if(text.Length>0){Thinking(id,text,true);break;}}}
   if(type is "web_search_call" or "web_extractor_call")
   {
    var tool="web_search";var sourceKind="searched";
    if(type=="web_extractor_call"){tool="web_read";sourceKind="extracted";}
    else if(item.TryGetProperty("action",out var action)&&String(action,"type") is "open_page" or "find_in_page"){tool="web_read";sourceKind="opened";}
    var sources=Sources(item,sourceKind).ToList();
    if(item.TryGetProperty("urls",out var urls)&&urls.ValueKind==JsonValueKind.Array)foreach(var url in urls.EnumerateArray())if(url.ValueKind==JsonValueKind.String&&WebSource(url.GetString()??"","",sourceKind,urls.GetArrayLength()==1?String(item,"output"):"") is { } source)sources.Add(source);
    var status=done?Status(item):"running";
    Event(new(id,tool,status,status=="failed"?[]:sources.DistinctBy(s=>s.Url).ToArray(),done?item.GetRawText():""));
   }
   if(type=="message"&&done&&item.TryGetProperty("content",out var parts))foreach(var part in parts.EnumerateArray())
   {
    if(part.TryGetProperty("annotations",out var annotations)&&Sources(annotations,"cited") is {Count:>0} sources)Event(new(id+"/citations","web_citation","completed",sources));
   }
  }
  void MessageBlock(JsonElement block,bool done)
  {
   var type=String(block,"type");Fields.Add(type);
   if(type=="server_tool_use")
   {
    var name=String(block,"name");if(name is "web_search" or "web_fetch")Event(new(String(block,"id"),name=="web_fetch"?"web_read":"web_search","running",[]));
   }
   if(done&&type is "web_search_tool_result" or "web_fetch_tool_result")
   {
    var failed=block.TryGetProperty("content",out var content)&&content.ValueKind==JsonValueKind.Object&&String(content,"type").EndsWith("_error",StringComparison.Ordinal);
    Event(new(String(block,"tool_use_id"),type=="web_fetch_tool_result"?"web_read":"web_search",failed?"failed":"completed",failed?[]:Sources(block,type=="web_fetch_tool_result"?"extracted":"searched"),block.GetRawText()));
   }
   if(done&&type=="text"&&block.TryGetProperty("citations",out var citations)&&Sources(citations,"cited") is {Count:>0} sources)Event(new("citation/"+events.Count,"web_citation","completed",sources));
  }
  void Usage(JsonElement usage)
  {
   if(api==ModelApi.Responses){PromptTokens=Number(usage,"input_tokens");CompletionTokens=Number(usage,"output_tokens");
    if((usage.TryGetProperty("input_tokens_details",out var input)||usage.TryGetProperty("prompt_tokens_details",out input))&&input.ValueKind==JsonValueKind.Object){CachedTokens=Number(input,"cached_tokens");CacheWriteTokens=Number(input,"cache_creation_input_tokens")??Number(input,"cache_write_tokens")??Number(usage,"cache_write_tokens");}
    if(usage.TryGetProperty("output_tokens_details",out var output)&&output.ValueKind==JsonValueKind.Object)ReasoningTokens=Number(output,"reasoning_tokens");
   }
   else{CachedTokens=Number(usage,"cache_read_input_tokens")??CachedTokens;CacheWriteTokens=Number(usage,"cache_creation_input_tokens")??CacheWriteTokens;if(Number(usage,"input_tokens") is long input)PromptTokens=input+(Number(usage,"cache_read_input_tokens")??0)+(Number(usage,"cache_creation_input_tokens")??0);if(Number(usage,"output_tokens") is long output)CompletionTokens=output;}
  }
  public void ReadResponse(JsonElement root)
  {
   response=root.Clone();Metadata(root);
   if(String(root,"status")=="failed"||root.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.Object)throw ProviderFailure(root);
   FinishReason=String(root,api==ModelApi.Responses?"status":"stop_reason");Terminal=true;
   if(api==ModelApi.Responses){if(root.TryGetProperty("output",out var output))foreach(var item in output.EnumerateArray())OutputItem(item,true);}
   else if(root.TryGetProperty("content",out var content)){var index=0;foreach(var item in content.EnumerateArray()){MessageBlock(item,true);if(String(item,"type")=="thinking")Thinking("thinking/"+index,String(item,"thinking"),true);index++;}}
  }
  public string ReadEvent(JsonElement root)
  {
   var type=String(root,"type");
   if(type is "error" or "response.failed"){if(root.TryGetProperty("response",out var failed))Metadata(failed);FinishReason="failed";throw ProviderFailure(root);}
   if(type=="response.incomplete"){if(root.TryGetProperty("response",out var incomplete))Metadata(incomplete);throw new RuleViolation("模型输出未完整结束，请重新发送。","protocol");}
   if(api==ModelApi.Responses)
   {
    if(type is "response.created" or "response.in_progress"){Metadata(root.GetProperty("response"));Activity("responding");}
    if(type is "response.reasoning_text.delta" or "response.reasoning_summary_text.delta"){Activity("thinking");Thinking(String(root,"item_id"),String(root,"delta"),channel:type);}
    if(type=="response.function_call_arguments.delta")Activity("tool");
    if(type=="response.output_item.added"&&String(root.GetProperty("item"),"type")=="reasoning")Activity("thinking");
    if(type=="response.output_text.delta")return String(root,"delta");
    if(type is "response.output_item.added" or "response.output_item.done")OutputItem(root.GetProperty("item"),type.EndsWith(".done",StringComparison.Ordinal));
    if(type=="response.completed")ReadResponse(root.GetProperty("response"));
    return "";
   }
   if(type=="message_start")
   {
    message=JsonNode.Parse(root.GetProperty("message").GetRawText())!.AsObject();ProviderModel=Clean(String(root.GetProperty("message"),"model"),200);ResponseId=Clean(String(root.GetProperty("message"),"id"),200);
    if(root.GetProperty("message").TryGetProperty("usage",out var usage))Usage(usage);
    Activity("responding");
   }
   if(type=="content_block_start")
   {
    var index=root.GetProperty("index").GetInt32();var block=root.GetProperty("content_block");blocks[index]=JsonNode.Parse(block.GetRawText())!.AsObject();MessageBlock(block,false);
   }
   if(type=="content_block_delta")
   {
    var index=root.GetProperty("index").GetInt32();var block=blocks[index];var delta=root.GetProperty("delta");var deltaType=String(delta,"type");
    if(deltaType=="thinking_delta"){Activity("thinking");Thinking("thinking/"+index,String(delta,"thinking"));}if(deltaType=="input_json_delta")Activity("tool");
    if(deltaType=="text_delta"){var text=String(delta,"text");block["text"]=(block["text"]?.GetValue<string>()??"")+text;return text;}
    if(deltaType=="input_json_delta"){if(!arguments.TryGetValue(index,out var buffer))arguments[index]=buffer=new();buffer.Append(String(delta,"partial_json"));}
    if(deltaType=="thinking_delta")block["thinking"]=(block["thinking"]?.GetValue<string>()??"")+String(delta,"thinking");
    if(deltaType=="signature_delta")block["signature"]=(block["signature"]?.GetValue<string>()??"")+String(delta,"signature");
    if(deltaType=="citations_delta"){var citations=block["citations"] as JsonArray??new();if(block["citations"] is null)block["citations"]=citations;citations.Add(JsonNode.Parse(delta.GetProperty("citation").GetRawText()));}
   }
   if(type=="content_block_stop")
   {
    var index=root.GetProperty("index").GetInt32();if(arguments.TryGetValue(index,out var buffer))blocks[index]["input"]=JsonNode.Parse(buffer.ToString());
    MessageBlock(JsonSerializer.SerializeToElement(blocks[index]),true);
   }
   if(type=="message_delta")
   {
    FinishReason=String(root.GetProperty("delta"),"stop_reason");if(root.TryGetProperty("usage",out var usage))Usage(usage);
   }
   if(type=="message_stop")
   {
    if(message is null)throw new RuleViolation("模型响应格式无效。","protocol");
    message["content"]=new JsonArray(blocks.Values.Select(b=>(JsonNode?)b.DeepClone()).ToArray());message["stop_reason"]=FinishReason;
    response=JsonSerializer.SerializeToElement(message);Terminal=true;
   }
   return "";
  }
  void Metadata(JsonElement root)
  {
   var model=Clean(String(root,"model"),200);var id=Clean(String(root,"id"),200);if(model.Length>0)ProviderModel=model;if(id.Length>0)ResponseId=id;
   if(root.TryGetProperty("usage",out var usage)&&usage.ValueKind==JsonValueKind.Object)Usage(usage);
  }
  RuleViolation ProviderFailure(JsonElement root)
  {
   if(root.TryGetProperty("response",out var value))root=value;
   if(root.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.Object)root=error;
   var code=String(root,"code");if(code.Length==0)code=String(root,"type");
   FinishReason="failed";
   if(code is "InvalidParameter" or "invalid_request_error" or "invalid_request" or "rate_limit_error" or "rate_limit_exceeded" or "Throttling" or "authentication_error" or "invalid_api_key" or "InvalidApiKey" or "permission_error")Fields.Add("provider_error:"+code);
   // Only classify known errors; upstream messages may echo keys or private input.
   if(code is "InvalidParameter" or "invalid_request_error" or "invalid_request")return new("模型服务不接受当前接口或工具配置，请检查模型设置。","parameters");
   if(code is "rate_limit_error" or "rate_limit_exceeded" or "Throttling")return new("模型服务限流，请稍后重试。","rate_limit");
   if(code is "authentication_error" or "invalid_api_key" or "InvalidApiKey" or "permission_error")return new("模型凭据无效或无权调用，请联系管理员。","credentials");
   return new("模型服务处理失败，请稍后重试。","provider");
  }
  public AgentModelReply Finish()
  {
   if(!Terminal||FinishReason is not ("completed" or "end_turn" or "tool_use" or "pause_turn"))throw new RuleViolation("模型输出未完整结束，请重新发送。","protocol");
   var text=new StringBuilder();var calls=new List<AgentCall>();
   var output=response.GetProperty(api==ModelApi.Responses?"output":"content");
   foreach(var item in output.EnumerateArray())
   {
    var type=String(item,"type");
    if(type=="message")foreach(var part in item.GetProperty("content").EnumerateArray())if(String(part,"type")=="output_text")text.Append(CitationText(part));
    if(type=="text")text.Append(CitationText(item));
    if(type is "function_call" or "tool_use")
    {
     if(type=="function_call"&&String(item,"status") is not ("" or "completed"))throw new RuleViolation("模型输出未完整结束，请重新发送。","protocol");
     calls.Add(new(String(item,type=="function_call"?"call_id":"id"),String(item,"name"),type=="function_call"?String(item,"arguments"):item.GetProperty("input").GetRawText()));
    }
   }
   BusinessCallCount=calls.Count;
   ToolError=ValidateToolCalls(calls,authorized);
   // A call after the framework withdrew every tool is the round cap, not a malformed response:
   // it is never executed, tool rights are not restored, and the reason stays readable to the caller.
   if(authorized.Count==0&&calls.Count>0)throw new RuleViolation("这轮到了处理上限，任务还没完；此前的执行结果和诊断都保留着。","tools_withdrawn");
   // A name outside the catalog is recorded the same way, but it is the model's own slip and it is
   // correctable: the reply is returned so the caller can answer that call with a receipt. Nothing is
   // executed here, and no invented name can reach a business tool. Every other defect is unresolvable.
   if(ToolError is {} defect&&defect.Code!="unknown_tool")throw new RuleViolation("模型工具响应无效。","invalid_tool_response");
   if(FinishReason=="tool_use"&&calls.Count==0)throw new RuleViolation("模型未提供有效工具参数。");
   if(FinishReason=="pause_turn"&&calls.Count>0)throw new RuleViolation("模型续行状态无效。");
   return new(text.ToString(),calls.FirstOrDefault()){Calls=calls,ProviderMessage=new(api,output.Clone()),NeedsContinuation=FinishReason=="pause_turn",NativeEvents=events.Values.ToArray()};
  }
 }
}
