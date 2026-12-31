using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
public sealed class BusinessSearchProjector(KnowledgeChunker chunker)
{
 public IReadOnlyList<(string Body,bool Commercial)> Build(IReadOnlyList<BusinessSearchSection> sections)=>sections
  .Where(s=>!string.IsNullOrWhiteSpace(s.Text))
  .SelectMany(s=>chunker.Split([new KnowledgeSection("business",s.Text)]).Select(c=>(c.Body,s.Commercial))).ToArray();
}
public sealed class BusinessSearchIndexWorker(IUnitOfWork database,IKnowledgeEmbedding embedding,BusinessSearchProjector projector,DocumentResourceRuntime? resources=null)
{
 readonly DocumentResourceRuntime resourceLimits=resources??new();
 public async Task<bool> ProcessOneAsync(CancellationToken token=default)
 {
  var job=await database.RunBusinessAsync(db=>db.ClaimBusinessSearchAsync(embedding.Profile.Id));if(job is null)return false;
  await DocumentJobLease.RunAsync(async workToken=>{
   using var user=DocumentWorkContext.Use(job.CompanyId,job.RequestedBy,workToken,true);
   BusinessSearchChunk? chunk=null;var error="";
   try
   {
    var progress=await database.RunBusinessAsync(db=>db.ReadBusinessSearchSliceAsync(job));chunk=progress.Next;
    if(!progress.Prepared)
    {
     var sections=await database.RunBusinessAsync(db=>db.BusinessSearchSourceAsync(job));IReadOnlyList<(string Body,bool Commercial)> projected;
     using(await resourceLimits.EnterOfficeAsync(workToken))projected=await Task.Run(()=>projector.Build(sections),workToken);
     chunk=await database.RunBusinessAsync(db=>db.PrepareBusinessSearchSliceAsync(job,projected.Select((p,i)=>new BusinessSearchChunk(i+1,p.Body,p.Commercial,null)).ToArray()));
    }
    if(chunk is not null){var vector=await KnowledgeVectors.GenerateAsync(embedding,chunk.Body,false,workToken);KnowledgeVectors.Validate(vector);chunk=chunk with{Vector=vector};}
   }
   catch(OperationCanceledException)when(workToken.IsCancellationRequested){throw;}
   catch(Exception){error=chunk is null?"projection_failed":"embedding_unavailable";}
   workToken.ThrowIfCancellationRequested();await database.RunBusinessAsync(db=>db.FinishBusinessSearchSliceAsync(job,chunk,error));
  },()=>database.RunBusinessAsync(db=>db.RenewBusinessSearchAsync(job)),token);return true;
 }
}
