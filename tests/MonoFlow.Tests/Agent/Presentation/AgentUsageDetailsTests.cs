using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentUsageDetailsTests
{
 [Theory][InlineData(ModelApi.Chat)][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
 public async Task Adapter_records_cache_and_reasoning_usage_without_enabling_provider_session_storage(string api)
 {
  using var http=new HttpClient(new UsageHandler(api));var model=new AgentModel(http,new Secret());var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="fixture",Ciphertext="test",ApiFormat=api};
  var reply=await model.CompleteAsync(connection,[new{role="user",content="解释"}],[],default);var usage=reply.Observation!;Assert.Equal(40,usage.CachedTokens);Assert.Equal(10,usage.CacheWriteTokens);Assert.Equal(100,usage.PromptTokens);Assert.Equal(20,usage.CompletionTokens);Assert.NotNull(usage.FirstOutputMs);if(api!=ModelApi.Messages)Assert.Equal(5,usage.ReasoningTokens);else Assert.Null(usage.ReasoningTokens);
 }
 [Fact]public async Task Auxiliary_requests_do_not_enable_native_web_tools()
 {
  var handler=new UsageHandler(ModelApi.Responses);using var http=new HttpClient(handler);var model=new AgentModel(http,new Secret());var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="fixture",Ciphertext="test",ApiFormat=ModelApi.Responses,WebEnabled=true,WebToolsJson="[{\"type\":\"web_search\"}]"};
  await model.CompleteAsync(connection,[new{role="user",content="整理"}],[new("probe","测试",JsonSerializer.SerializeToElement(new{type="object"}))],default);using var sent=JsonDocument.Parse(handler.Body);Assert.Single(sent.RootElement.GetProperty("tools").EnumerateArray());Assert.False(sent.RootElement.GetProperty("store").GetBoolean());Assert.DoesNotContain("previous_response_id",handler.Body);
 }
 sealed class Secret:IModelSecretProtector{public string Protect(Guid c,string s)=>s;public string Unprotect(Guid c,string s)=>s;}
 sealed class UsageHandler(string api):HttpMessageHandler
 {
  public string Body="";
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
   Body=await request.Content!.ReadAsStringAsync(token);Assert.False(request.Headers.Contains("x-dashscope-session-cache"));
   object result=api switch{
    ModelApi.Chat=>new{model="fixture",id="usage",usage=new{prompt_tokens=100,completion_tokens=20,prompt_tokens_details=new{cached_tokens=40,cache_creation_input_tokens=10},completion_tokens_details=new{reasoning_tokens=5}},choices=new[]{new{finish_reason="stop",message=new{role="assistant",content="说明"}}}},
    ModelApi.Responses=>new{model="fixture",id="usage",status="completed",usage=new{input_tokens=100,output_tokens=20,input_tokens_details=new{cached_tokens=40,cache_creation_input_tokens=10},output_tokens_details=new{reasoning_tokens=5}},output=new[]{new{type="message",role="assistant",content=new[]{new{type="output_text",text="说明"}}}}},
    _=>new{model="fixture",id="usage",stop_reason="end_turn",usage=new{input_tokens=50,output_tokens=20,cache_read_input_tokens=40,cache_creation_input_tokens=10},content=new[]{new{type="text",text="说明"}}}
   };return new(System.Net.HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(result))};
  }
 }
}
