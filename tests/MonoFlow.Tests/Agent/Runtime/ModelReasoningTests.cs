using System.Net;
using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ModelReasoningTests
{
    [Theory][InlineData(ModelApi.Chat)][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
    public async Task Summary_output_is_bounded_in_every_transport_without_changing_normal_responses(string api)
    {
        var handler=new ReplyHandler(api);var model=new AgentModel(new HttpClient(handler),new Secrets());
        await model.SummarizeAsync(Connection(api,""),[new{role="user",content="keep the important evidence"}],default);
        var sent=Assert.Single(handler.Requests);var field=api==ModelApi.Responses?"max_output_tokens":sent.TryGetProperty("max_completion_tokens",out _)?"max_completion_tokens":"max_tokens";
        Assert.Equal(AgentContextPolicy.SummaryOutputTokens,sent.GetProperty(field).GetInt32());
    }
    public static IEnumerable<object[]> Requests()
    {
        foreach(var api in new[]{ModelApi.Chat,ModelApi.Responses,ModelApi.Messages})
        foreach(var effort in new[]{"","none","low","high"})
        foreach(var streaming in new[]{false,true}) yield return [api,effort,streaming];
    }

    [Theory,MemberData(nameof(Requests))]
    public async Task Saved_effort_reaches_streaming_and_non_streaming_requests(string api,string effort,bool streaming)
    {
        var connection=Connection(api,effort);var handler=new ReplyHandler(api);var model=new AgentModel(new HttpClient(handler),new Secrets());
        object[] input=[new{role="user",content="hello"}];
        var reply=streaming?await model.CompleteStreamingAsync(connection,input,[],_=>Task.CompletedTask,default):await model.CompleteAsync(connection,input,[],default);
        Assert.Equal("OK",reply.Text);var sent=Assert.Single(handler.Requests);
        Assert.Equal(streaming,sent.TryGetProperty("stream",out var flag)&&flag.GetBoolean());
        Assert.False(sent.TryGetProperty("context_window",out _));
        Assert.False(sent.TryGetProperty("enable_thinking",out _));
        if(effort.Length==0)
            foreach(var key in new[]{"reasoning","reasoning_effort","thinking","output_config"})Assert.False(sent.TryGetProperty(key,out _));
        else if(api==ModelApi.Responses)Assert.Equal(effort,sent.GetProperty("reasoning").GetProperty("effort").GetString());
        else if(api==ModelApi.Chat)Assert.Equal(effort,sent.GetProperty("reasoning_effort").GetString());
        else
        {
            Assert.Equal(effort=="none"?"disabled":"adaptive",sent.GetProperty("thinking").GetProperty("type").GetString());
            if(effort=="none")Assert.False(sent.TryGetProperty("output_config",out _));
            else Assert.Equal(effort,sent.GetProperty("output_config").GetProperty("effort").GetString());
        }
    }

    [Theory]
    [InlineData(ModelApi.Chat,"none")][InlineData(ModelApi.Chat,"high")]
    [InlineData(ModelApi.Messages,"none")][InlineData(ModelApi.Messages,"high")]
    public async Task Deepseek_uses_its_thinking_toggle_without_conflicting_effort(string api,string effort)
    {
        var handler=new ReplyHandler(api);var model=new AgentModel(new HttpClient(handler),new Secrets());
        await model.CompleteAsync(Connection(api,effort,"https://api.deepseek.com/anthropic/v1","deepseek-flash"),[new{role="user",content="hello"}],[],default);
        var sent=Assert.Single(handler.Requests);Assert.Equal(effort=="none"?"disabled":"enabled",sent.GetProperty("thinking").GetProperty("type").GetString());
        if(effort=="none"){Assert.False(sent.TryGetProperty("reasoning_effort",out _));Assert.False(sent.TryGetProperty("output_config",out _));}
        else Assert.Equal(effort,api==ModelApi.Chat?sent.GetProperty("reasoning_effort").GetString():sent.GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Theory][InlineData(ModelApi.Chat)][InlineData(ModelApi.Responses)][InlineData(ModelApi.Messages)]
    public async Task Capability_probe_sends_the_saved_effort_and_rejects_unsupported_parameters(string api)
    {
        var handler=new ReplyHandler(api){Reject=true};var result=await new ModelCapabilityProbe(new HttpClient(handler),new Secrets()).TestAsync(Connection(api,"high"),default);
        Assert.False(result.Passed);Assert.Equal("parameters",result.ErrorCode);Assert.DoesNotContain("PRIVATE",JsonSerializer.Serialize(result));
        var sent=Assert.Single(handler.Requests);
        Assert.Equal("high",api==ModelApi.Chat?sent.GetProperty("reasoning_effort").GetString():sent.GetProperty(api==ModelApi.Responses?"reasoning":"output_config").GetProperty("effort").GetString());
    }

    [Fact]
    public void Settings_validate_effort_and_preserve_custom_context()
    {
        var input=new ModelEndpointEdit{Name="test",BaseUrl="https://model.example/v1",Model="fixture",ContextWindow=131072,ReasoningEffort=" HIGH "};
        input.Validate();Assert.Equal("high",input.ReasoningEffort);Assert.Equal(131072,input.ContextWindow);
        input.ReasoningEffort="unsupported";Assert.Throws<RuleViolation>(input.Validate);
        input.ReasoningEffort="minimal";input.ApiFormat=ModelApi.Messages;Assert.Throws<RuleViolation>(input.Validate);
        input.ReasoningEffort="";input.ContextWindow=2000001;Assert.Throws<RuleViolation>(input.Validate);
    }

    static ModelConnection Connection(string api,string effort,string url="https://model.example/v1",string model="fixture")=>new(){CompanyId=Guid.Empty,VersionId=Guid.NewGuid(),Ciphertext="key",BaseUrl=url,Model=model,ApiFormat=api,ReasoningEffort=effort,ContextWindow=200000};
    sealed class Secrets:IModelSecretProtector{public string Protect(Guid c,string s)=>s;public string Unprotect(Guid c,string s)=>s;}
    sealed class ReplyHandler(string api):HttpMessageHandler
    {
        public bool Reject;public List<JsonElement> Requests=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)));
            if(Reject)return new(HttpStatusCode.BadRequest){Content=new StringContent("PRIVATE_PROVIDER_ERROR")};
            object reply=api switch
            {
                ModelApi.Responses=>new{id="r1",model="fixture",status="completed",output=new[]{new{type="message",content=new[]{new{type="output_text",text="OK"}}}}},
                ModelApi.Messages=>new{id="m1",model="fixture",stop_reason="end_turn",content=new[]{new{type="text",text="OK"}}},
                _=>new{id="c1",model="fixture",choices=new[]{new{index=0,finish_reason="stop",message=new{role="assistant",content="OK"}}}}
            };
            return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(reply),Encoding.UTF8,"application/json")};
        }
    }
}
