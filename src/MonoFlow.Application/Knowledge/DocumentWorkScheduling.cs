using MonoFlow.Domain;
namespace MonoFlow.Application;

public readonly record struct DocumentWorkUser(Guid CompanyId,Guid UserId);
// Set only from an authenticated actor or a persisted job, never model/client arguments.
public static class DocumentWorkContext
{
 static readonly AsyncLocal<DocumentWorkUser?> user=new();
 static readonly AsyncLocal<CancellationToken> cancellation=new();
 static readonly AsyncLocal<bool> background=new();
 public static DocumentWorkUser Current=>user.Value??default;
 public static CancellationToken Cancellation=>cancellation.Value;
 public static bool Background=>background.Value;
 public static IDisposable Use(Guid company,Guid actor,CancellationToken token=default,bool isBackground=false){var previous=user.Value;var priorToken=cancellation.Value;var priorBackground=background.Value;user.Value=new(company,actor);cancellation.Value=token;background.Value=isBackground;return new Scope(previous,priorToken,priorBackground);}
 sealed class Scope(DocumentWorkUser? previous,CancellationToken priorToken,bool priorBackground):IDisposable{public void Dispose(){user.Value=previous;cancellation.Value=priorToken;background.Value=priorBackground;}}
}

// Bounded FIFO within each user's priority class, round-robin between users.
// At most one active unit per user; new arrivals join the tail instead of jumping ahead.
// Queries get up to four consecutive turns when background work is waiting.
public sealed class UserFairWorkGate(int capacity,int perUserLimit=4,int queueLimit=32)
{
 readonly int maximum=capacity>0?capacity:throw new ArgumentOutOfRangeException(nameof(capacity));
 readonly object sync=new();
 readonly LinkedList<Waiter> queue=[];
 readonly LinkedList<DocumentWorkUser> rotation=[];
 readonly HashSet<DocumentWorkUser> activeUsers=[];
 int active,priorityTurns;
 public WorkQueueSnapshot Snapshot(){lock(sync)return new(maximum,active,queue.Count,queue.Select(w=>w.User).Distinct().Count(),queue.First?.Value.QueuedAt);}
 public Task<IDisposable> EnterAsync(DocumentWorkUser user,CancellationToken token=default,bool priority=false)
 {
  token.ThrowIfCancellationRequested();
  lock(sync)
  {
   if(queue.Count>=queueLimit)throw new RuleViolation("文档处理等待人数较多，请稍后重试。","document_queue_full");
   if(queue.Count(w=>w.User==user)>=perUserLimit)throw new RuleViolation("您的文档处理请求较多，请等待已有任务完成后重试。","document_queue_full");
   var waiter=new Waiter(user,priority);waiter.Node=queue.AddLast(waiter);
   if(!rotation.Contains(user))rotation.AddLast(user);
   waiter.Registration=token.Register(()=>Cancel(waiter,token));
   Dispatch();return Await(waiter);
  }
 }
 static async Task<IDisposable> Await(Waiter waiter){try{return await waiter.Source.Task;}finally{await waiter.Registration.DisposeAsync();}}
 void Cancel(Waiter waiter,CancellationToken token)
 {
  lock(sync){if(waiter.Node?.List is null)return;queue.Remove(waiter.Node);if(!queue.Any(w=>w.User==waiter.User))rotation.Remove(waiter.User);waiter.Source.TrySetCanceled(token);Dispatch();}
 }
 void Dispatch()
 {
  while(active<maximum)
  {
   var eligible=queue.Where(w=>!activeUsers.Contains(w.User)).ToArray();if(eligible.Length==0)return;
   var priority=eligible.Any(w=>w.Priority)&&(priorityTurns<4||eligible.All(w=>w.Priority));
   var user=rotation.First(u=>eligible.Any(w=>w.User==u&&w.Priority==priority));
   var next=eligible.First(w=>w.User==user&&w.Priority==priority);
   queue.Remove(next.Node!);active++;activeUsers.Add(next.User);rotation.Remove(user);if(queue.Any(w=>w.User==user))rotation.AddLast(user);
   priorityTurns=priority?Math.Min(4,priorityTurns+1):0;
   next.Source.TrySetResult(new Lease(this,next.User));
  }
 }
 void Release(DocumentWorkUser user)
 {
  lock(sync)
  {
   active--;activeUsers.Remove(user);rotation.Remove(user);if(queue.Any(w=>w.User==user))rotation.AddLast(user);Dispatch();
  }
 }
 sealed class Lease(UserFairWorkGate gate,DocumentWorkUser user):IDisposable
 {
  int released;public void Dispose(){if(Interlocked.Exchange(ref released,1)==0)gate.Release(user);}
 }
 sealed class Waiter(DocumentWorkUser user,bool priority)
 {
  public DateTimeOffset QueuedAt{get;}=DateTimeOffset.UtcNow;
  public DocumentWorkUser User{get;}=user;public bool Priority{get;}=priority;
  public TaskCompletionSource<IDisposable> Source{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public LinkedListNode<Waiter>? Node;public CancellationTokenRegistration Registration;
 }
}
