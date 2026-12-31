namespace MonoFlow.Infrastructure;

// The lock connection is never reconnected: a new session cannot prove ownership of the old lock.
public sealed class ApplicationInstanceLock : IAsyncDisposable
{
 readonly Func<CancellationToken,Task<bool>> verify;
 readonly Func<ValueTask> release;
 readonly TimeSpan interval;
 readonly CancellationTokenSource disposed=new();
 Task? monitor;
 Task? disposal;
 int held=1;
 public bool IsHeld=>Volatile.Read(ref held)==1;
 internal ApplicationInstanceLock(Func<CancellationToken,Task<bool>> verify,Func<ValueTask> release,TimeSpan? interval=null)
 {this.verify=verify;this.release=release;this.interval=interval??TimeSpan.FromSeconds(5);}

 public void RequireHeld()
 {
  if(!IsHeld)throw new InvalidOperationException("应用实例锁已失效，服务正在停止，请稍后重试。");
 }
 public Task MonitorAsync(Action onLost,CancellationToken stoppingToken)
 {
  if(monitor is not null)throw new InvalidOperationException("Instance lock monitoring already started.");
  return monitor=Watch(onLost,stoppingToken);
 }
 async Task Watch(Action onLost,CancellationToken stoppingToken)
 {
  using var stop=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken,disposed.Token);
  try
  {
   while(!stop.IsCancellationRequested)
   {
    bool valid;
    using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
    {
     timeout.CancelAfter(TimeSpan.FromSeconds(3));
     try{valid=await verify(timeout.Token);}
     catch(OperationCanceledException)when(stop.IsCancellationRequested){return;}
     catch(Exception){valid=false;}
    }
    if(stop.IsCancellationRequested)return;
    if(!valid){Interlocked.Exchange(ref held,0);onLost();return;}
    await Task.Delay(interval,stop.Token);
   }
  }
  catch(OperationCanceledException)when(stop.IsCancellationRequested){}
 }
 public ValueTask DisposeAsync()
 {
  lock(disposed)return new(disposal??=ReleaseAsync());
 }
 async Task ReleaseAsync()
 {
  // Recovery releases ownership after business work drains while Kestrel keeps serving maintenance.
  disposed.Cancel();
  try{if(monitor is not null)await monitor;}
  finally{Interlocked.Exchange(ref held,0);await release();disposed.Dispose();}
 }
}
