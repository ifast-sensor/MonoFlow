using MonoFlow.Domain;

namespace MonoFlow.Infrastructure;

// Admission and draining share one lock: no operation can slip in after the drain begins.
public sealed class OperationGate
{
 readonly object sync=new();
 readonly TaskCompletionSource drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
 int active;bool closed;
 public bool IsClosed {get{lock(sync)return closed;}}
 public IDisposable Enter()
 {
  lock(sync){if(closed)throw new RuleViolation("系统正在维护，请稍后重试。");active++;return new Lease(this);}
 }
 public Task CloseAndDrainAsync(CancellationToken token=default)
 {
  lock(sync){closed=true;if(active==0)drained.TrySetResult();return drained.Task.WaitAsync(token);}
 }
 void Leave(){lock(sync){if(--active==0&&closed)drained.TrySetResult();}}
 sealed class Lease(OperationGate owner):IDisposable
 {
  OperationGate? gate=owner;
  public void Dispose()=>Interlocked.Exchange(ref gate,null)?.Leave();
 }
}
