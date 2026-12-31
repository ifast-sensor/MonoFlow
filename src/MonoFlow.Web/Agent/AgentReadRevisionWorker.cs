using MonoFlow.Application;
namespace MonoFlow.Web;

// Reuse the maintenance/readiness wrapper and the normal database transaction boundary.
public sealed class AgentReadRevisionWorker(IUnitOfWork database,ILogger<AgentReadRevisionWorker> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken token)
 {
  while(!token.IsCancellationRequested){
   try{await database.RunBusinessAsync(db=>db.CompactAgentReadRevisionAsync());}
   catch(OperationCanceledException)when(token.IsCancellationRequested){break;}
   catch(Exception ex){logger.LogWarning(ex,"Conversation cache revision compaction deferred");}
   try{await Task.Delay(TimeSpan.FromMinutes(1),token);}catch(OperationCanceledException){break;}
  }
 }
}
