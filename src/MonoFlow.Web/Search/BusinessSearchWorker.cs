using MonoFlow.Infrastructure;
namespace MonoFlow.Web;
public sealed class BusinessSearchWorker(BusinessSearchIndexWorker worker,ILogger<BusinessSearchWorker> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken token)
 {
  while(!token.IsCancellationRequested)
  {
   var worked=false;
   try{worked=await worker.ProcessOneAsync(token);}catch(OperationCanceledException)when(token.IsCancellationRequested){break;}catch(Exception ex){logger.LogWarning(ex,"Business search indexing pass failed.");}
   try{await Task.Delay(worked?250:5000,token);}catch(OperationCanceledException){break;}
  }
 }
}
