using MonoFlow.Infrastructure;
using MonoFlow.Application;
namespace MonoFlow.Web;
public sealed class KnowledgeEmbeddingWorker(KnowledgeVectorWorker worker,AgentToolCatalog tools,ILogger<KnowledgeEmbeddingWorker> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken token)
 {
  while(!token.IsCancellationRequested){try{await tools.WarmAsync(token);if(await worker.ProcessOneAsync(token))continue;}catch(OperationCanceledException)when(token.IsCancellationRequested){break;}catch(Exception){logger.LogWarning("Knowledge embedding pass failed; retry is bounded by its persisted job.");}try{await Task.Delay(TimeSpan.FromSeconds(5),token);}catch(OperationCanceledException){break;}}
 }
}
