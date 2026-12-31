using MonoFlow.Application;
namespace MonoFlow.Infrastructure;
public sealed class KnowledgeVectorWorker(IUnitOfWork database,IKnowledgeEmbedding embedding)
{
 public async Task<bool> ProcessOneAsync(CancellationToken token=default)
 {
  // Do not enqueue work until the local runtime has passed real inference.
  if(embedding.State.State!="ready")try{await KnowledgeVectors.GenerateAsync(embedding,"检索运行检查",true,token);}catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}catch(Exception){return false;}
  token.ThrowIfCancellationRequested();var job=await database.RunBusinessAsync(db=>db.ClaimKnowledgeEmbeddingAsync(embedding.Profile));if(job is null)return false;
  await DocumentJobLease.RunAsync(async workToken=>{
   using var user=DocumentWorkContext.Use(job.CompanyId,job.RequestedBy,workToken,true);
   float[]? vector=null;var error="";
   try{vector=await KnowledgeVectors.GenerateAsync(embedding,job.Body,false,workToken);KnowledgeVectors.Validate(vector);}
   catch(OperationCanceledException)when(workToken.IsCancellationRequested){throw;}catch(Exception){error="embedding_failed";}
   workToken.ThrowIfCancellationRequested();await database.RunBusinessAsync(db=>db.FinishKnowledgeEmbeddingAsync(job,vector,error));
  },()=>database.RunBusinessAsync(db=>db.RenewKnowledgeEmbeddingAsync(job)),token);
  return true;
 }
}
