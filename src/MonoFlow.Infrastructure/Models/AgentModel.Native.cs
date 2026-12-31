using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

public sealed partial class AgentModel
{
 async Task<AgentModelReply> CompleteNativeAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task>? textDelta,Func<AgentNativeEvent,Task>? nativeEvent,bool allowWeb,CancellationToken token,bool summary=false,bool webRead=false,bool restrictToWebRead=false)
 {
  var watch=Stopwatch.StartNew();var correlation=Guid.NewGuid();long inputBytes=0;long? firstOutputMs=null;var state=new NativeReplyState(connection.ApiFormat,tools);
  ModelObservation Observation()=>new(correlation,state.ProviderModel,state.ResponseId,inputBytes,watch.ElapsedMilliseconds,state.PromptTokens,state.CompletionTokens){Phase=webRead?"web_read":"response",CachedTokens=state.CachedTokens,CacheWriteTokens=state.CacheWriteTokens,ReasoningTokens=state.ReasoningTokens,FirstOutputMs=firstOutputMs,FinishReason=state.FinishReason,ToolCallCount=state.BusinessCallCount,ToolError=state.ToolError,ResponseFields=string.Join(",",state.Fields.Order(StringComparer.Ordinal))};
  try
  {
   ModelApi.Validate(connection.ApiFormat,connection.WebEnabled,connection.WebToolsJson);
   if(tokens.Count(connection,messages,tools)>=AgentContextPolicy.InputCapacity(connection))throw new RuleViolation("对话超出模型上下文容量，请新建对话或缩小需求。");
   var body=webRead?NativeRequestCore(connection,messages,tools,allowWeb&&connection.WebEnabled,textDelta is not null,true):NativeRequest(connection,messages,tools,allowWeb&&connection.WebEnabled,textDelta is not null);
   if(restrictToWebRead)body["tool_choice"]=new{type="allowed_tools",mode="auto",tools=new[]{new{type="web_extractor"}}};
   // The detached extractor requires thinking even when the main conversation disables it.
   if(restrictToWebRead&&connection.ReasoningEffort=="none")body.Remove("reasoning");
   if(summary&&connection.ApiFormat==ModelApi.Responses&&SupportsFastSummary(connection))body["reasoning"]=new{effort="none"};
   if(summary)body[connection.ApiFormat==ModelApi.Responses?"max_output_tokens":"max_tokens"]=AgentContextPolicy.SummaryOutputTokens;
   var json=JsonSerializer.Serialize(body,TransportJson);inputBytes=Encoding.UTF8.GetByteCount(json);
   var baseUrl=ModelEndpointGuard.NormalizedUrl(connection.BaseUrl);
   if(connection.ApiFormat==ModelApi.Messages&&new Uri(baseUrl).AbsolutePath.EndsWith("/anthropic",StringComparison.Ordinal))baseUrl+="/v1";
   using var request=new HttpRequestMessage(HttpMethod.Post,baseUrl+(connection.ApiFormat==ModelApi.Responses?"/responses":"/messages")){Content=new StringContent(json,Encoding.UTF8,"application/json")};
   var key=secrets.Unprotect(connection.CompanyId,connection.Ciphertext);
   if(connection.ApiFormat==ModelApi.Messages){request.Headers.TryAddWithoutValidation("x-api-key",key);request.Headers.TryAddWithoutValidation("anthropic-version","2023-06-01");}
   else request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
   request.Headers.TryAddWithoutValidation("X-Request-ID",correlation.ToString("N"));
   using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
   if(response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)throw new RuleViolation("模型请求超时。","request_timeout");
   if(!response.IsSuccessStatusCode)throw new RuleViolation(response.StatusCode switch{HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden=>"模型凭据无效或无权调用，请联系管理员。",HttpStatusCode.TooManyRequests=>"模型服务限流，请稍后重试。",HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity=>"模型服务不接受当前接口或工具配置，请检查模型设置。",_=>"模型服务暂时不可用，请稍后重试。"},response.StatusCode switch{HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden=>"credentials",HttpStatusCode.TooManyRequests=>"rate_limit",HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity=>"parameters",_=>"provider"});
   if(response.Content.Headers.ContentLength>MaximumResponseBytes)throw new RuleViolation("模型响应超过大小限制。");
   var published=new Dictionary<string,string>();
   async Task Emit(AgentNativeEvent item){var key=item.Id+"/"+item.Tool+"/"+item.Status;var value=item.Text+JsonSerializer.Serialize(item.Sources.Select(s=>new{s.Url,s.Title,s.Kind,s.Description}));if(published.GetValueOrDefault(key)==value)return;published[key]=value;if(nativeEvent is not null)await nativeEvent(item);}
   await using var stream=await response.Content.ReadAsStreamAsync(token);
   if(textDelta is not null&&response.Content.Headers.ContentType?.MediaType=="text/event-stream")
   {
    using var reader=new StreamReader(stream,Encoding.UTF8);var size=0;var data=new StringBuilder();var pending=new StringBuilder();var lastPublish=Stopwatch.StartNew();
    async Task Consume()
    {
     if(data.Length==0)return;var payload=data.ToString();data.Clear();if(payload=="[DONE]")return;
     using var document=JsonDocument.Parse(payload,new(){MaxDepth=48});var root=document.RootElement;
     var delta=state.ReadEvent(root);if(delta.Length>0||String(root,"type") is "response.function_call_arguments.delta" or "content_block_delta")firstOutputMs??=watch.ElapsedMilliseconds;if(delta.Length>0)pending.Append(delta);
     foreach(var item in state.DrainEvents())await Emit(item);
     if(pending.Length>0&&(lastPublish.ElapsedMilliseconds>=80||pending.Length>=256)){await textDelta(pending.ToString());pending.Clear();lastPublish.Restart();}
    }
    while(await reader.ReadLineAsync(token) is { } line)
    {
     size+=Encoding.UTF8.GetByteCount(line)+1;if(size>MaximumResponseBytes)throw new RuleViolation("模型响应超过大小限制。");
     if(line.Length==0){await Consume();if(state.Terminal)break;continue;}
     if(line.StartsWith("data:",StringComparison.Ordinal)){if(data.Length>0)data.Append('\n');data.Append(line[5..].TrimStart(' '));}
    }
    await Consume();if(pending.Length>0)await textDelta(pending.ToString());
   }
   else
   {
    using var data=new MemoryStream();var buffer=new byte[8192];int count;
    while((count=await stream.ReadAsync(buffer,token))>0){if(data.Length+count>MaximumResponseBytes)throw new RuleViolation("模型响应超过大小限制。");data.Write(buffer,0,count);}
    using var document=JsonDocument.Parse(data.ToArray(),new(){MaxDepth=48});state.ReadResponse(document.RootElement);firstOutputMs??=watch.ElapsedMilliseconds;
   }
   var reply=state.Finish();
   foreach(var item in reply.NativeEvents)await Emit(item);
   if(textDelta is not null&&response.Content.Headers.ContentType?.MediaType!="text/event-stream"&&reply.Text.Length>0)await textDelta(reply.Text);
   // Server-side search/read usage includes provider-internal input absent from our request.
   // Keep that usage for observations, but never calibrate ordinary prompts from it.
   if(!webRead&&!reply.NativeEvents.Any(e=>e.Tool is "web_search" or "web_read")&&state.PromptTokens is long measured)tokens.Observe(connection,messages,tools,measured);
   return reply with{Observation=Observation()};
  }
  catch(OperationCanceledException ex){ex.Data[nameof(ModelObservation)]=Observation();throw;}
  catch(CryptographicException){throw new RuleViolation("无法读取模型密钥，请联系管理员。");}
  catch(RuleViolation ex){ex.Data[nameof(ModelObservation)]=Observation() with{Status="failed"};throw;}
  catch(Exception ex)when(ex is HttpRequestException or IOException){var failure=TransportTimeout(ex)?new RuleViolation("模型请求超时。","request_timeout"):new RuleViolation("模型连接中断，请稍后重试。","network");failure.Data[nameof(ModelObservation)]=Observation();throw failure;}
  catch(Exception ex)when(ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or IndexOutOfRangeException){var failure=new RuleViolation("模型响应格式无效，本轮未执行业务写入。","protocol");failure.Data[nameof(ModelObservation)]=Observation();throw failure;}
 }

 static string String(JsonElement root,string key)=>root.ValueKind==JsonValueKind.Object&&root.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
 static long? Number(JsonElement root,string key)=>root.ValueKind==JsonValueKind.Object&&root.TryGetProperty(key,out var value)&&value.TryGetInt64(out var n)&&n>=0?n:null;
 static string Clean(string text,int maximum)=>new(text.Where(c=>!char.IsControl(c)).Take(maximum).ToArray());
 static AgentWebReference? WebSource(string url,string title,string kind,string description="")
 {
  if(url.Length>2000||url.Any(char.IsControl)||!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme is not ("http" or "https")||uri.UserInfo.Length>0)return null;
  return new(uri.AbsoluteUri,Clean(title,300),kind,DateTime.UtcNow){Description=Excerpt(description)};
 }
 static IReadOnlyList<AgentWebReference> Sources(JsonElement root,string kind)
 {
  var result=new List<AgentWebReference>();
  void Visit(JsonElement item)
  {
   if(item.ValueKind==JsonValueKind.Object){var source=WebSource(String(item,"url"),String(item,"title"),kind,SourceDescription(item));if(source is not null)result.Add(source);foreach(var p in item.EnumerateObject())if(p.Name is not("encrypted_content" or "signature"))Visit(p.Value);}
   else if(item.ValueKind==JsonValueKind.Array)foreach(var item2 in item.EnumerateArray())Visit(item2);
  }
  Visit(root);return result.GroupBy(s=>s.Url).Select(g=>g.OrderByDescending(s=>s.Description.Length).First()).ToArray();
 }
 static string Excerpt(string text)=>string.Join(" ",text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)).Trim() is var compact&&compact.Length>600?compact[..600]+"…":compact;
 static string SourceDescription(JsonElement item)
 {
  foreach(var name in new[]{"snippet","summary","description","cited_text","text","content"}){var value=String(item,name);if(value.Length>0)return value;}
  // Some fetch providers nest a plaintext document beneath content. Never project opaque payloads.
  if(item.TryGetProperty("content",out var content)&&content.ValueKind==JsonValueKind.Object){
   if(content.TryGetProperty("source",out var source)&&String(source,"type")=="text")return String(source,"data");
   return String(content,"text");
  }
  return "";
 }
 static string CitationText(JsonElement part)
 {
  var text=String(part,"text");
  if(part.TryGetProperty("annotations",out var annotations)&&annotations.ValueKind==JsonValueKind.Array)
  {
   foreach(var cite in annotations.EnumerateArray().Where(a=>String(a,"type")=="url_citation").OrderByDescending(a=>Number(a,"start_index")??-1))
   {
    var source=WebSource(String(cite,"url"),String(cite,"title"),"cited");var from=Number(cite,"start_index");var to=Number(cite,"end_index");
    if(source is not null&&from.HasValue&&to.HasValue&&from>=0&&to>from&&to<=text.Length){var label=source.Title.Length>0?source.Title:new Uri(source.Url).Host;text=text[..(int)from.Value]+"["+label.Replace("[","\\[").Replace("]","\\]")+"](<"+source.Url+">)"+text[(int)to.Value..];}
   }
  }
  if(part.TryGetProperty("citations",out var citations)&&citations.ValueKind==JsonValueKind.Array)
  {
   var links=Sources(citations,"cited").Select(s=>"["+(s.Title.Length>0?s.Title:new Uri(s.Url).Host).Replace("[","\\[").Replace("]","\\]")+"](<"+s.Url+">)");
   if(links.Any())text+=" "+string.Join(" ",links);
  }
  return text;
 }
}
