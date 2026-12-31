using MonoFlow.Infrastructure;
namespace MonoFlow.Web;

// Share the manual/CLI cleanup engine and its cross-process lock. No database work before readiness.
public sealed class FileCleanupWorker(FileCleanupService cleanup,ILogger<FileCleanupWorker> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  try
  {
   await Task.Delay(TimeSpan.FromSeconds(30),stoppingToken);
   while(!stoppingToken.IsCancellationRequested)
   {
    try
    {
     var result=await cleanup.SweepAsync(stoppingToken);
     if(result.Removed>0)logger.LogInformation("Unreferenced file cleanup removed {Count} files",result.Removed);
     if(result.Failed>0)logger.LogWarning("Unreferenced file cleanup could not remove {Count} files; will retry next hour",result.Failed);
    }
    catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}
    catch(Exception ex){logger.LogWarning(ex,"Unreferenced file cleanup failed; will retry next hour");}
    await Task.Delay(TimeSpan.FromHours(1),stoppingToken);
   }
  }
  catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){}
 }
}
