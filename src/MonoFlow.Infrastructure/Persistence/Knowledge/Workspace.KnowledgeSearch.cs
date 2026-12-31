using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task SetKnowledgeScopeAsync(Actor a,KnowledgeDocument d,KnowledgeScope scope)
 {Changed(await Execute("UPDATE knowledge_documents SET scope_kind=@Kind,version=version+1,updated_at=now() WHERE id=@Id AND company_id=@CompanyId AND version=@Version",new{scope.Kind,d.Id,a.CompanyId,d.Version}));await Execute("DELETE FROM knowledge_products WHERE company_id=@CompanyId AND document_id=@Id",new{a.CompanyId,d.Id});foreach(var id in scope.Products)await Execute("INSERT INTO knowledge_products VALUES(@CompanyId,@Id,@product)",new{a.CompanyId,d.Id,product=id});await Audit(a,"knowledge.scope",d.Id,"{}");}
 public async Task<KnowledgeIndexJob?> ClaimKnowledgeIndexAsync()
 {
  await Execute("SELECT pg_advisory_xact_lock(238711204)");
  await Execute("UPDATE knowledge_index_jobs SET status='failed',error_code='lease_expired',lease=NULL,lease_until=NULL WHERE status='indexing' AND lease_until<now() AND attempts>=3");
  var job=await One<KnowledgeIndexJob>("""
   SELECT j.id,j.company_id,j.version_id,v.document_id,v.sections_json::text,k.requested_by FROM knowledge_index_jobs j
   JOIN knowledge_versions_read v ON v.id=j.version_id JOIN knowledge_documents d ON d.id=v.document_id
   JOIN knowledge_jobs k ON k.version_id=v.id LEFT JOIN knowledge_user_turns t ON t.company_id=j.company_id AND t.user_id=k.requested_by
   WHERE d.removed_at IS NULL AND d.latest_version_id=v.id AND v.status='extracted'
    AND (j.status='queued' OR j.status='indexing' AND j.lease_until<now()) AND j.attempts<3
   ORDER BY coalesce(t.last_served,0),j.updated_at,j.id LIMIT 1 FOR UPDATE OF j SKIP LOCKED
   """);
  if(job is null)return null;job.Lease=Guid.NewGuid();await MarkDocumentUserServedAsync(job.CompanyId,job.RequestedBy);
  await Execute("UPDATE knowledge_index_jobs SET status='indexing',attempts=attempts+1,lease=@Lease,lease_until=now()+interval '2 minutes' WHERE id=@Id",job);return job;
 }
 public async Task<bool> RenewKnowledgeIndexAsync(KnowledgeIndexJob job)=>await Execute("UPDATE knowledge_index_jobs j SET lease_until=now()+interval '2 minutes' FROM knowledge_versions v,knowledge_documents d WHERE j.id=@Id AND j.company_id=@CompanyId AND j.lease=@Lease AND j.status='indexing' AND j.lease_until>now() AND v.id=j.version_id AND d.id=v.document_id AND d.latest_version_id=v.id AND d.removed_at IS NULL",job)==1;

 public async Task<bool> FinishKnowledgeIndexAsync(KnowledgeIndexJob job,IReadOnlyList<KnowledgeChunk>? chunks,string error)
 {
  // Serialize publication with uploads, scope changes and removal. No tokenization runs in this transaction.
  await LockSalesAsync(job.CompanyId);var valid=await One<bool>("SELECT EXISTS(SELECT 1 FROM knowledge_index_jobs j JOIN knowledge_versions_read v ON v.id=j.version_id JOIN knowledge_documents d ON d.id=v.document_id WHERE j.id=@Id AND j.company_id=@CompanyId AND j.lease=@Lease AND j.lease_until>now() AND j.status='indexing' AND d.latest_version_id=v.id AND d.removed_at IS NULL)",job);if(!valid)return false;
  if(chunks is not null){if(chunks.Count is <1 or >3000)throw new RuleViolation("检索分块无效。");foreach(var c in chunks)await Execute("INSERT INTO knowledge_chunks(id,company_id,version_id,ordinal,location,body,sha256,rule,token_count) VALUES(@Id,@company,@version,@Ordinal,@Location,@Body,@Sha256,@Rule,@TokenCount)",new{c.Id,company=job.CompanyId,version=job.VersionId,c.Ordinal,c.Location,c.Body,c.Sha256,c.Rule,c.TokenCount});await Execute("UPDATE knowledge_documents SET active_version_id=@VersionId WHERE id=@DocumentId AND company_id=@CompanyId",job);}
  await Execute("UPDATE knowledge_index_jobs SET status=@status,error_code=@error,lease=NULL,lease_until=NULL,updated_at=now() WHERE id=@Id",new{job.Id,status=chunks is null?"failed":"ready",error});return true;
 }
 const string ChunkSelect="SELECT c.*,d.id document_id,d.title,v.name filename,v.revision,(d.active_version_id=v.id) AS current FROM knowledge_chunks c JOIN knowledge_versions_read v ON v.id=c.version_id JOIN knowledge_documents d ON d.id=v.document_id ";
 // 关键词命中要求同一块正文包含全部词；标题命中按首块返回，解决“用资料名查不到”。
 const string BodyMatches="NOT EXISTS(SELECT 1 FROM unnest(@patterns) pattern WHERE c.body NOT ILIKE pattern ESCAPE '!')";
 const string DocumentTitleMatches="NOT EXISTS(SELECT 1 FROM unnest(@patterns) pattern WHERE d.title NOT ILIKE pattern ESCAPE '!')";
 const string ChunkTitleMatches="NOT EXISTS(SELECT 1 FROM unnest(@patterns) pattern WHERE c.document_title NOT ILIKE pattern ESCAPE '!')";
 const string ProductScope="(CAST(@product AS uuid) IS NULL OR d.scope_kind='general' OR d.scope_kind='products' AND EXISTS(SELECT 1 FROM knowledge_products p WHERE p.company_id=d.company_id AND p.document_id=d.id AND p.product_id=@product))";
 public Task<IReadOnlyList<KnowledgeChunk>> SearchKnowledgeAsync(Actor a,Guid[] audience,string[] terms,Guid? product,bool customers=false)=>Query<KnowledgeChunk>(ChunkSelect+" WHERE c.company_id=@CompanyId AND "+KnowledgeAudienceSql+" AND c.version_id=("+KnowledgeSearchVersionSql+") AND "+ProductScope+" AND ("+BodyMatches+" OR c.ordinal=1 AND "+DocumentTitleMatches+") ORDER BY "+BodyMatches+" DESC,v.created_at DESC,d.id,c.ordinal LIMIT 10",new{a.CompanyId,customer=customers||a.IsCustomer,viewer=audience.Length==1?audience[0]:Guid.Empty,audience,patterns=terms.Select(Pattern).ToArray(),product});
 // 可见与可检索是两道门；0 命中时用同一套可见性和型号范围统计，告诉模型差在哪。
 public async Task<KnowledgeSearchScope> KnowledgeSearchScopeAsync(Actor a,Guid[] audience,Guid? product,bool customers=false)=>(await One<KnowledgeSearchScope>("""
  WITH visible AS (
   SELECT d.id,d.active_version_id,
    (v.status IN ('queued','extracting') OR ix.status IN ('queued','indexing')) processing,
    (v.status IN ('failed','cancelled') OR ix.status IN ('failed','cancelled')) attention
   FROM knowledge_documents d
   JOIN knowledge_versions_read v ON v.id=d.latest_version_id
   LEFT JOIN knowledge_index_jobs ix ON ix.version_id=v.id
   WHERE d.company_id=@CompanyId AND
  """+" "+KnowledgeAudienceSql+" AND "+ProductScope+"""
  )
  SELECT count(*)::int visible,
   count(*) FILTER (WHERE active_version_id IS NOT NULL)::int searchable,
   count(*) FILTER (WHERE active_version_id IS NULL AND processing)::int processing,
   count(*) FILTER (WHERE active_version_id IS NULL AND attention)::int attention
  FROM visible
  """,new{a.CompanyId,customer=customers||a.IsCustomer,viewer=audience.Length==1?audience[0]:Guid.Empty,audience,product}))??new();
 public Task<KnowledgeChunk?> KnowledgeChunkAsync(Actor a,Guid id)=>One<KnowledgeChunk>(ChunkSelect+" WHERE c.id=@id AND c.company_id=@CompanyId AND "+KnowledgeVisibleSql+" AND (NOT @customer OR d.published_version_id=c.version_id)",new{id,a.CompanyId,viewer=a.Id,customer=a.IsCustomer});
 // 历史视图一次核验全部引用：版本、资料、片段和当前可见性在同一查询里完成。
 public Task<IReadOnlyList<KnowledgeHistoryFact>> KnowledgeHistoryAsync(Actor a,IReadOnlyList<KnowledgeReference> references)=>Query<KnowledgeHistoryFact>("""
  SELECT r.chunk_id,r.version_id,r.sha256,
   (v.id IS NOT NULL) AS version_found,
   (d.id IS NOT NULL) AS document_found,
   d.company_id AS document_company_id,d.owner_id AS document_owner_id,d.visibility AS document_visibility,d.published_version_id,d.removed_at,
   COALESCE(c.id IS NOT NULL AND d.removed_at IS NULL AND (CASE WHEN @customer THEN d.visibility='customer' AND d.published_version_id IS NOT NULL ELSE d.owner_id=@viewer OR d.visibility IN ('shared','customer') END) AND (NOT @customer OR d.published_version_id=c.version_id),false) AS chunk_visible,
   COALESCE(c.version_id=r.version_id AND c.sha256=r.sha256,false) AS chunk_matches
  FROM unnest(@chunkIds::uuid[],@versionIds::uuid[],@hashes::text[]) AS r(chunk_id,version_id,sha256)
  LEFT JOIN knowledge_versions_read v ON v.company_id=@CompanyId AND v.id=r.version_id
  LEFT JOIN knowledge_documents d ON d.company_id=@CompanyId AND d.id=v.document_id
  LEFT JOIN knowledge_chunks c ON c.company_id=@CompanyId AND c.id=r.chunk_id
  """,new{a.CompanyId,customer=a.IsCustomer,viewer=a.Id,chunkIds=references.Select(x=>x.ChunkId).ToArray(),versionIds=references.Select(x=>x.VersionId).ToArray(),hashes=references.Select(x=>x.Sha256).ToArray()});
 public Task<IReadOnlyList<KnowledgeDocument>> KnowledgeDocumentsHistoryAsync(Guid company,IReadOnlyList<Guid> ids)=>Query<KnowledgeDocument>("SELECT d.id,d.company_id,d.owner_id,d.visibility,d.published_version_id,d.removed_at FROM knowledge_documents d WHERE d.company_id=@company AND d.id=ANY(@ids)",new{company,ids=ids.ToArray()});
}
