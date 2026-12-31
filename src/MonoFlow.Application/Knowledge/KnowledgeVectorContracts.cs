using MonoFlow.Domain;
using Microsoft.Extensions.AI;
namespace MonoFlow.Application;
public interface IKnowledgeEmbedding
{
 EmbeddingProfile Profile{get;}
 EmbeddingRuntimeState State{get;}
 Task<float[]> EncodeAsync(string text,bool query,CancellationToken token=default);
}
public partial interface IWorkspace
{
 Task EnsureEmbeddingProfileAsync(EmbeddingProfile profile);
 Task<KnowledgeEmbeddingJob?> ClaimKnowledgeEmbeddingAsync(EmbeddingProfile profile);
 Task<bool> FinishKnowledgeEmbeddingAsync(KnowledgeEmbeddingJob job,float[]? vector,string error);
 Task<bool> RenewKnowledgeEmbeddingAsync(KnowledgeEmbeddingJob job);
 Task<KnowledgeSearchResult> HybridKnowledgeAsync(Actor actor,Guid[] audience,string[] terms,Guid? product,EmbeddingQuery vector,bool customers=false);
 Task<KnowledgeEmbeddingStatus> KnowledgeEmbeddingStatusAsync(Actor actor,string profile);
 Task RetryKnowledgeEmbeddingsAsync(Actor actor,string profile);
}
public static class KnowledgeVectors
{
 public static async Task<float[]> GenerateAsync(IKnowledgeEmbedding embedding,string text,bool query,CancellationToken token=default)
 {
  if(embedding is not IEmbeddingGenerator<string,Embedding<float>> generator)return await embedding.EncodeAsync(text,query,token);
  var values=await generator.GenerateAsync([text],new(){Dimensions=512,AdditionalProperties=new(){["query"]=query}},token);return values.Single().Vector.ToArray();
 }

 public static void Validate(float[] vector){if(vector.Length!=512||vector.Any(v=>!float.IsFinite(v))||Math.Abs(vector.Sum(v=>(double)v*v)-1)>0.01)throw new RuleViolation("知识向量无效。");}
 public static async Task<EmbeddingQuery?> TryQueryAsync(IKnowledgeEmbedding? embedding,string query,CancellationToken token=default)
 {
  if(embedding is null)return null;
  try{using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(25));var vector=await GenerateAsync(embedding,query,true,timeout.Token);Validate(vector);return new(embedding.Profile,vector);}
  catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}
  catch(Exception){return null;}
 }
}
