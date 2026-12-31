using System.Net;
using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentGenerationLimitTests
{
 sealed class Secrets:IModelSecretProtector{public string Protect(Guid c,string s)=>s;public string Unprotect(Guid c,string s)=>s;}
 sealed class Transport(bool streaming,string finish):HttpMessageHandler
 {
  public string Body="";public string Arguments=JsonSerializer.Serialize(new{content=new string('x',70000)});
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
   Body=await request.Content!.ReadAsStringAsync(token);
   object Call(string args,bool first)=>new{index=0,id=first?"call-fixture":null,type="function",function=new{name=first?"fixture":null,arguments=args}};
   if(!streaming)return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{model="test",choices=new[]{new{finish_reason=finish,message=new{role="assistant",content=new string('A',14000),reasoning_content="PRIVATE",tool_calls=new[]{Call(Arguments,true)}}}}}))};
   var frames=new StringBuilder();
   for(var offset=0;offset<Arguments.Length;offset+=997){frames.Append("data: ").Append(JsonSerializer.Serialize(new{choices=new[]{new{delta=new{content=offset==0?new string('A',14000):null,tool_calls=new[]{Call(Arguments.Substring(offset,Math.Min(997,Arguments.Length-offset)),offset==0)}}}}})).Append("\n\n");}
   frames.Append("data: ").Append(JsonSerializer.Serialize(new{choices=new[]{new{finish_reason=finish,delta=new{}}}})).Append("\n\ndata: [DONE]\n\n");return new(HttpStatusCode.OK){Content=new StringContent(frames.ToString(),Encoding.UTF8,"text/event-stream")};
  }
 }
 [Theory][InlineData(false,"tool_calls")][InlineData(true,"tool_calls")][InlineData(true,"length")]
 public async Task Generation_has_no_token_or_reasoning_caps_and_preserves_long_tool_arguments(bool streaming,string finish)
 {
  var transport=new Transport(streaming,finish);using var http=new HttpClient(transport);var model=new AgentModel(http,new Secrets());var c=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),Model="qwen-test",BaseUrl="https://dashscope.aliyuncs.com/compatible-mode/v1",Ciphertext="fixture",ContextWindow=128000};AgentTool[] tools=[new("fixture","test",JsonSerializer.SerializeToElement(new{type="object"}))];
  if(finish=="length")await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteStreamingAsync(c,[new{role="user",content="核对"}],tools,_=>Task.CompletedTask,default));
  else{var reply=streaming?await model.CompleteStreamingAsync(c,[new{role="user",content="核对"}],tools,_=>Task.CompletedTask,default):await model.CompleteAsync(c,[new{role="user",content="核对"}],tools,default);Assert.Equal(transport.Arguments,reply.Call!.Arguments);Assert.Equal(14000,reply.Text.Length);Assert.Equal(finish,reply.Observation!.FinishReason);Assert.DoesNotContain("PRIVATE",JsonSerializer.Serialize(reply)); }

  var sent=JsonDocument.Parse(transport.Body).RootElement;foreach(var key in new[]{"max_tokens","max_completion_tokens","max_output_tokens","enable_thinking","thinking_budget","reasoning_effort"})Assert.False(sent.TryGetProperty(key,out _),key);
 }
}
