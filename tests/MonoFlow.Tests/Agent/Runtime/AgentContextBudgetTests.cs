using System.Text;using MonoFlow.Infrastructure;using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentContextBudgetTests
{
 [Fact]public void Qwen_chinese_context_uses_token_budget_instead_of_utf8_transport_bytes()
 {
  var text="{\"content\":\""+string.Concat(Enumerable.Repeat("客户产品订单合同价格与付款约定",2000))+"\"}";var measured=AgentContextBudget.Estimate("qwen3.8-flash",text,3,4);
  Assert.True(measured<Encoding.UTF8.GetByteCount(text));Assert.Equal(KnowledgeChunker.Count(text)+7*16,measured);
 }
 [Fact]public void Other_models_keep_conservative_preflight_and_message_overhead()
 {Assert.Equal(Encoding.UTF8.GetByteCount("合同")+32,AgentContextBudget.Estimate("other-model","合同",1,1));}
 [Fact]public void Page_image_base64_transport_size_does_not_consume_language_token_budget()
 {
  string Request(int size)=>System.Text.Json.JsonSerializer.Serialize(new{messages=new[]{new{role="user",content=new[]{new{type="image_url",image_url=new{url="data:image/png;base64,"+new string('A',size)}}}}}});
  Assert.Equal(AgentContextBudget.Estimate("qwen3.8-flash",Request(100),1,0),AgentContextBudget.Estimate("qwen3.8-flash",Request(1000000),1,0));Assert.InRange(AgentContextBudget.Estimate("qwen3.8-flash",Request(1000000),1,0),32768,65536);
 }
}
public sealed class AgentModelContextTransportTests
{
 sealed class PlainSecrets:MonoFlow.Application.IModelSecretProtector{public string Protect(Guid company,string secret)=>secret;public string Unprotect(Guid company,string secret)=>secret;}
 sealed class Transport:HttpMessageHandler
 {
  public string Body="";protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){Body=await request.Content!.ReadAsStringAsync(token);return new(System.Net.HttpStatusCode.OK){Content=new StringContent("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"已读取\"}}]}")};}
 }
 [Fact]public async Task Large_chinese_payload_below_qwen_token_limit_is_transmitted_and_records_actual_request_bytes()
 {
  var transport=new Transport();using var http=new HttpClient(transport);var model=new AgentModel(http,new PlainSecrets());var content=string.Concat(Enumerable.Repeat("客户产品订单合同价格与付款约定",2000));var connection=new MonoFlow.Application.ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="qwen3.8-flash",Ciphertext="test-key",ContextWindow=65536};
  var result=await model.CompleteAsync(connection,[new{role="user",content}],[],default);Assert.Equal("已读取",result.Text);Assert.Contains(content,transport.Body);Assert.Equal(Encoding.UTF8.GetByteCount(transport.Body),result.Observation!.InputBytes);
 }
}
