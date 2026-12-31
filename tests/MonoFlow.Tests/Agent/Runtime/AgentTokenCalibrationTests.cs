using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentTokenCalibrationTests
{
 static ModelConnection Connection(string model="other",Guid? company=null,Guid? version=null,int window=128000)=>new(){CompanyId=company??Guid.NewGuid(),VersionId=version??Guid.NewGuid(),BaseUrl="https://model.example",Model=model,ContextWindow=window,Ciphertext="test"};
 [Fact]public void Unknown_tokenizer_requires_multiple_usage_samples_and_keeps_headroom()
 {
  var c=Connection();var counter=new AgentTokenCounter();object[] messages=[new{role="user",content=new string('x',4000)}];var before=counter.Count(c,messages,[]);counter.Observe(c,messages,[],1000);counter.Observe(c,messages,[],1000);Assert.Equal(before,counter.Count(c,messages,[]));counter.Observe(c,messages,[],1000);Assert.InRange(counter.Count(c,messages,[]),1200,1201);counter.Observe(c,messages,[],before*2);Assert.True(counter.Count(c,messages,[])>=before*2);
 }
 [Fact]public void Calibration_is_isolated_by_model_company_and_payload_shape_and_ignores_missing_usage()
 {
  var c=Connection();var counter=new AgentTokenCounter();object[] text=[new{role="user",content=new string('x',4000)}];var baseline=counter.Count(c,text,[]);for(var i=0;i<3;i++)counter.Observe(c,text,[],1000);Assert.True(counter.Count(c,text,[])<baseline);
  c=Connection(company:Guid.NewGuid(),version:c.VersionId);Assert.Equal(baseline,counter.Count(c,text,[]));for(var i=0;i<4;i++)counter.Observe(c,text,[],0);Assert.Equal(baseline,counter.Count(c,text,[]));c=Connection("another",c.CompanyId,c.VersionId);Assert.Equal(baseline,counter.Count(c,text,[]));
  object[] images=[new{role="user",content=new[]{new{type="image_url",image_url=new{url="data:image/png;base64,AAAA"}}}}];var vision=counter.Count(c,images,[]);for(var i=0;i<4;i++)counter.Observe(c,images,[],1);Assert.Equal(vision,counter.Count(c,images,[]));
 }
 [Fact]public void Qwen_estimates_do_not_shrink_below_bpe_measurement()
 {
  var c=Connection("qwen3.8-flash");var counter=new AgentTokenCounter();object[] text=[new{role="user",content="中文约定和参数"}];var before=counter.Count(c,text,[]);for(var i=0;i<4;i++)counter.Observe(c,text,[],1);Assert.Equal(before,counter.Count(c,text,[]));
 }
 [Theory][InlineData("company")][InlineData("version")][InlineData("endpoint")][InlineData("api")]
 public void Cached_baselines_keep_calibration_scoped_to_the_current_connection(string changed)
 {
  var first=Connection();var second=new ModelConnection{CompanyId=changed=="company"?Guid.NewGuid():first.CompanyId,VersionId=changed=="version"?Guid.NewGuid():first.VersionId,BaseUrl=changed=="endpoint"?"https://another.example":first.BaseUrl,Model=first.Model,ApiFormat=changed=="api"?ModelApi.Responses:first.ApiFormat,Ciphertext="test"};
  object[] messages=[new{role="user",content="same request"}];var counter=new AgentTokenCounter();var baseline=counter.Count(first,messages,[]);
  counter.Observe(first,messages,[],baseline*4);var calibrated=counter.Count(first,messages,[]);Assert.True(calibrated>baseline);
  Assert.Equal(baseline,counter.Count(second,messages,[]));Assert.Equal(new AgentTokenCounter().CountForCompaction(second,messages,[]),counter.CountForCompaction(second,messages,[]));
  counter.Observe(second,messages,[],baseline*2);Assert.Equal(calibrated,counter.Count(first,messages,[]));Assert.InRange(counter.Count(second,messages,[]),baseline*2,calibrated-1);
 }
 [Theory][InlineData("other")][InlineData("qwen3.8-flash")]
 public void Single_usage_spike_protects_the_next_request_but_does_not_poison_later_rounds(string model)
 {
  var c=Connection(model);var counter=new AgentTokenCounter();object[] messages=[new{role="user",content="核对规格属性及保存回执，保留原来的单位。"}];var baseline=counter.Count(c,messages,[]);
  for(var i=0;i<3;i++)counter.Observe(c,messages,[],baseline);
  var normal=counter.Count(c,messages,[]);counter.Observe(c,messages,[],baseline*4);Assert.True(counter.Count(c,messages,[])>=baseline*4);
  counter.Observe(c,messages,[],baseline);Assert.Equal(normal,counter.Count(c,messages,[]));
 }
 [Fact]public void Repeated_high_measurements_remain_in_the_safety_margin()
 {
  var c=Connection();var counter=new AgentTokenCounter();object[] messages=[new{role="user",content="request"}];var baseline=counter.Count(c,messages,[]);
  foreach(var scale in new[]{1,1,1,3,3,1})counter.Observe(c,messages,[],baseline*scale);
  Assert.True(counter.Count(c,messages,[])>=baseline*3);
 }
}

