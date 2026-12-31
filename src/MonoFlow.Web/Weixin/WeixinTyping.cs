using MonoFlow.Application;

namespace MonoFlow.Web;

// One reporter per connection serializes typing updates while replies are being sent.
public sealed class WeixinTyping
{
 static readonly TimeSpan RequestBudget=TimeSpan.FromSeconds(2);
 readonly TimeSpan refreshInterval;
 readonly object gate=new();
 readonly Dictionary<Guid,Activity> activities=[];

 public WeixinTyping():this(TimeSpan.FromSeconds(5)){}
 internal WeixinTyping(TimeSpan refreshInterval)=>this.refreshInterval=refreshInterval;

 sealed class Activity
 {
  public int Count;
  public bool Stopped;
  public Task Reporting=Task.CompletedTask;
  public string Context="";
  public TaskCompletionSource Changed=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public void Signal()
  {
   Changed.TrySetResult();
   Changed=new(TaskCreationOptions.RunContinuationsAsynchronously);
  }
 }

 sealed class Lease(WeixinTyping owner,Activity activity):IDisposable
 {
  int disposed;
  public void Dispose()
  {
   if(Interlocked.Exchange(ref disposed,1)!=0)return;
   lock(owner.gate)if(--activity.Count==0)activity.Signal();
  }
 }

 internal IDisposable? Begin(WeixinClient client,WeixinBinding binding,string context,CancellationToken stopping)
 {
  if(context.Length==0||stopping.IsCancellationRequested)return null;
  lock(gate)
  {
   if(!activities.TryGetValue(binding.Generation,out var activity))
   {
    activity=new(){Count=1,Context=context};
    activities.Add(binding.Generation,activity);
    activity.Reporting=Task.Run(()=>ReportAsync(client,binding,activity,stopping));
   }
   else
   {
    if(activity.Stopped)return null;
    activity.Context=context;
    if(activity.Count++==0)activity.Signal();
   }
   return new Lease(this,activity);
  }
 }

 internal void Stop(Guid generation)
 {
  lock(gate)if(activities.TryGetValue(generation,out var activity))Stop(activity);
 }

 internal Task DrainAsync()
 {
  lock(gate)
  {
   foreach(var activity in activities.Values)Stop(activity);
   return Task.WhenAll(activities.Values.Select(a=>a.Reporting));
  }
 }

 static void Stop(Activity activity)
 {
  activity.Stopped=true;
  activity.Signal();
 }

 async Task ReportAsync(WeixinClient client,WeixinBinding binding,Activity activity,CancellationToken stopping)
 {
  var ticket="";
  var mayBeVisible=false;
  while(true)
  {
   string context;
   Task changed;
   bool active;
   lock(gate)
   {
    active=activity.Count>0&&!activity.Stopped&&!stopping.IsCancellationRequested;
    context=activity.Context;
    changed=activity.Changed.Task;
   }
   if(!active)
   {
    // Even a timed-out start may have reached WeChat. Clear with an independent short deadline.
    if(mayBeVisible)await BestEffortAsync(ct=>client.SetTypingAsync(binding,ticket,false,ct),CancellationToken.None);
    mayBeVisible=false;
    ticket="";
    lock(gate)
    {
     if(activity.Count>0&&!activity.Stopped&&!stopping.IsCancellationRequested)continue;
     activities.Remove(binding.Generation);
     return;
    }
   }
   if(ticket.Length==0)await BestEffortAsync(async ct=>ticket=await client.TypingTicketAsync(binding,context,ct),stopping);
   if(ticket.Length>0&&!changed.IsCompleted&&!stopping.IsCancellationRequested)
   {
    mayBeVisible=true;
    await BestEffortAsync(ct=>client.SetTypingAsync(binding,ticket,true,ct),stopping);
   }
   try{await changed.WaitAsync(refreshInterval,stopping);}
   catch(TimeoutException){}
   catch(OperationCanceledException)when(stopping.IsCancellationRequested){}
  }
 }

 static async Task BestEffortAsync(Func<CancellationToken,Task> action,CancellationToken stopping)
 {
  using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stopping);
  timeout.CancelAfter(RequestBudget);
  try{await action(timeout.Token);}
  catch(Exception ex)when(ex is not OutOfMemoryException){ /* A status update must stay independent of message delivery. */ }
 }
}
