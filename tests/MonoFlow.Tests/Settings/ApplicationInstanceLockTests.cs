using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ApplicationInstanceLockTests
{
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Lost_or_broken_connection_revokes_access_before_shutdown_and_never_reacquires(bool broken)
 {
  var probes=0;var stopped=0;var released=0;ApplicationInstanceLock? lease=null;
  lease=new ApplicationInstanceLock(_=>{
   probes++;if(probes==1)return Task.FromResult(true);
   if(broken)throw new IOException("Connection lost");
   return Task.FromResult(false);
  },()=>{released++;return ValueTask.CompletedTask;},TimeSpan.Zero);
  await lease.MonitorAsync(()=>{
   stopped++;Assert.False(lease.IsHeld);Assert.Throws<InvalidOperationException>(lease.RequireHeld);
  },default);
  Assert.Equal(2,probes);Assert.Equal(1,stopped);Assert.Equal(0,released);
  await lease.DisposeAsync();Assert.Equal(1,released);
 }
 [Fact]public async Task Normal_shutdown_keeps_the_lock_until_workers_have_finished()
 {
  using var stopping=new CancellationTokenSource();var released=false;var stopped=false;
  var verified=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var lease=new ApplicationInstanceLock(_=>{verified.TrySetResult();return Task.FromResult(true);},()=>{released=true;return ValueTask.CompletedTask;});
  var watch=lease.MonitorAsync(()=>stopped=true,stopping.Token);
  await verified.Task;stopping.Cancel();await watch;
  // ApplicationStopping must stop monitoring, not release the session lock while workers drain.
  Assert.False(stopped);Assert.True(lease.IsHeld);Assert.False(released);lease.RequireHeld();
  await lease.DisposeAsync();Assert.True(released);Assert.False(lease.IsHeld);
 }
 [Fact]public async Task Disposal_cancels_and_joins_an_inflight_probe_before_releasing_connection()
 {
  var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var probeEnded=false;var stopped=false;
  var lease=new ApplicationInstanceLock(async token=>{
   entered.SetResult();
   try{await Task.Delay(Timeout.InfiniteTimeSpan,token);return true;}
   finally{probeEnded=true;}
  },()=>{Assert.True(probeEnded);return ValueTask.CompletedTask;});
  var watch=lease.MonitorAsync(()=>stopped=true,default);await entered.Task;
  await lease.DisposeAsync();await watch;Assert.False(stopped);Assert.False(lease.IsHeld);
 }
 [Fact]public async Task A_probe_timeout_fails_closed_instead_of_leaving_a_healthy_server()
 {
  var stopped=false;
  await using var lease=new ApplicationInstanceLock(async token=>{await Task.Delay(Timeout.InfiniteTimeSpan,token);return true;},()=>ValueTask.CompletedTask);
  await lease.MonitorAsync(()=>stopped=true,default).WaitAsync(TimeSpan.FromSeconds(10));
  Assert.True(stopped);Assert.False(lease.IsHeld);Assert.Throws<InvalidOperationException>(lease.RequireHeld);
 }
}
