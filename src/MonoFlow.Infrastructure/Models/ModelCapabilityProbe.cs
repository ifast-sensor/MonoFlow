using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

public sealed class ModelCapabilityProbe(HttpClient http, IModelSecretProtector secrets) : IModelCapabilityProbe
{
    public Task<ModelCapabilityTest> TestAsync(ModelConnection c,CancellationToken token)=>TestNativeAsync(c,token);
    private async Task<ModelCapabilityTest> TestNativeAsync(ModelConnection c,CancellationToken cancellationToken)
    {
        var result=new ModelCapabilityTest{VersionId=c.VersionId};var watch=Stopwatch.StartNew();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var model=new AgentModel(http,secrets);
        async Task<AgentModelReply> Generate(List<object> input,IReadOnlyList<AgentTool> tools,bool web=false)
        {
            var evidence=new List<AgentNativeEvent>();
            for(var round=0;round<3;round++)
            {
                var reply=c.ApiFormat==ModelApi.Chat?await model.CompleteAsync(c,input,tools,timeout.Token):await model.ProbeNativeAsync(c,input,tools,web,timeout.Token);
                evidence.AddRange(reply.NativeEvents);
                if(!reply.NeedsContinuation)return reply with{NativeEvents=evidence.GroupBy(e=>(e.Id,e.Tool)).Select(g=>g.Last()).ToArray()};
                if(reply.ProviderMessage is null)break;input.Add(reply.ProviderMessage);
            }
            throw new RuleViolation("能力测试续行未完成。","protocol");
        }
        try
        {
            try{_ = secrets.Unprotect(c.CompanyId,c.Ciphertext);}catch(CryptographicException){result.ErrorCode="key_unavailable";return result;}
            var nonce=Guid.NewGuid().ToString("N");
            var text=await Generate([new{role="user",content="Connection test. Reply with exactly: "+nonce}],[]);
            result.TextPassed=text.Call is null&&text.Text.Trim()==nonce;if(!result.TextPassed){result.ErrorCode="text";return result;}
            if(c.Tools)
            {
                result.ToolsPassed=false;
                var schema=JsonSerializer.SerializeToElement(new{type="object",properties=new{nonce=new{type="string"}},required=new[]{"nonce"},additionalProperties=false});
                AgentTool[] tools=[new("monoflow_probe","Read-only capability check; no business operation.",schema)];
                List<object> input=[new{role="user",content="Call monoflow_probe with nonce "+nonce+". After receiving the tool result, reply with exactly the nonce in that result."}];
                var call=await Generate(input,tools);if(call.Call is not {Name:"monoflow_probe"} function||call.Calls.Count>1){result.ErrorCode="tools";return result;}
                using var args=JsonDocument.Parse(function.Arguments);if(args.RootElement.GetProperty("nonce").GetString()!=nonce){result.ErrorCode="tools";return result;}
                input.Add(call.ProviderMessage is {} native?(object)native:new{role="assistant",content=(string?)null,tool_calls=new[]{new{id=function.Id,type="function",function=new{name=function.Name,arguments=function.Arguments}}}});input.Add(new{role="tool",tool_call_id=function.Id,content=JsonSerializer.Serialize(new{nonce})});
                var completed=await Generate(input,[]);result.ToolsPassed=completed.Call is null&&completed.Text.Trim()==nonce;
                if(result.ToolsPassed!=true){result.ErrorCode="tools";return result;}
            }
            if(c.Images)
            {
                result.ImagesPassed=false;
                var image=await Generate([new{role="user",content=new object[]{new{type="text",text="Name the dominant solid colour in this image. Reply with one English colour word only."},new{type="image_url",image_url=new{url="data:image/png;base64,"+ProbeImage}}}}],[]);
                result.ImagesPassed=image.Call is null&&image.Text.Trim().Trim('.', '!', '"').Equals("red",StringComparison.OrdinalIgnoreCase);
                if(result.ImagesPassed!=true){result.ErrorCode="images";return result;}
            }
            if(c.WebEnabled)
            {
                result.WebSearchPassed=false;
                var search=await Generate([new{role="user",content="Use the native web search tool to find the official IANA example domains documentation. Include source links. This is a public connectivity test."}],[],true);
                result.WebSearchPassed=search.NativeEvents.Any(e=>e.Tool=="web_search"&&e.Status=="completed"&&e.Sources.Count>0);
                if(result.WebSearchPassed!=true){result.ErrorCode="web_search";return result;}
                if(ModelApi.HasWebRead(c.ApiFormat,c.WebToolsJson))
                {
                    result.WebReadPassed=false;
                    if(AgentWebTools.Enabled(c))
                    {
                        var read=await model.ReadWebAsync(c,["https://example.com"],"Report the heading. This is a public connectivity test.",_=>Task.CompletedTask,timeout.Token);
                        result.WebReadPassed=read.Pages.Any(p=>p.Url=="https://example.com/"&&p.CallStatus=="completed");
                    }
                    else
                    {
                        var read=await Generate([new{role="user",content="Open and read https://example.com using the native page reading tool, then report its heading and source URL. Do not answer from memory. This is a public connectivity test."}],[],true);
                        result.WebReadPassed=read.NativeEvents.Any(e=>e.Tool=="web_read"&&e.Status=="completed"&&e.Sources.Any(s=>new Uri(s.Url).Host=="example.com"));
                    }
                    if(result.WebReadPassed!=true)result.ErrorCode="web_read";
                }
            }
        }
        catch(OperationCanceledException){result.ErrorCode=cancellationToken.IsCancellationRequested?"cancelled":"timeout";}
        catch(RuleViolation ex){result.ErrorCode=ex.Code is "credentials" or "rate_limit" or "parameters" or "provider" or "network"?ex.Code:"protocol";}
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException){result.ErrorCode="protocol";}
        finally{result.DurationMs=watch.ElapsedMilliseconds;result.TestedAt=DateTime.UtcNow;}
        return result;
    }
    private const string ProbeImage = "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAb0lEQVR4nO3PAQkAAAyEwO9feoshgnABdLep8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3IPanc8OLDQitxAAAAAElFTkSuQmCC";
}
