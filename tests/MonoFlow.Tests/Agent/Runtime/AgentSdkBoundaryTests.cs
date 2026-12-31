using System.Text.Json;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentSdkBoundaryTests
{
 [Theory][InlineData(false)][InlineData(true)]public async Task Chat_compatible_reasoning_reaches_the_framework_without_becoming_answer_text(bool sse)
 {
  using var http=new HttpClient(new ReasoningResponse(sse));var connection=new ModelConnection{CompanyId=Guid.Empty,VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext="test",ContextWindow=128000};
  using var client=new AgentModel(http,new Secrets()).Create(connection);var thoughts=new System.Text.StringBuilder();var answer=new System.Text.StringBuilder();
  await foreach(var update in client.GetStreamingResponseAsync([new(ChatRole.User,"hello")])){foreach(var thought in update.Contents.OfType<TextReasoningContent>())thoughts.Append(thought.Text);answer.Append(update.Text);}
  Assert.Equal("公开思考",thoughts.ToString());Assert.Equal("正式回复",answer.ToString());
 }
 sealed class ReasoningResponse(bool sse):HttpMessageHandler
 {
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){
   object message=new{role="assistant",content="正式回复",reasoning_content="公开思考"};
   var json=JsonSerializer.Serialize(sse?(object)new{id="c1",model="test",choices=new[]{new{index=0,finish_reason="stop",delta=message}}}:new{id="c1",model="test",choices=new[]{new{index=0,finish_reason="stop",message}}});
   return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new StringContent(sse?"data: "+json+"\n\ndata: [DONE]\n\n":json,System.Text.Encoding.UTF8,sse?"text/event-stream":"application/json")});
  }
 }
 [Fact]
 public async Task Framework_client_checks_instructions_and_input_before_network_access()
 {
  var counter=new FullCounter();var handler=new NoNetwork();using var http=new HttpClient(handler);
  var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext="test",ContextWindow=1024};
  using var client=new AgentModel(http,new Secrets(),counter).Create(connection);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>client.GetResponseAsync([new(ChatRole.User,"request")],new(){Instructions="runtime instructions"}));
  Assert.Contains("容量",error.Message);Assert.Contains("runtime instructions",counter.Input);Assert.Contains("request",counter.Input);Assert.Equal(0,handler.Calls);
 }

 [Fact]
 public async Task Response_stream_without_content_length_is_bounded_and_disposes_its_owner()
 {
  using var content=new ByteArrayContent(new byte[16*1024*1024+1]);
  var source=await content.ReadAsStreamAsync();
  using(var stream=new ResponseLimitStream(source,content)){
   var error=await Assert.ThrowsAsync<RuleViolation>(()=>stream.CopyToAsync(Stream.Null));
   Assert.Contains("大小限制",error.Message);
  }
  Assert.False(source.CanRead);
 }

 sealed class FullCounter:IAgentTokenCounter
 {
  public string Input="";
  public int Count(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools){Input=JsonSerializer.Serialize(messages);return c.ContextWindow;}
 }
 sealed class NoNetwork:HttpMessageHandler
 {
  public int Calls;
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){Calls++;throw new InvalidOperationException("Unexpected network access");}
 }
 sealed class Secrets:IModelSecretProtector
 {
  public string Protect(Guid company,string secret)=>secret;
  public string Unprotect(Guid company,string secret)=>secret;
 }
}
