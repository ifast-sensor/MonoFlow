using Dapper;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
namespace MonoFlow.Web;

public sealed class CollaborationProfileWorker(Database database,IServiceScopeFactory scopes,ILogger<CollaborationProfileWorker> logger):BackgroundService
{
 sealed class ObservedUser(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  while(!stoppingToken.IsCancellationRequested)
  {
   try
   {
    using var operation=database.EnterOperation();
    await using var connection=await database.Source.OpenConnectionAsync(stoppingToken);
    // A session lock spans the external model call, without holding a business transaction.
    // It also serializes workers when a deployment briefly runs two web instances.
    if(await connection.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT pg_try_advisory_lock(824632052)",cancellationToken:stoppingToken)))
    {
     try
     {
      var jobs=await database.RunAsync(db=>db.CollaborationProfileJobsAsync());
      foreach(var job in jobs)
      {
       stoppingToken.ThrowIfCancellationRequested();
       try
       {
        using var scope=scopes.CreateScope();
        var agent=new AgentService(new ObservedUser(job.UserId),database,scope.ServiceProvider.GetRequiredService<IAgentModel>());
        await agent.ProcessCollaborationProfileAsync(job.TurnId,stoppingToken);
       }
       catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){throw;}
       catch(Exception ex)
       {
        logger.LogWarning("Personal collaboration summary update failed for user {UserId} ({ErrorType})",job.UserId,ex.GetType().Name);
        await connection.ExecuteAsync(new CommandDefinition("UPDATE user_collaboration_profile_jobs SET attempts=attempts+1,next_attempt_at=clock_timestamp()+interval '30 seconds'*(attempts+1) WHERE company_id=@CompanyId AND user_id=@UserId AND turn_id=@TurnId;DELETE FROM user_collaboration_profile_jobs WHERE company_id=@CompanyId AND user_id=@UserId AND turn_id=@TurnId AND attempts>=3",job,cancellationToken:stoppingToken));
       }
      }
     }
     finally{await connection.ExecuteAsync("SELECT pg_advisory_unlock(824632052)");}
    }
   }
   catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
   catch(Exception ex){logger.LogWarning("Personal collaboration summary worker unavailable ({ErrorType})",ex.GetType().Name);}
   try{await Task.Delay(TimeSpan.FromSeconds(3),stoppingToken);}catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
  }
 }
}