public sealed class AgentSummaryTransportTests
{
 [Theory]
 [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1","qwen3.8-flash",true)]
 [InlineData("https://dashscope-intl.aliyuncs.com/compatible-mode/v1","qwen3.8-flash",true)]
 [InlineData("https://model.example/v1","qwen3.8-flash",false)]
 [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1","qwen3.8-flash-thinking",false)]
 public async Task Fast_summary_is_scoped_to_known_hybrid_provider_and_does_not_change_main_reasoning(string url,string name,bool fast)
 {
  var handler=new ReplyHandler();using var http=new HttpClient(handler);var model=new AgentModel(http,new Secrets());var c=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl=url,Model=name,ReasoningEffort="high",ContextWindow=128000,Ciphertext="key"};object[] messages=[new{role="user",content="整理背景"}];
  await model.SummarizeAsync(c,messages,default);using(var sent=System.Text.Json.JsonDocument.Parse(handler.Body)){Assert.Equal(fast,sent.RootElement.TryGetProperty("enable_thinking",out var thinking));if(fast){Assert.False(thinking.GetBoolean());Assert.False(sent.RootElement.TryGetProperty("reasoning_effort",out _));}else Assert.Equal("high",sent.RootElement.GetProperty("reasoning_effort").GetString());Assert.Equal(AgentContextPolicy.SummaryOutputTokens,sent.RootElement.GetProperty("max_tokens").GetInt32());}
  await model.CompleteAsync(c,messages,[],default);using var normal=System.Text.Json.JsonDocument.Parse(handler.Body);Assert.False(normal.RootElement.TryGetProperty("enable_thinking",out _));Assert.Equal("high",normal.RootElement.GetProperty("reasoning_effort").GetString());
 }
 sealed class Secrets:IModelSecretProtector{public string Protect(Guid c,string s)=>s;public string Unprotect(Guid c,string s)=>s;}
 sealed class ReplyHandler:HttpMessageHandler
 {
  public string Body="";public int Tokens=2000;
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {Body=await request.Content!.ReadAsStringAsync(token);return new(System.Net.HttpStatusCode.OK){Content=new StringContent(System.Text.Json.JsonSerializer.Serialize(new{usage=new{prompt_tokens=Tokens,completion_tokens=3500},choices=new[]{new{finish_reason="stop",message=new{role="assistant",content=new string('A',14000)}}}}))};}
 }
 [Fact]public async Task Summary_limits_output_while_answers_keep_provider_defaults_and_token_calibration()
 {
  var handler=new ReplyHandler();var counter=new AgentTokenCounter();using var http=new HttpClient(handler);var model=new AgentModel(http,new Secrets(),counter);var c=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example",Model="other",ContextWindow=128000,Ciphertext="key"};object[] messages=[new{role="user",content=new string('x',8000)}];var before=counter.Count(c,messages,[]);
  for(var i=0;i<3;i++){var reply=await model.SummarizeAsync(c,messages,default);Assert.Equal(14000,reply.Text.Length);Assert.Equal(2000,reply.Observation!.PromptTokens);}
  using var sent=System.Text.Json.JsonDocument.Parse(handler.Body);Assert.Equal(AgentContextPolicy.SummaryOutputTokens,sent.RootElement.GetProperty("max_tokens").GetInt32());Assert.False(sent.RootElement.TryGetProperty("enable_thinking",out _));Assert.False(sent.RootElement.TryGetProperty("tools",out _));Assert.InRange(counter.Count(c,messages,[]),2400,2401);Assert.True(before>counter.Count(c,messages,[]));
  Assert.Equal(14000,(await model.CompleteAsync(c,messages,[],default)).Text.Length);using var answer=System.Text.Json.JsonDocument.Parse(handler.Body);Assert.False(answer.RootElement.TryGetProperty("max_tokens",out _));
 }
}
