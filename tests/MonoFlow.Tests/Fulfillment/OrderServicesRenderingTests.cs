using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Fulfillment;
using Xunit;
namespace MonoFlow.Tests;

public sealed class OrderServicesRenderingTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("standard")]
    [InlineData("custom")]
    public async Task Delivery_service_lines_render_their_specification_without_a_false_error(string kind)
    {
        var html=await Render(kind,false);
        Assert.Contains("校准服务",html);
        Assert.DoesNotContain("role=\"alert\"",html);
        if(kind!="none"){Assert.Contains("CAL-01",html);Assert.Contains("服务规格",html);}
    }

    [Fact] public async Task History_failure_displays_the_actual_error_without_losing_service_lines()
    {
        var html=await Render("none",true);
        Assert.Contains("服务记录暂不可访问",html);Assert.Contains("校准服务",html);
    }

    static async Task<string> Render(string kind,bool fail)
    {
        var workspace=DispatchProxy.Create<IWorkspace,ReadWorkspace>();var data=(ReadWorkspace)(object)workspace;
        data.Actor=new(Guid.NewGuid(),Guid.NewGuid(),"查看人",true,[new("order.view",DataScope.All)]);
        data.Document=new(){Id=Guid.NewGuid(),CompanyId=data.Actor.CompanyId,OwnerId=data.Actor.Id,Status="confirmed",Version=1,
            Lines=[new(){Kind=ProductKinds.Service,ProductName="校准服务",Unit="次",SpecificationJson=JsonSerializer.Serialize(new LineSpecification{Kind=kind,Code="CAL-01",Name="服务规格"})}]};
        data.Fail=fail;
        using var text=new UiText(null!,null!,new(),new Js(),NullLogger<UiText>.Instance);
        await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js())
            .AddSingleton(new ServiceCompletionService(new Current(data.Actor.Id),new Unit(workspace))).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async()=>System.Net.WebUtility.HtmlDecode(
            (await renderer.RenderComponentAsync<OrderServices>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Document",data.Document},{"Actor",data.Actor}}))).ToHtmlString()));
    }
    public class ReadWorkspace:DispatchProxy
    {
        public Actor Actor=null!;public SalesDocument Document=null!;public bool Fail;
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.Name switch
        {
            "ActorAsync"=>Task.FromResult(Actor),"OrderAsync"=>Task.FromResult<SalesDocument?>(Document),
            "ServiceCompletionsAsync"=>Fail?Task.FromException<IReadOnlyList<ServiceCompletion>>(new RuleViolation("服务记录暂不可访问")):Task.FromResult<IReadOnlyList<ServiceCompletion>>([]),
            _=>throw new InvalidOperationException(method.Name)
        };
    }
    sealed class Current(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
    sealed class Unit(IWorkspace db):IUnitOfWork
    {
        public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> f)=>f(db);
        public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> f)=>throw new InvalidOperationException("Read only");
    }
    sealed class Js:IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
    }
}
