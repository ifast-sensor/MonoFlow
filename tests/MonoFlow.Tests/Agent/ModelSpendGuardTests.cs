using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
// The budget is the only thing between an unattended chat loop and a real invoice, so both halves are pinned here.
public sealed class ModelSpendGuardTests
{
    [Theory]
    [InlineData("internal",ModelQuotaDefaults.Internal)]
    [InlineData("customer",ModelQuotaDefaults.Customer)]
    public void A_new_account_starts_at_its_user_type_default(string userType,long expected)
        => Assert.Equal(expected,ModelQuotaDefaults.ForUserType(userType));

    [Fact]
    public void TheBudgetDayTurnsOverAtShanghaiMidnight()
    {
        var boundary=BusinessDate.DayStartUtc;
        Assert.Equal(0,(boundary+TimeSpan.FromHours(8)).TimeOfDay.Ticks);
        Assert.Equal(BusinessDate.Today,DateOnly.FromDateTime(boundary+TimeSpan.FromHours(8)));
        Assert.True(boundary<=DateTime.UtcNow&&boundary>DateTime.UtcNow-TimeSpan.FromHours(24));
    }
    static readonly Actor Reader=new(Guid.NewGuid(),Guid.NewGuid(),"budget reader",true,[]);
    static IWorkspace Usage(Func<ModelQuotaState> quota,Action<object?[]>? observe=null)
    {
        var db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
        ((AgentOptionalReadToolTests.ReadWorkspace)db).Read=(name,args)=>{
            // The limit and the spend come back together: the account row is the only place the budget lives.
            Assert.Equal(nameof(IWorkspace.ModelQuotaAsync),name);observe?.Invoke(args);return Task.FromResult(quota());
        };return db;
    }
    [Fact]
    public async Task Guard_reads_the_account_window_and_allows_an_unlimited_budget()
    {
        var calls=0;
        await AgentService.RequireModelBudgetAsync(Usage(()=>new ModelQuotaState(100,99,null),args=>{calls++;Assert.Equal(Reader,args[0]);Assert.Equal(BusinessDate.DayStartUtc,args[1]);}),Reader);
        Assert.Equal(1,calls);
        var error=await Assert.ThrowsAsync<RuleViolation>(()=>AgentService.RequireModelBudgetAsync(Usage(()=>new ModelQuotaState(100,100,null)),Reader));
        Assert.Equal("daily_token_budget",error.Code);
        // 0 表示不限；上限和当日用量来自同一条账号查询，所以不限的账号也要读一次。
        await AgentService.RequireModelBudgetAsync(Usage(()=>new ModelQuotaState(0,900,DateTime.UtcNow)),Reader);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task Every_request_rechecks_usage_and_rejects_before_starting_transport(bool stream)
    {
        var used=0L;var db=Usage(()=>new ModelQuotaState(10,used,null));var transport=new MeteredClient();var started=0;
        using var client=new AgentRunChatClient(transport,30,()=>{started++;return Task.CompletedTask;},_=>{used+=10;return Task.CompletedTask;},_=>Task.CompletedTask,
            authorize:()=>AgentService.RequireModelBudgetAsync(db,Reader));
        async Task Request(){if(stream){await foreach(var _ in client.GetStreamingResponseAsync([new(ChatRole.User,"test")])){}}else await client.GetResponseAsync([new(ChatRole.User,"test")]);}
        await Request();Assert.Equal(1,transport.Requests);
        Assert.Equal("daily_token_budget",(await Assert.ThrowsAsync<RuleViolation>(Request)).Code);
        Assert.Equal(1,transport.Requests);Assert.Equal(1,started);
        used=0;await Request();Assert.Equal(2,transport.Requests);
    }
    [Fact]
    public async Task Summary_and_other_conversations_share_the_same_account_usage()
    {
        var used=0L;var db=Usage(()=>new ModelQuotaState(10,used,null));var main=new MeteredClient();var summary=new MeteredClient();
        AgentRunChatClient Wrap(IChatClient transport)=>new(transport,30,()=>Task.CompletedTask,_=>{used+=10;return Task.CompletedTask;},_=>Task.CompletedTask,
            authorize:()=>AgentService.RequireModelBudgetAsync(db,Reader));
        using var normal=Wrap(main);using var compactor=Wrap(summary);
        await normal.GetResponseAsync([new(ChatRole.User,"business")]);
        await Assert.ThrowsAsync<RuleViolation>(()=>compactor.GetResponseAsync([new(ChatRole.User,"summarize")]));
        Assert.Equal(0,summary.Requests);
        used=0;await compactor.GetResponseAsync([new(ChatRole.User,"summarize")]);
        await Assert.ThrowsAsync<RuleViolation>(()=>normal.GetResponseAsync([new(ChatRole.User,"continue")]));
        Assert.Equal(1,main.Requests);Assert.Equal(1,summary.Requests);
    }
    [Fact]
    public async Task Another_account_spend_cannot_exhaust_this_account()
    {
        // One runaway loop must not bill the whole company: the guard only ever sees the caller's own window.
        var colleague=Usage(()=>new ModelQuotaState(100,100,null));
        await Assert.ThrowsAsync<RuleViolation>(()=>AgentService.RequireModelBudgetAsync(colleague,Reader));
        var mine=Usage(()=>new ModelQuotaState(100,10,null));
        await AgentService.RequireModelBudgetAsync(mine,Reader);
    }
    sealed class MeteredClient:IChatClient
    {
        public int Requests;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default)
        {Requests++;return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,"ok")){Usage=new(){InputTokenCount=7,OutputTokenCount=3}});}
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,[EnumeratorCancellation]CancellationToken cancellationToken=default)
        {foreach(var update in (await GetResponseAsync(messages,options,cancellationToken)).ToChatResponseUpdates())yield return update;}
        public object? GetService(Type type,object? key=null)=>type.IsInstanceOfType(this)?this:null;
        public void Dispose(){}
    }

}
