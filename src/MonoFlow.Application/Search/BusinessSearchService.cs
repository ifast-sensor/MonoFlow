using MonoFlow.Domain;
namespace MonoFlow.Application;

// Query vectors are transient, never persisted in page state or model arguments.
public sealed record BusinessSearchContext(EmbeddingQuery? Vector,IReadOnlyList<Actor> Audience);
public static class BusinessSearchService
{
 public static async Task PrepareAsync(ListQuery query,IKnowledgeEmbedding? embedding,CancellationToken token=default)
 {
  query.Validate();query.BusinessSearch=new(string.IsNullOrWhiteSpace(query.Search)?null:await KnowledgeVectors.TryQueryAsync(embedding,query.Search,token),[]);
 }
 public static BusinessSearchContext Context(EmbeddingQuery? vector,IReadOnlyList<Actor> audience)=>new(vector,audience);
}
public sealed class BusinessSearchJob
{
 public Guid RequestedBy{get;set;}
 public Guid CompanyId{get;set;}public string Kind{get;set;}="";public Guid EntityId{get;set;}public long Revision{get;set;}public Guid Lease{get;set;}public string ProfileId{get;set;}="";
}
public sealed record BusinessSearchSection(string Text,bool Commercial=false);
public sealed record BusinessSearchChunk(int Ordinal,string Body,bool Commercial,float[]? Vector);
public sealed record BusinessSearchSlice(bool Prepared,BusinessSearchChunk? Next);
public partial interface IWorkspace
{
 Task<BusinessSearchJob?> ClaimBusinessSearchAsync(string profile);
 Task<IReadOnlyList<BusinessSearchSection>> BusinessSearchSourceAsync(BusinessSearchJob job);
 Task<bool> RenewBusinessSearchAsync(BusinessSearchJob job);
 Task<BusinessSearchSlice> ReadBusinessSearchSliceAsync(BusinessSearchJob job);
 Task<BusinessSearchChunk?> PrepareBusinessSearchSliceAsync(BusinessSearchJob job,IReadOnlyList<BusinessSearchChunk> chunks);
 Task<bool> FinishBusinessSearchSliceAsync(BusinessSearchJob job,BusinessSearchChunk? chunk,string error);
}
