using MonoFlow.Domain;
namespace MonoFlow.Application;
public interface IKnowledgePdfExtractor { KnowledgeExtraction Extract(byte[] bytes); KnowledgeExtraction ExtractFile(string name,byte[] bytes,Action<KnowledgeExtractionProgress>? progress=null)=>Extract(bytes); }
public interface IKnowledgeExtractor { KnowledgeExtraction Extract(string name,byte[] bytes); KnowledgeExtraction Extract(string name,byte[] bytes,Action<KnowledgeExtractionProgress> progress)=>Extract(name,bytes); }
// 可见资料里有多少已进入检索、有多少还在处理或需要处理，用于 0 命中时解释差异。
public sealed record KnowledgeSearchScope(int Visible=0,int Searchable=0,int Processing=0,int Attention=0){public int Unsearchable=>Math.Max(0,Visible-Searchable);}
// 历史引用一次性核验；不再让每个引用各自查版本、资料和片段。
public sealed class KnowledgeHistoryFact
{
 public Guid ChunkId{get;set;} public Guid VersionId{get;set;} public string Sha256{get;set;}="";
 public bool VersionFound{get;set;} public bool DocumentFound{get;set;}
 public Guid? DocumentCompanyId{get;set;} public Guid? DocumentOwnerId{get;set;} public string? DocumentVisibility{get;set;} public Guid? PublishedVersionId{get;set;} public DateTimeOffset? RemovedAt{get;set;}
 public bool ChunkVisible{get;set;} public bool ChunkMatches{get;set;}
}
public partial interface IWorkspace
{
 Task<IReadOnlyList<KnowledgeHistoryFact>> KnowledgeHistoryAsync(Actor actor,IReadOnlyList<KnowledgeReference> references);
 Task<IReadOnlyList<KnowledgeDocument>> KnowledgeDocumentsHistoryAsync(Guid company,IReadOnlyList<Guid> ids);
 Task SetKnowledgeScopeAsync(Actor actor,KnowledgeDocument document,KnowledgeScope scope);
 Task<KnowledgeIndexJob?> ClaimKnowledgeIndexAsync();
 Task<bool> RenewKnowledgeIndexAsync(KnowledgeIndexJob job);
 Task<bool> FinishKnowledgeIndexAsync(KnowledgeIndexJob job,IReadOnlyList<KnowledgeChunk>? chunks,string error);
 Task<IReadOnlyList<KnowledgeChunk>> SearchKnowledgeAsync(Actor actor,Guid[] audience,string[] terms,Guid? product,bool customers=false);
 Task<KnowledgeSearchScope> KnowledgeSearchScopeAsync(Actor actor,Guid[] audience,Guid? product,bool customers=false);
 Task<KnowledgeChunk?> KnowledgeChunkAsync(Actor actor,Guid id);
 Task<PageResult<KnowledgeDocument>> KnowledgePageAsync(Actor actor,ListQuery query);
 Task<PageResult<KnowledgeDocument>> ProductKnowledgePageAsync(Actor actor,Guid product,ListQuery query,string mode);
 Task<KnowledgeDocument?> KnowledgeAsync(Guid company,Guid id);
 Task<IReadOnlyList<KnowledgeVersion>> KnowledgeVersionsAsync(Guid company,Guid id);
 Task<KnowledgeVersion?> KnowledgeVersionAsync(Guid company,Guid id,bool data=false);
 Task<Guid> AddKnowledgeAsync(Actor actor,KnowledgeUpload command,KnowledgeVersion version);
 Task ChangeKnowledgeAccessAsync(Actor actor,KnowledgeDocument document,string visibility,Guid? publishedVersion,string action);
 Task ChangeKnowledgeAsync(Actor actor,KnowledgeDocument doc,string action,string value);
 Task<bool> ProgressKnowledgeAsync(KnowledgeJob job,KnowledgeExtractionProgress progress);
 Task<KnowledgePageCheckpoint> PrepareKnowledgePagesAsync(KnowledgeJob job,string profile);
 Task<bool> SaveKnowledgePageAsync(KnowledgeJob job,KnowledgePageResult page);
 Task<bool> FinishKnowledgeSliceAsync(KnowledgeJob job,KnowledgeSliceResult slice);
 Task<bool> RenewKnowledgeProcessingAsync(KnowledgeJob job);
 Task<bool> KnowledgeLeaseCurrentAsync(KnowledgeJob job);
 Task<KnowledgeJob?> ClaimKnowledgeAsync();
 Task<bool> FinishKnowledgeAsync(KnowledgeJob job,KnowledgeExtraction? result,string error);
}

public interface IKnowledgeSlicedExtractor
{
 Task<KnowledgeSliceResult> ExtractSliceAsync(KnowledgeJob job,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>ExtractSliceAsync(job.Name,job.Data,startPage,page,token);
 Task<KnowledgeSliceResult> ExtractConversationSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>ExtractSliceAsync(name,bytes,startPage,page,token);
 string PageProfile{get;}
 bool CanSlice(string name);
 Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token);
}
