using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class WorkspaceService(ICurrentUser current, IUnitOfWork database,IKnowledgeEmbedding? embedding=null,IImageOptimizer? images=null)
{
    private async Task<T> Run<T>(Func<IWorkspace, Actor, Task<T>> work)
    {
        var userId = await current.GetIdAsync();
        return await database.RunAsync(async db => { if(current is ITransactionalCurrentUser verified)await verified.ValidateWithinAsync(db); var actor = await db.ActorAsync(userId); if (!actor.Active) throw SessionErrors.Revoked(); return await work(db, actor); });
    }
    private Task<T> Query<T>(Func<IWorkspace,Actor,Task<T>> work)=>new BusinessExecutor(current,database).Query(work);
    public Task<Actor> MeAsync() => Query((_, actor) => Task.FromResult(actor));
}
