using MonoFlow.Domain;
namespace MonoFlow.Application;
public partial interface IWorkspace
{
 Task<KnowledgePageImage?> ReadKnowledgePageImageAsync(KnowledgeJob job,int page,string renderer,int retentionDays);
 Task<bool> StoreKnowledgePageImageAsync(KnowledgeJob job,int page,string renderer,KnowledgePageImage image,KnowledgePageCachePolicy policy);
 Task<bool> RemoveKnowledgePageImageAsync(KnowledgeJob job,int page,string renderer);
 Task<int> CleanKnowledgePageImagesAsync(KnowledgePageCachePolicy policy);
 Task<KnowledgePageCacheStatus> KnowledgePageCacheStatusAsync(Actor actor);
}
