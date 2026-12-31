using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class NativeModelTests
{
 static readonly AgentTool Business=new("lookup","Read-only business lookup",JsonSerializer.SerializeToElement(new{type="object",properties=new{query=new{type="string"}},required=new[]{"query"},additionalProperties=false}));
 static readonly IModelSecretProtector Secrets=new ModelSecretProtector(new EphemeralDataProtectionProvider());
 static ModelConnection Connection(string api,string definitions="",bool web=true,int window=128000)=>new(){ContextWindow=window,CompanyId=Guid.Empty,VersionId=Guid.NewGuid(),Model="fixture",BaseUrl="https://model.example/v1",Ciphertext=Secrets.Protect(Guid.Empty,"PRIVATE_KEY"),Tools=true,Images=true,ApiFormat=api,WebEnabled=web,WebToolsJson=definitions};
 static AgentModel Model(HttpMessageHandler handler)=>new(new HttpClient(handler),Secrets);
 static object Response(params object[] output)=>new{id="response-1",model="fixture",status="completed",output,usage=new{input_tokens=50,output_tokens=12}};
 static object Message(string finish,params object[] content)=>new{id="message-1",model="fixture",stop_reason=finish,content,usage=new{input_tokens=50,output_tokens=12}};
 static object Search(string id="search-1")=>new{type="web_search_call",id,status="completed",action=new{type="search",queries=new[]{"IANA"},sources=new[]{new{type="url",url="https://www.iana.org/help/example-domains",title="IANA"}}}};
 static object Text(string text)=>new{type="message",id="answer",role="assistant",status="completed",content=new[]{new{type="output_text",text,annotations=Array.Empty<object>()}}};
 static object Call(string id="call-1")=>new{type="function_call",id="function-1",call_id=id,name="lookup",arguments="{\"query\":\"test\"}",status="completed"};

 [Theory][InlineData("https://model.example/v1/responses","https://model.example/v1")][InlineData("https://api.deepseek.com/anthropic/v1/messages/","https://api.deepseek.com/anthropic/v1")]
 public void Normalizes_native_endpoints(string input,string expected)=>Assert.Equal(expected,ModelEndpointEdit.NormalizeUrl(input));
 [Fact]public void Web_definitions_are_configurable_but_cannot_be_local_functions_or_cross_protocol_tools()
 {
  var customized="[{\"type\":\"web_search\",\"filters\":{\"allowed_domains\":[\"iana.org\"]}}]";
  ModelApi.Validate(ModelApi.Responses,true,customized);Assert.Contains("iana.org",ModelApi.WebTools(ModelApi.Responses,customized).GetRawText());
  foreach(var input in new[]{"null","{}","[]","[{\"type\":\"function\",\"name\":\"write_order\"}]","[{\"type\":\"web_extractor\"}]","[{\"type\":\"web_search\"},{\"type\":\"web_search\"}]"})Assert.Throws<RuleViolation>(()=>ModelApi.Validate(ModelApi.Responses,true,input));
  Assert.Throws<RuleViolation>(()=>ModelApi.Validate(ModelApi.Chat,true,""));Assert.Throws<RuleViolation>(()=>ModelApi.Validate(ModelApi.Messages,true,"[{\"type\":\"web_search_20250305\",\"name\":\"wrong\"}]"));
  Assert.False(ModelApi.HasWebRead(ModelApi.Messages,""));Assert.True(ModelApi.HasWebRead(ModelApi.Messages,"[{\"type\":\"web_fetch_20250910\",\"name\":\"web_fetch\"}]"));
 }
 [Fact]public async Task Responses_mix_native_web_and_business_and_preserve_exact_continuation()
 {
  var output=Response(new{type="reasoning",id="reasoning-1",encrypted_content="PRIVATE_REASONING_SIGNATURE"},Search(),new{type="web_extractor_call",id="read-1",status="completed",urls=new[]{"https://example.com"},output="Extracted heading: Example Domain"},Call());
  var handler=new QueueHandler(output,Response(Text("Done")));var model=Model(handler);var c=Connection(ModelApi.Responses,ModelApi.BailianWebTools);var events=new List<AgentNativeEvent>();
  var reply=await model.CompleteWithEventsAsync(c,[new{role="user",content="Search and check business"}],[Business],_=>Task.CompletedTask,e=>{events.Add(e);return Task.CompletedTask;},default);
  Assert.Equal("lookup",reply.Call!.Name);Assert.Equal("completed",reply.Observation!.FinishReason);Assert.Contains(events,e=>e.Tool=="web_search"&&e.Sources.Any(s=>s.Title=="IANA"));Assert.Contains(events,e=>e.Tool=="web_read"&&e.Evidence.Contains("Example Domain"));
  Assert.Equal("/v1/responses",handler.Paths[0]);var sent=handler.Requests[0];Assert.False(sent.GetProperty("store").GetBoolean());Assert.Equal(3,sent.GetProperty("tools").GetArrayLength());Assert.Equal("auto",sent.GetProperty("tool_choice").GetString());Assert.False(sent.GetProperty("tools")[0].GetProperty("strict").GetBoolean());
  await model.CompleteAsync(c,[new{role="user",content="Search and check business"},reply.ProviderMessage!,new{role="tool",tool_call_id=reply.Call.Id,content="{\"status\":\"verified\"}"}],[],default);
  var continued=handler.Requests[1];Assert.False(continued.TryGetProperty("tools",out _));var items=continued.GetProperty("input");Assert.Contains(items.EnumerateArray(),i=>i.TryGetProperty("encrypted_content",out var sig)&&sig.GetString()=="PRIVATE_REASONING_SIGNATURE");var result=items[items.GetArrayLength()-1];Assert.Equal("function_call_output",result.GetProperty("type").GetString());Assert.Equal("call-1",result.GetProperty("call_id").GetString());Assert.Equal("{\"status\":\"verified\"}",result.GetProperty("output").GetString());
 }
 [Theory][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
 public async Task Auxiliary_requests_use_the_selected_protocol_and_images_without_enabling_web(string api)
 {
  var handler=new QueueHandler(api==ModelApi.Responses?Response(Text("red")):Message("end_turn",new{type="text",text="red"}));
  var c=Connection(api);await Model(handler).CompleteAsync(c,[new{role="user",content=new object[]{new{type="text",text="Read image"},new{type="image_url",image_url=new{url="data:image/png;base64,QUJD"}}}}],[],default);
  var sent=handler.Requests.Single();Assert.False(sent.TryGetProperty("tools",out _));
  if(api==ModelApi.Responses){Assert.Equal("input_image",sent.GetProperty("input")[0].GetProperty("content")[1].GetProperty("type").GetString());Assert.Equal("data:image/png;base64,QUJD",sent.GetProperty("input")[0].GetProperty("content")[1].GetProperty("image_url").GetString());}
  else{var source=sent.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("source");Assert.Equal("base64",source.GetProperty("type").GetString());Assert.Equal("image/png",source.GetProperty("media_type").GetString());Assert.Equal("QUJD",source.GetProperty("data").GetString());Assert.Equal("PRIVATE_KEY",handler.ApiKeys.Single());}
 }
 [Fact]public async Task Messages_pause_and_server_results_are_preserved_and_resume_with_business_result()
 {
  var native=new{type="server_tool_use",id="srv-1",name="web_search",input=new{query="IANA"}};
  var result=new{type="web_search_tool_result",tool_use_id="srv-1",content=new[]{new{type="web_search_result",url="https://www.iana.org/help/example-domains",title="IANA",encrypted_content="OPAQUE_SEARCH"}}};
  var business=new{type="tool_use",id="local-1",name="lookup",input=new{query="test"}};
  var handler=new QueueHandler(Message("pause_turn",new{type="thinking",thinking="PRIVATE_REASONING",signature="PRIVATE_SIGNATURE"},native,result),Message("tool_use",business),Message("end_turn",new{type="text",text="Verified"}));
  var model=Model(handler);var c=Connection(ModelApi.Messages);List<object> input=[new{role="system",content="Business permissions"},new{role="user",content="Search then lookup"}];
  var first=await model.CompleteWithEventsAsync(c,input,[Business],_=>Task.CompletedTask,_=>Task.CompletedTask,default);Assert.True(first.NeedsContinuation);Assert.Contains(first.NativeEvents,e=>e.Status=="completed"&&e.Tool=="web_search");Assert.DoesNotContain("PRIVATE_REASONING",first.Text);
  input.Add(first.ProviderMessage!);var second=await model.CompleteWithEventsAsync(c,input,[Business],_=>Task.CompletedTask,_=>Task.CompletedTask,default);Assert.Equal("local-1",second.Call!.Id);
  Assert.Contains("OPAQUE_SEARCH",handler.Requests[1].GetRawText());Assert.Contains("PRIVATE_SIGNATURE",handler.Requests[1].GetRawText());Assert.Equal("web_search_20250305",handler.Requests[0].GetProperty("tools")[1].GetProperty("type").GetString());
  input.Add(second.ProviderMessage!);input.Add(new{role="tool",tool_call_id=second.Call.Id,content="verified"});await model.CompleteAsync(c,input,[],default);
  var messages=handler.Requests[2].GetProperty("messages");var tool=messages[messages.GetArrayLength()-1].GetProperty("content")[0];Assert.Equal("tool_result",tool.GetProperty("type").GetString());Assert.Equal("local-1",tool.GetProperty("tool_use_id").GetString());Assert.Equal("verified",tool.GetProperty("content").GetString());Assert.False(handler.Requests[2].TryGetProperty("tools",out _));
 }
 [Fact]public async Task Responses_stream_distinguishes_real_native_events_and_terminal_completion()
 {
  var events=new List<AgentNativeEvent>();var text=new StringBuilder();
  var sse=Event(new{type="response.output_item.added",item=new{type="web_search_call",id="search-1",status="in_progress"}})+Event(new{type="response.output_item.done",item=Search()})+Event(new{type="response.output_text.delta",delta="Hello"})+Event(new{type="response.completed",response=Response(Search(),Text("Hello"))});
  var reply=await Model(new QueueHandler(new Sse(sse))).CompleteWithEventsAsync(Connection(ModelApi.Responses),[new{role="user",content="Search"}],[Business],delta=>{text.Append(delta);return Task.CompletedTask;},e=>{events.Add(e);return Task.CompletedTask;},default);
  Assert.Equal("Hello",reply.Text);Assert.Equal("Hello",text.ToString());Assert.Single(events,e=>e.Tool=="web_search"&&e.Status=="running");Assert.Single(events,e=>e.Tool=="web_search"&&e.Status=="completed");Assert.Equal(50,reply.Observation!.PromptTokens);
 }
 [Fact]public async Task Messages_stream_assembles_arguments_signatures_citations_and_completion()
 {
  var sse=Event(new{type="message_start",message=new{id="m1",model="fixture",content=Array.Empty<object>(),usage=new{input_tokens=23}}})
   +Event(new{type="content_block_start",index=0,content_block=new{type="server_tool_use",id="srv-1",name="web_search",input=new{}}})
   +Event(new{type="content_block_delta",index=0,delta=new{type="input_json_delta",partial_json="{\"query\":\"IANA\"}"}})+Event(new{type="content_block_stop",index=0})
   +Event(new{type="content_block_start",index=1,content_block=new{type="web_search_tool_result",tool_use_id="srv-1",content=new[]{new{type="web_search_result",url="https://www.iana.org",title="IANA"}}}})+Event(new{type="content_block_stop",index=1})
   +Event(new{type="content_block_start",index=2,content_block=new{type="text",text=""}})+Event(new{type="content_block_delta",index=2,delta=new{type="text_delta",text="Found."}})
   +Event(new{type="content_block_delta",index=2,delta=new{type="citations_delta",citation=new{type="web_search_result_location",url="https://www.iana.org",title="IANA",cited_text="IANA"}}})+Event(new{type="content_block_stop",index=2})
   +Event(new{type="message_delta",delta=new{stop_reason="end_turn"},usage=new{output_tokens=7}})+Event(new{type="message_stop"});
  var reply=await Model(new QueueHandler(new Sse(sse))).CompleteWithEventsAsync(Connection(ModelApi.Messages),[new{role="user",content="Search"}],[Business],_=>Task.CompletedTask,_=>Task.CompletedTask,default);
  Assert.Contains("[IANA](<https://www.iana.org/>)",reply.Text);Assert.Equal(23,reply.Observation!.PromptTokens);Assert.Equal(7,reply.Observation.CompletionTokens);Assert.Contains(reply.NativeEvents,e=>e.Tool=="web_search"&&e.Status=="completed");Assert.Contains("IANA",reply.ProviderMessage!.Output.GetRawText());
 }
 [Fact]public async Task Incomplete_stream_is_rejected_and_complete_multiple_calls_are_preserved()
 {
  var model=Model(new QueueHandler(new Sse(Event(new{type="response.output_text.delta",delta="unfinished"}))));
  await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteWithEventsAsync(Connection(ModelApi.Responses),[],[Business],_=>Task.CompletedTask,_=>Task.CompletedTask,default));
  var reply=await Model(new QueueHandler(Response(Call(),Call("call-2")))).CompleteAsync(Connection(ModelApi.Responses),[],[Business],default);Assert.Equal(2,reply.Calls.Count);Assert.Equal(new[]{"call-1","call-2"},reply.Calls.Select(c=>c.Id));
 }
 [Fact]public async Task Failed_native_tool_has_no_success_sources_and_unsafe_citations_are_dropped()
 {
  var result=Message("end_turn",new{type="server_tool_use",id="srv-1",name="web_search",input=new{query="test"}},new{type="web_search_tool_result",tool_use_id="srv-1",content=new{type="web_search_tool_result_error",error_code="unavailable"}},new{type="text",text="Unavailable",citations=new[]{new{url="javascript:alert(1)",title="fake"},new{url="https://user:pass@example.com/",title="secret"}}});
  var reply=await Model(new QueueHandler(result)).CompleteWithEventsAsync(Connection(ModelApi.Messages),[],[Business],_=>Task.CompletedTask,_=>Task.CompletedTask,default);
  var failed=Assert.Single(reply.NativeEvents,e=>e.Tool=="web_search");Assert.Equal("failed",failed.Status);Assert.Empty(failed.Sources);Assert.Equal("Unavailable",reply.Text);
 }
 [Theory][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
 public async Task Native_probe_rejects_prose_claiming_search_without_actual_tool_records(string api)
 {
  var handler=new ProbeHandler(api,false);var result=await new ModelCapabilityProbe(new HttpClient(handler),Secrets).TestAsync(Connection(api),default);
  Assert.False(result.Passed);Assert.Equal("web_search",result.ErrorCode);Assert.False(result.WebSearchPassed);Assert.True(result.ToolsPassed);Assert.True(result.ImagesPassed);
 }
 [Theory][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
 public async Task Native_probe_requires_real_tool_roundtrip_search_and_supported_page_read(string api)
 {
  var result=await new ModelCapabilityProbe(new HttpClient(new ProbeHandler(api,true)),Secrets).TestAsync(Connection(api),default);
  Assert.True(result.Passed);Assert.True(result.ToolsPassed);Assert.True(result.ImagesPassed);Assert.True(result.WebSearchPassed);if(api==ModelApi.Responses)Assert.True(result.WebReadPassed);else Assert.Null(result.WebReadPassed);
 }
 [Fact]public async Task Cancellation_and_provider_errors_keep_credentials_and_provider_body_private()
 {
  using var cancel=new CancellationTokenSource();cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Model(new QueueHandler(Response(Text("x")))).CompleteAsync(Connection(ModelApi.Responses),[],[],cancel.Token));
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>Model(new QueueHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized){Content=new StringContent("PRIVATE_PROVIDER_BODY")})).CompleteAsync(Connection(ModelApi.Messages),[],[],default));
  Assert.Equal("credentials",error.Code);Assert.DoesNotContain("PRIVATE",error.Message);
 }
 [Fact]public async Task Native_summary_preserves_the_known_Bailian_fast_summary_setting_without_enabling_web()
 {
  var handler=new QueueHandler(Response(Text("summary")),Response(Text("answer")));
  var c=new ModelConnection{CompanyId=Guid.Empty,VersionId=Guid.NewGuid(),Ciphertext=Secrets.Protect(Guid.Empty,"PRIVATE_KEY"),ApiFormat=ModelApi.Responses,WebEnabled=true,BaseUrl="https://dashscope.aliyuncs.com/compatible-mode/v1",Model="qwen3.8-flash",ReasoningEffort="high"};
  var model=Model(handler);await model.SummarizeAsync(c,[new{role="user",content="summarize"}],default);
  await model.CompleteAsync(c,[new{role="user",content="answer"}],[],default);
  Assert.Equal("none",handler.Requests[0].GetProperty("reasoning").GetProperty("effort").GetString());
  Assert.False(handler.Requests[0].TryGetProperty("tools",out _));Assert.Equal("high",handler.Requests[1].GetProperty("reasoning").GetProperty("effort").GetString());
 }
 [Fact]public async Task Completed_response_with_incomplete_function_item_is_not_executable()
 {
  var item=new{type="function_call",id="f1",call_id="c1",name="lookup",arguments="{\"query\":\"x\"}",status="incomplete"};
  await Assert.ThrowsAsync<RuleViolation>(()=>Model(new QueueHandler(Response(item))).CompleteAsync(Connection(ModelApi.Responses),[],[Business],default));
 }
 [Theory]
 [InlineData("responses","missing_call_id")]
 [InlineData("messages","missing_call_id")]
 [InlineData("responses","call_id_too_long")]
 [InlineData("responses","missing_tool_name")]
 [InlineData("responses","missing_arguments")]
 public async Task Invalid_tool_calls_preserve_bounded_diagnostics_without_arguments(string api,string reason)
 {
  var name=reason=="missing_tool_name"?"":"lookup";
  var id=reason=="missing_call_id"?"":reason=="call_id_too_long"?new string('x',201):"call-1";
  var args=reason=="missing_arguments"?"":"{\"query\":\"PRIVATE_ARGUMENT\"}";
  object call=api==ModelApi.Responses?new{type="function_call",call_id=id,name,arguments=args,status="completed"}:new{type="tool_use",id,name,input=new{query="PRIVATE_ARGUMENT"}};
  var model=Model(new QueueHandler(api==ModelApi.Responses?Response(call):Message("tool_use",call)));
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteAsync(Connection(api),[],[Business],default));
  Assert.Equal("invalid_tool_response",error.Code);var observation=Assert.IsType<ModelObservation>(error.Data[nameof(ModelObservation)]);
  Assert.Equal(reason,observation.ToolError!.Code);Assert.Equal(name,observation.ToolError.Tool);Assert.Equal(1,observation.ToolError.CallIndex);Assert.Equal(1,observation.ToolCallCount);Assert.Equal("failed",observation.Status);
  Assert.DoesNotContain("PRIVATE_ARGUMENT",JsonSerializer.Serialize(observation));Assert.DoesNotContain("PRIVATE_KEY",JsonSerializer.Serialize(observation));
 }
 [Theory][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
 public async Task Invented_tool_name_is_returned_for_a_receipt_and_stays_bounded(string api)
 {
  object call=api==ModelApi.Responses?new{type="function_call",call_id="call-1",name="invented_tool",arguments="{\"query\":\"PRIVATE_ARGUMENT\"}",status="completed"}:new{type="tool_use",id="call-1",name="invented_tool",input=new{query="PRIVATE_ARGUMENT"}};
  var reply=await Model(new QueueHandler(api==ModelApi.Responses?Response(call):Message("tool_use",call))).CompleteAsync(Connection(api),[],[Business],default);
  // The call is never executed here; it is only handed back so the caller can answer it.
  var call1=Assert.Single(reply.Calls);Assert.Equal("invented_tool",call1.Name);Assert.Equal("call-1",call1.Id);
  var observation=reply.Observation!;Assert.Equal("unknown_tool",observation.ToolError!.Code);Assert.Equal("invented_tool",observation.ToolError.Tool);Assert.Equal("completed",observation.Status);
  Assert.DoesNotContain("PRIVATE_ARGUMENT",JsonSerializer.Serialize(observation));
 }
 [Theory][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
 public async Task Native_web_usage_does_not_inflate_the_next_request_context_estimate(string api)
 {
  object searched=api==ModelApi.Responses
   ?new{id="response-1",model="fixture",status="completed",output=new[]{Search()},usage=new{input_tokens=247942,output_tokens=494}}
   :new{id="message-1",model="fixture",stop_reason="end_turn",content=new object[]{new{type="server_tool_use",id="srv-1",name="web_search",input=new{query="IANA"}}},usage=new{input_tokens=247942,output_tokens=494}};
  var handler=new QueueHandler(searched,api==ModelApi.Responses?Response(Text("Done")):Message("end_turn",new{type="text",text="Done"}));
  var counter=new AgentTokenCounter();var model=new AgentModel(new HttpClient(handler),Secrets,counter);var c=Connection(api,window:256000);
  object[] input=[new{role="user",content="Look up public information"}];var baseline=counter.Count(c,input,[Business]);
  var reply=await model.CompleteWithEventsAsync(c,input,[Business],_=>Task.CompletedTask,_=>Task.CompletedTask,default);
  Assert.Equal(247942,reply.Observation!.PromptTokens);Assert.Contains(reply.NativeEvents,e=>e.Tool=="web_search");
  Assert.Equal(baseline,counter.Count(c,input,[Business]));
  Assert.Equal("Done",(await model.CompleteWithEventsAsync(c,input,[Business],_=>Task.CompletedTask,_=>Task.CompletedTask,default)).Text);
  Assert.Equal(2,handler.Requests.Count);
 }
 [Theory][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
 public async Task Native_requests_without_server_tools_still_calibrate_usage(string api)
 {
  var response=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(api==ModelApi.Responses?Response(Text("Done")):Message("end_turn",new{type="text",text="Done"})))!;response["usage"]!["input_tokens"]=500;
  var handler=new QueueHandler(response);
  var counter=new AgentTokenCounter();var model=new AgentModel(new HttpClient(handler),Secrets,counter);var c=Connection(api);
  object[] input=[new{role="user",content="Hello"}];var before=counter.Count(c,input,[]);
  await model.CompleteWithEventsAsync(c,input,[],_=>Task.CompletedTask,_=>Task.CompletedTask,default);
  // One usage sample is sufficient to raise an estimate; normal samples must still reach the counter.
  var expected=new AgentTokenCounter();expected.Observe(c,input,[],500);
  Assert.Equal(expected.Count(c,input,[]),counter.Count(c,input,[]));Assert.True(counter.Count(c,input,[])>before);
 }
 static string Event(object value)=>"data: "+JsonSerializer.Serialize(value)+"\n\n";
 sealed record Sse(string Value);
 sealed class QueueHandler(params object[] replies):HttpMessageHandler
 {
  readonly Queue<object> queue=new(replies);public List<JsonElement> Requests=[];public List<string> Paths=[];public List<string?> ApiKeys=[];
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
   token.ThrowIfCancellationRequested();Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)));Paths.Add(request.RequestUri!.AbsolutePath);ApiKeys.Add(request.Headers.TryGetValues("x-api-key",out var keys)?keys.Single():request.Headers.Authorization?.Parameter);
   var item=queue.Dequeue();if(item is HttpResponseMessage response)return response;
   return new(HttpStatusCode.OK){Content=item is Sse sse?new StringContent(sse.Value,Encoding.UTF8,"text/event-stream"):new StringContent(JsonSerializer.Serialize(item),Encoding.UTF8,"application/json")};
  }
 }
 sealed class ProbeHandler(string api,bool webWorks):HttpMessageHandler
 {
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
   using var document=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));var root=document.RootElement;var items=root.GetProperty(api==ModelApi.Responses?"input":"messages");var raw=items.GetRawText();object answer;
   if(raw.Contains("native web search",StringComparison.Ordinal))answer=webWorks?(api==ModelApi.Responses?Response(Search(),Text("Found")):Message("end_turn",new{type="web_search_tool_result",tool_use_id="srv-1",content=new[]{new{type="web_search_result",url="https://www.iana.org",title="IANA"}}},new{type="text",text="Found"})):api==ModelApi.Responses?Response(Text("I searched the web.")):Message("end_turn",new{type="text",text="I searched the web."});
   else if(raw.Contains("Open and read",StringComparison.Ordinal))answer=Response(new{type="web_search_call",id="read-1",status="completed",action=new{type="open_page",url="https://example.com"}},Text("Example Domain"));
   else if(raw.Contains("Name the dominant",StringComparison.Ordinal))answer=api==ModelApi.Responses?Response(Text("red")):Message("end_turn",new{type="text",text="red"});
   else if(raw.Contains("function_call_output",StringComparison.Ordinal)||raw.Contains("tool_result",StringComparison.Ordinal))
   {
    var result=items[items.GetArrayLength()-1];var data=api==ModelApi.Responses?result.GetProperty("output").GetString():result.GetProperty("content")[0].GetProperty("content").GetString();using var output=JsonDocument.Parse(data!);var nonce=output.RootElement.GetProperty("nonce").GetString()!;answer=api==ModelApi.Responses?Response(Text(nonce)):Message("end_turn",new{type="text",text=nonce});
   }
   else
   {
    var item=items[0];var content=item.GetProperty("content");var text=content.ValueKind==JsonValueKind.String?content.GetString()!:content[0].GetProperty("text").GetString()!;
    if(text.StartsWith("Connection test",StringComparison.Ordinal)){var nonce=text.Split("exactly: ")[1];answer=api==ModelApi.Responses?Response(Text(nonce)):Message("end_turn",new{type="text",text=nonce});}
    else{var nonce=text.Split("nonce ")[1].Split('.')[0];answer=api==ModelApi.Responses?Response(new{type="function_call",id="f1",call_id="probe-1",name="monoflow_probe",arguments=JsonSerializer.Serialize(new{nonce}),status="completed"}):Message("tool_use",new{type="tool_use",id="probe-1",name="monoflow_probe",input=new{nonce}});}
   }
   return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(answer))};
  }
 }
}
