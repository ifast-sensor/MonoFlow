using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentTurnLeaseRetryTests
{
    static readonly TimeSpan Fast=TimeSpan.FromMilliseconds(10);
    [Fact]
    public async Task Transient_renewal_failure_is_retried_without_stopping_the_turn()
    {
        using var execution=new CancellationTokenSource();var calls=0;
        await using var lease=new AgentTurnLease(async()=>{if(Interlocked.Increment(ref calls)==1)throw new RuleViolation("系统正在备份或整理文件，请稍后重试。","maintenance_busy");return await Task.FromResult(true);},execution,"test",Fast,Fast,3);
        await WaitUntil(()=>Volatile.Read(ref calls)>=2);
        Assert.Null(lease.Failure);Assert.False(lease.Transient);Assert.False(execution.IsCancellationRequested);
    }
    [Fact]
    public async Task Session_failure_stops_immediately_with_its_own_reason()
    {
        using var execution=new CancellationTokenSource();var calls=0;
        await using var lease=new AgentTurnLease(async()=>{Interlocked.Increment(ref calls);await Task.Yield();throw new RuleViolation("登录已到期，请重新登录。");},execution,"test",Fast,Fast,3);
        await WaitUntil(()=>execution.IsCancellationRequested);
        Assert.Equal("登录已到期，请重新登录。",lease.Failure);Assert.False(lease.Transient);Assert.Equal(1,Volatile.Read(ref calls));
    }
    [Fact]
    public async Task Exhausted_transient_failures_keep_completed_work()
    {
        using var execution=new CancellationTokenSource();var calls=0;
        await using var lease=new AgentTurnLease(async()=>{Interlocked.Increment(ref calls);await Task.Yield();throw new RuleViolation("系统正在备份或整理文件，请稍后重试。","maintenance_busy");},execution,"test",Fast,Fast,3);
        await WaitUntil(()=>execution.IsCancellationRequested);
        Assert.Equal("系统正在备份或整理文件，请稍后重试。",lease.Failure);Assert.True(lease.Transient);Assert.Equal(3,Volatile.Read(ref calls));
    }
    [Fact]
    public async Task Data_conflict_is_retried_like_a_transient_failure()
    {
        using var execution=new CancellationTokenSource();var calls=0;
        await using var lease=new AgentTurnLease(async()=>{if(Interlocked.Increment(ref calls)==1)throw new RuleViolation("数据已被其他操作更新，请刷新后重试。","data_conflict");return await Task.FromResult(true);},execution,"test",Fast,Fast,3);
        await WaitUntil(()=>Volatile.Read(ref calls)>=2);
        Assert.Null(lease.Failure);Assert.False(lease.Transient);Assert.False(execution.IsCancellationRequested);
    }
    [Fact]
    public async Task Finish_retry_replays_a_data_conflict_once()
    {
        var calls=0;var result=await AgentService.RetryConflict(async()=>{if(Interlocked.Increment(ref calls)==1)throw new RuleViolation("数据已被其他操作更新，请刷新后重试。","data_conflict");await Task.Yield();return 7;});
        Assert.Equal(7,result);Assert.Equal(2,calls);
    }
    [Fact]
    public async Task Finish_retry_does_not_replay_a_business_failure()
    {
        var calls=0;
        await Assert.ThrowsAsync<RuleViolation>(()=>AgentService.RetryConflict<int>(async()=>{Interlocked.Increment(ref calls);await Task.Yield();throw new RuleViolation("登录已到期，请重新登录。");}));
        Assert.Equal(1,calls);
    }
    [Fact]
    public async Task A_false_renewal_reports_an_interruption_not_a_transient_failure()
    {
        using var execution=new CancellationTokenSource();
        await using var lease=new AgentTurnLease(()=>Task.FromResult(false),execution,"test",Fast,Fast,3);
        await WaitUntil(()=>execution.IsCancellationRequested);
        Assert.Equal("本轮运行状态已中断，请重新发送。",lease.Failure);Assert.False(lease.Transient);
    }
    static async Task WaitUntil(Func<bool> condition){for(var i=0;i<300&&!condition();i++)await Task.Delay(10);Assert.True(condition());}
}