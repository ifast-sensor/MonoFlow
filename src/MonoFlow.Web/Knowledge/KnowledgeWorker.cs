using MonoFlow.Infrastructure;
namespace MonoFlow.Web;
public sealed class KnowledgeWorker(KnowledgeProcessor processor,KnowledgeIndexer indexer,ILogger<KnowledgeWorker> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  while(!stoppingToken.IsCancellationRequested){var worked=false;try{worked=await processor.ProcessOneAsync(stoppingToken);await indexer.ProcessOneAsync(stoppingToken);}catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}catch(Exception ex){logger.LogWarning(ex,"Knowledge extraction worker could not complete this pass; it will retry.");}try{await Task.Delay(worked?TimeSpan.FromMilliseconds(250):TimeSpan.FromSeconds(5),stoppingToken);}catch(OperationCanceledException){break;}}
 }
}
