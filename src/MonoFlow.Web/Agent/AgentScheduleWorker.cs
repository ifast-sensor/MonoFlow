using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

// Claims are short transactions. Model work and heartbeat waits never hold database locks.
public sealed class AgentScheduleWorker(IUnitOfWork database,AgentRunService runs,ILogger<AgentScheduleWorker> logger):BackgroundService
{
 // Claiming stops here; the per-owner limits live in the claim query and in AgentRunService.
 const int MaximumConcurrency=8;
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  var active=new List<Task>();
  var recovery=new AgentScheduleRecoveryProgress();
  try
  {
   while(!stoppingToken.IsCancellationRequested)
   {
    active.RemoveAll(t=>t.IsCompleted);
    try
    {
     recovery=await database.RunBusinessAsync(db=>db.RecoverScheduledRunsAsync(recovery));
     for(var i=0;i<20&&await database.RunBusinessAsync(db=>db.EnqueueDueScheduleAsync());i++){}
     // Claiming one run per five-second tick capped the whole feature at twelve runs a minute; a burst of due
     // tasks now fills the remaining slots immediately instead of draining one tick at a time.
     while(active.Count<MaximumConcurrency)
     {
      var lease=Guid.NewGuid();var r=await database.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(lease));
      if(r is null)break;
      active.Add(ExecuteRun(r,lease,stoppingToken));
     }
    }
    catch(Exception e)when(e is not OperationCanceledException){logger.LogWarning(e,"Automation scheduling deferred: {Type}",e.GetType().Name);}
    await Task.Delay(TimeSpan.FromSeconds(5),stoppingToken);
   }
  }
  catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){}
  finally{await Task.WhenAll(active);}
 }
 async Task ExecuteRun(AgentScheduledRun run,Guid lease,CancellationToken stop)
 {
  using var heartbeatStop=CancellationTokenSource.CreateLinkedTokenSource(stop);
  var heartbeat=Renew(run.Id,lease,heartbeatStop.Token);var error="";
  try{await runs.RunScheduledAsync(run,lease,stop);error=runs.Status(run.ConversationId!.Value)?.Error??"";}
  catch(Exception e){error=e.GetType().Name;logger.LogWarning(e,"Automation run failed: {Run} {Type}",run.Id,error);}
  finally
  {
   heartbeatStop.Cancel();try{await heartbeat;}catch(OperationCanceledException){}
   try{await database.RunBusinessAsync(async db=>{await db.CompleteScheduledRunAsync(run.Id,lease,error);return true;});}
   catch(Exception e){logger.LogWarning(e,"Automation completion deferred: {Run} {Type}",run.Id,e.GetType().Name);}
  }
 }
 async Task Renew(Guid id,Guid lease,CancellationToken token)
 {
  while(!token.IsCancellationRequested)
  {
   await Task.Delay(TimeSpan.FromSeconds(30),token);
   try{await database.RunBusinessAsync(async db=>{await db.RenewScheduledRunAsync(id,lease);return true;});}
   catch(Exception e)when(e is not OperationCanceledException){logger.LogWarning(e,"Automation lease renewal failed: {Run} {Type}",id,e.GetType().Name);}
  }
 }
}
