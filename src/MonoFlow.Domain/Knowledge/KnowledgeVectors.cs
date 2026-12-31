namespace MonoFlow.Domain;
public sealed record EmbeddingProfile(string Id,string ModelHash,string TokenizerHash,string Pipeline,int Dimensions=512);
public sealed record EmbeddingQuery(EmbeddingProfile Profile,float[] Vector);
public sealed record KnowledgeSearchResult(IReadOnlyList<KnowledgeChunk> Items,string Mode);
public sealed class KnowledgeEmbeddingJob
{
 public Guid RequestedBy{get;set;}
 public Guid Id{get;set;} public Guid CompanyId{get;set;} public Guid ChunkId{get;set;} public Guid Lease{get;set;} public string ProfileId{get;set;}=""; public string Body{get;set;}=""; public string Sha256{get;set;}="";
}
public sealed record EmbeddingRuntimeState(string State,string Profile,int Dimensions,string Error);
public sealed class KnowledgeEmbeddingStatus
{
 public long Total{get;set;} public long Ready{get;set;} public long Failed{get;set;} public long Processing{get;set;}
}
