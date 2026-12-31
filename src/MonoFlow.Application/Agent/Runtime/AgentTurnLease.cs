using MonoFlow.Domain;
namespace MonoFlow.Application;

// Deadline is a renewable liveness lease, not a limit on total task duration.
internal sealed class AgentTurnLease : IAsyncDisposable
{
 public const int Seconds=120;
 static readonly TimeSpan Interval=TimeSpan.FromSeconds(20);
 static readonly TimeSpan RetryInterval=TimeSpan.FromSeconds(5);
 const int MaximumConsecutiveFailures=3;
 const string GenericFailure="无法续期本轮运行状态，处理已停止，请重试。";
 readonly CancellationTokenSource stop=new();
 readonly Task heartbeat;
 readonly string scope;
 readonly TimeSpan interval,retry;
 readonly int maximumFailures;
 public string? Failure{get;private set;}
 // 只有数据库、网络或维护锁这类瞬时故障耗尽重试时才保留已完成内容；会话或权限失效必须丢弃。
 public bool Transient{get;private set;}
 public AgentTurnLease(Func<Task<bool>> renew,CancellationTokenSource execution,string scope="")
  :this(renew,execution,scope,Interval,RetryInterval,MaximumConsecutiveFailures){}
 internal AgentTurnLease(Func<Task<bool>> renew,CancellationTokenSource execution,string scope,TimeSpan interval,TimeSpan retry,int maximumFailures)
 {
  this.scope=scope;this.interval=interval;this.retry=retry;this.maximumFailures=maximumFailures;
  heartbeat=Maintain(renew,execution);
 }
 async Task Maintain(Func<Task<bool>> renew,CancellationTokenSource execution)
 {
  var failures=0;
  try
  {
   using var timer=new PeriodicTimer(interval);
   while(await timer.WaitForNextTickAsync(stop.Token))
   {
    try
    {
     if(await renew()){failures=0;continue;}
     Failure="本轮运行状态已中断，请重新发送。";execution.Cancel();return;
    }
    catch(OperationCanceledException)when(stop.IsCancellationRequested){return;}
    catch(Exception ex)when(ex is not OutOfMemoryException)
    {
     failures++;Log(ex,failures);
     var transient=TransientFailure(ex);
     // 租期还有余量时，一次维护锁或数据库抖动不应终止整轮；会话和权限类失败仍是确定的。
     if(!transient||failures>=maximumFailures)
     {
      Transient=transient;Failure=ex is RuleViolation violation?violation.Message:GenericFailure;execution.Cancel();return;
     }
     await Task.Delay(retry,stop.Token);
    }
   }
  }
  catch(OperationCanceledException)when(stop.IsCancellationRequested){}
  catch(Exception ex)when(ex is not OutOfMemoryException)
  {
   Log(ex,failures+1);Failure=GenericFailure;execution.Cancel();
  }
 }
 static bool TransientFailure(Exception ex)=>ex switch
 {
  RuleViolation violation=>violation.Code is "maintenance_busy" or "data_conflict",
  System.Data.Common.DbException=>true,
  TimeoutException=>true,
  OperationCanceledException=>true,
  IOException=>true,
  _=>false
 };
 void Log(Exception ex,int attempt)
 {
  var code=ex is RuleViolation violation&&!string.IsNullOrEmpty(violation.Code)?violation.Code:"-";
  var message=string.Join(' ',ex.Message.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries));
  if(message.Length>300)message=message[..300];
  Console.Error.WriteLine($"[agent-lease] renew failed scope={scope} attempt={attempt} type={ex.GetType().Name} code={code} message={message}");
 }
 public async ValueTask DisposeAsync(){stop.Cancel();await heartbeat;stop.Dispose();}
}