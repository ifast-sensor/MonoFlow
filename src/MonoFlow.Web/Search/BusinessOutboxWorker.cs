using MonoFlow.Application;
namespace MonoFlow.Web;
public sealed class BusinessOutboxWorker(BusinessEventProcessor processor,ILogger<BusinessOutboxWorker> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  var failures=0;
  while(!stoppingToken.IsCancellationRequested)
  {
   try{var handled=await processor.ProcessOneAsync();failures=0;if(!handled)await Task.Delay(TimeSpan.FromSeconds(3),stoppingToken);}
   catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}
   catch(Exception ex){failures++;logger.LogWarning(ex,"Business event processing failed ({ExceptionType}); retry {Attempt}",ex.GetType().Name,failures);try{await Task.Delay(TimeSpan.FromSeconds(Math.Min(60,3*failures)),stoppingToken);}catch(OperationCanceledException){break;}}
  }
 }
}
