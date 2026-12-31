using MonoFlow.Infrastructure;
namespace MonoFlow.Web;
public sealed class KnowledgePageCacheWorker(KnowledgePageImageCache cache,ILogger<KnowledgePageCacheWorker> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken token)
 {
  while(!token.IsCancellationRequested){try{await cache.CleanAsync();}catch(Exception){logger.LogWarning("Knowledge page cache maintenance was deferred.");}try{await Task.Delay(TimeSpan.FromMinutes(1),token);}catch(OperationCanceledException){break;}}
 }
}
