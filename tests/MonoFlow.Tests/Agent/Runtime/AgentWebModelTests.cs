using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentWebModelTests
{
 readonly IModelSecretProtector secrets=new ModelSecretProtector(new EphemeralDataProtectionProvider());
 ModelConnection Connection(string effort="",string model="qwen3.8-flash")=>new(){ReasoningEffort=effort,CompanyId=Guid.Empty,VersionId=Guid.NewGuid(),Model=model,BaseUrl="https://dashscope.aliyuncs.com",Ciphertext=secrets.Protect(Guid.Empty,"PRIVATE_KEY"),ApiFormat=ModelApi.Responses,WebEnabled=true,WebToolsJson=ModelApi.BailianWebTools};
 [Theory][InlineData("none",true)][InlineData("",false)][InlineData("low",false)]
 public void Bailian_1214_detaches_web_reader_only_when_thinking_is_off(string effort,bool expected)
 {
  var connection=Connection(effort,"deepseek-v4.1-flash-1214");
  Assert.Equal(expected,AgentWebTools.Enabled(connection));
  Assert.False(AgentWebTools.KnownHybrid(connection));
 }
 static string Event(object data)=>"data: "+JsonSerializer.Serialize(data)+"\n\n";
 static object Done(params object[] output)=>new{type="response.completed",response=new{id="r1",model="qwen3.8-flash",status="completed",output,usage=new{input_tokens=20,output_tokens=5}}};
 static object Text(string text)=>new{type="message",id="m1",content=new[]{new{type="output_text",text}}};
 [Fact]public async Task Withdrawn_capability_removes_native_web_from_the_request_body()
 {
  var handler=new Handler(Event(Done(Text("收尾答案"))));var model=new AgentModel(new HttpClient(handler),secrets);
  var reply=await model.CompleteWithEventsAsync(Connection(),[new{role="user",content="总结已有结果"}],[],false,_=>Task.CompletedTask,_=>Task.CompletedTask,default);
  Assert.Equal("收尾答案",reply.Text);var sent=handler.Requests.Single();
  Assert.False(sent.TryGetProperty("tools",out _));Assert.False(sent.TryGetProperty("tool_choice",out _));
 }
 [Fact]public async Task Late_call_after_withdrawal_ends_the_round_without_execution_or_retry()
 {
  var late=new{type="function_call",call_id="c1",name="search_products",arguments="{}",status="completed"};
  var handler=new Handler(Event(Done(late,Text("我还要查询"))));var model=new AgentModel(new HttpClient(handler),secrets);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteWithEventsAsync(Connection(),[],[],false,_=>Task.CompletedTask,_=>Task.CompletedTask,default));
  Assert.Equal("tools_withdrawn",error.Code);Assert.Single(handler.Requests);
  var observation=Assert.IsType<ModelObservation>(error.Data[nameof(ModelObservation)]);Assert.Equal("unknown_tool",observation.ToolError!.Code);
 }
 [Theory][InlineData("")][InlineData("none")][InlineData("high")]public async Task Main_request_keeps_configured_effort_and_search_but_detaches_extractor(string effort)
 {
  var handler=new Handler(Event(Done(Text("answer"))));var model=new AgentModel(new HttpClient(handler),secrets);
  await model.CompleteWithEventsAsync(Connection(effort),[new{role="user",content="PRIVATE_BUSINESS_HISTORY"}],[AgentWebTools.Tool],_=>Task.CompletedTask,_=>Task.CompletedTask,default);
  var sent=handler.Requests.Single();if(effort.Length==0)Assert.False(sent.TryGetProperty("reasoning",out _));else Assert.Equal(effort,sent.GetProperty("reasoning").GetProperty("effort").GetString());
  Assert.Contains(sent.GetProperty("tools").EnumerateArray(),t=>t.GetProperty("type").GetString()=="web_search");
  Assert.Contains(sent.GetProperty("tools").EnumerateArray(),t=>t.TryGetProperty("name",out var n)&&n.GetString()==AgentWebTools.ReadPage);
  Assert.DoesNotContain(sent.GetProperty("tools").EnumerateArray(),t=>t.GetProperty("type").GetString()=="web_extractor");
 }
 [Theory][InlineData("")][InlineData("none")]public async Task Independent_read_uses_native_extraction_without_business_tools_or_history_and_retains_usage(string effort)
 {
  var read=new{type="web_extractor_call",id="extract",status="completed",urls=new[]{"https://example.com"},output="Example Domain"};
  var handler=new Handler(Event(Done(read,Text("Example Domain"))));var counter=new Tokens();var model=new AgentModel(new HttpClient(handler),secrets,counter);var events=new List<AgentNativeEvent>();
  var reply=await model.ReadWebAsync(Connection(effort),["https://example.com"],"Read the heading",e=>{events.Add(e);return Task.CompletedTask;},default);
  var sent=handler.Requests.Single();Assert.False(sent.TryGetProperty("reasoning",out _));Assert.Equal(2,sent.GetProperty("tools").GetArrayLength());Assert.DoesNotContain("PRIVATE_BUSINESS_HISTORY",sent.GetRawText());
  var choice=sent.GetProperty("tool_choice");Assert.Equal("allowed_tools",choice.GetProperty("type").GetString());Assert.Equal("auto",choice.GetProperty("mode").GetString());Assert.Equal("web_extractor",Assert.Single(choice.GetProperty("tools").EnumerateArray()).GetProperty("type").GetString());
  Assert.Contains(events,e=>e.Tool=="web_read"&&e.Status=="completed"&&e.Evidence.Contains("Example Domain"));Assert.Equal("web_read",reply.Observation!.Phase);Assert.Equal(20,reply.Observation.PromptTokens);Assert.Equal(0,counter.Observed);
  var page=Assert.Single(reply.Pages);Assert.Equal("completed",page.CallStatus);Assert.Equal("unknown",page.ContentStatus);Assert.Equal("Example Domain",Assert.Single(reply.Extractions).Content);
 }
 [Fact]public async Task Read_claim_without_actual_native_result_is_returned_as_not_read()
 {
  var model=new AgentModel(new HttpClient(new Handler(Event(Done(Text("I read it"))))),secrets);
  var reply=await model.ReadWebAsync(Connection(),["https://example.com"],"Read",_=>Task.CompletedTask,default);Assert.Equal("not_attempted",Assert.Single(reply.Pages).CallStatus);Assert.Equal("not_read",reply.Pages[0].ContentStatus);Assert.Empty(reply.Extractions);Assert.NotNull(reply.Observation);
 }
 [Fact]public async Task Failed_extractor_does_not_publish_success_sources_or_return_successful_content()
 {
  var failed=new{type="web_extractor_call",id="failed",status="failed",urls=new[]{"https://example.com"},output="failed"};var events=new List<AgentNativeEvent>();var model=new AgentModel(new HttpClient(new Handler(Event(Done(failed,Text("Unavailable"))))),secrets);
  var reply=await model.ReadWebAsync(Connection(),["https://example.com"],"Read",e=>{events.Add(e);return Task.CompletedTask;},default);Assert.All(events.Where(e=>e.Tool=="web_read"),e=>{Assert.Equal("failed",e.Status);Assert.Empty(e.Sources);});Assert.Equal("failed",Assert.Single(reply.Pages).CallStatus);Assert.Equal("unavailable",reply.Pages[0].ContentStatus);
 }
 [Fact]public async Task Batch_extraction_preserves_unknown_content_and_missing_pages_without_copying_shared_evidence()
 {
  var read=new{type="web_extractor_call",id="extract",status="completed",urls=new[]{"https://example.com/one","https://example.com/two"},output="The provided webpage content could not be accessed. A mentioned link: https://example.com/three"};
  var model=new AgentModel(new HttpClient(new Handler(Event(Done(read,Text("Unavailable"))))),secrets);
  var reply=await model.ReadWebAsync(Connection(),["https://example.com/one","https://example.com/two","https://example.com/three"],"Read",_=>Task.CompletedTask,default);
  Assert.Single(reply.Extractions);Assert.Equal(3,reply.Pages.Count);Assert.All(reply.Pages.Take(2),p=>{Assert.Equal("unknown",p.ContentStatus);Assert.Equal(new[]{"extract"},p.ExtractionIds);});Assert.Equal("not_attempted",reply.Pages[2].CallStatus);Assert.Empty(reply.Pages[2].ExtractionIds);
 }
 [Fact]public async Task Ignored_tool_scope_is_reported_without_retrying_as_an_unrestricted_search()
 {
  var search=new{type="web_search_call",id="search",status="completed",action=new{type="search",query="example",sources=Array.Empty<object>()}};
  var handler=new Handler(Event(Done(search,Text("Found"))));var model=new AgentModel(new HttpClient(handler),secrets);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>model.ReadWebAsync(Connection(),["https://example.com"],"Read",_=>Task.CompletedTask,default));Assert.Equal("web_scope",error.Code);Assert.Single(handler.Requests);Assert.IsType<ModelObservation>(error.Data[nameof(ModelObservation)]);
 }
 [Fact]public async Task Public_thinking_is_streamed_while_failed_SSE_keeps_provider_errors_private()
 {
  var sse=Event(new{type="response.created",response=new{id="r1",model="qwen3.8-flash",usage=(object?)null}})+Event(new{type="response.reasoning_text.delta",delta="公开思考片段"})+Event(new{type="response.reasoning_text.delta",delta="公开思考片段"})+Event(new{type="response.failed",response=new{error=new{code="InvalidParameter",message="PRIVATE_KEY PRIVATE_CONTEXT"}}});
  var model=new AgentModel(new HttpClient(new Handler(sse)),secrets);var events=new List<AgentNativeEvent>();var output=new StringBuilder();
  var ex=await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteWithEventsAsync(Connection(),[],[AgentWebTools.Tool],t=>{output.Append(t);return Task.CompletedTask;},e=>{events.Add(e);return Task.CompletedTask;},default));
  Assert.Equal("parameters",ex.Code);Assert.DoesNotContain("PRIVATE",ex.Message);Assert.Empty(output.ToString());Assert.Equal(4,events.Count);Assert.Single(events,e=>e.Status=="thinking");Assert.Equal("公开思考片段公开思考片段",events.Last(e=>e.Tool=="model_reasoning").Text);Assert.DoesNotContain("PRIVATE",JsonSerializer.Serialize(events));
  var observation=Assert.IsType<ModelObservation>(ex.Data[nameof(ModelObservation)]);Assert.Equal("r1",observation.ResponseId);Assert.Equal("qwen3.8-flash",observation.ProviderModel);Assert.Null(observation.FirstOutputMs);Assert.Equal("failed",observation.Status);Assert.Contains("provider_error:InvalidParameter",observation.ResponseFields);
 }
 [Theory][InlineData("https://other.example","qwen3.8-flash",true)][InlineData("https://dashscope.aliyuncs.com","other",true)][InlineData("https://dashscope.aliyuncs.com","qwen3.8-flash-thinking",true)][InlineData("https://dashscope.aliyuncs.com","qwen3.8-flash",false)]
 public void Unrelated_providers_models_and_disabled_web_do_not_enable_bridge(string url,string name,bool web)
 {var original=Connection();var c=new ModelConnection{CompanyId=original.CompanyId,VersionId=original.VersionId,Ciphertext=original.Ciphertext,BaseUrl=url,Model=name,WebEnabled=web,ApiFormat=original.ApiFormat,WebToolsJson=original.WebToolsJson};Assert.False(AgentWebTools.Enabled(c));}
 [Theory][InlineData("null")][InlineData("{\"urls\":[\"http://localhost\"],\"purpose\":\"read\"}")][InlineData("{\"urls\":[\"https://user:pass@example.com\"],\"purpose\":\"read\"}")][InlineData("{\"urls\":[\"file:///tmp/private\"],\"purpose\":\"read\"}")]
 public void Invalid_web_arguments_never_reach_provider(string input)=>Assert.Throws<RuleViolation>(()=>AgentWebTools.Arguments(input));
 sealed class Handler(string reply):HttpMessageHandler
 {
  public List<JsonElement> Requests=[];
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)));return new(HttpStatusCode.OK){Content=new StringContent(reply,Encoding.UTF8,"text/event-stream")};}
 }
 sealed class Tokens:IAgentTokenCounter
 {public int Observed;public int Count(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools)=>1;public void Observe(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,long measured)=>Observed++;}
}
