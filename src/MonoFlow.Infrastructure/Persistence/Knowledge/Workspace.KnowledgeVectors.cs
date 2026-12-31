using System.Globalization;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task EnsureEmbeddingProfileAsync(EmbeddingProfile p)
 {
  await Execute("INSERT INTO embedding_profiles(id,model_hash,tokenizer_hash,pipeline,dimensions) VALUES(@Id,@ModelHash,@TokenizerHash,@Pipeline,@Dimensions) ON CONFLICT DO NOTHING",p);
  if(!await One<bool>("SELECT EXISTS(SELECT 1 FROM embedding_profiles WHERE id=@Id AND model_hash=@ModelHash AND tokenizer_hash=@TokenizerHash AND pipeline=@Pipeline AND dimensions=@Dimensions)",p))throw new RuleViolation("向量模型配置与已有 Profile 不一致。");
 }
 public async Task<KnowledgeEmbeddingJob?> ClaimKnowledgeEmbeddingAsync(EmbeddingProfile profile)
 {
  await Execute("SELECT pg_advisory_xact_lock(238711204)");
  await EnsureEmbeddingProfileAsync(profile);
  await Execute("UPDATE knowledge_embedding_jobs j SET status='cancelled',lease=NULL,lease_until=NULL,updated_at=now() FROM knowledge_chunks c,knowledge_versions v,knowledge_documents d WHERE j.profile_id=@Id AND j.chunk_id=c.id AND c.version_id=v.id AND v.document_id=d.id AND j.status IN ('queued','running') AND (d.removed_at IS NOT NULL OR d.active_version_id IS DISTINCT FROM v.id AND d.published_version_id IS DISTINCT FROM v.id)",profile);
  await Execute("UPDATE knowledge_embedding_jobs SET status='failed',error_code='lease_expired',lease=NULL,lease_until=NULL WHERE profile_id=@Id AND status='running' AND lease_until<now() AND attempts>=3",profile);
  // Add at most one new chunk per user per pass: a bulk uploader cannot fill the admission batch.
  await Execute("""
   WITH candidates AS (
    SELECT DISTINCT ON(c.company_id,k.requested_by) c.id,c.company_id,c.sha256,k.requested_by
    FROM knowledge_chunks c JOIN knowledge_jobs k ON k.version_id=c.version_id
    JOIN knowledge_versions_read v ON v.id=c.version_id JOIN knowledge_documents d ON d.id=v.document_id
    WHERE (d.active_version_id=v.id OR d.published_version_id=v.id) AND d.removed_at IS NULL
     AND NOT EXISTS(SELECT 1 FROM knowledge_embedding_jobs j WHERE j.chunk_id=c.id AND j.profile_id=@Id)
    ORDER BY c.company_id,k.requested_by,c.id
   )
   INSERT INTO knowledge_embedding_jobs(id,company_id,chunk_id,profile_id,sha256)
   SELECT gen_random_uuid(),c.company_id,c.id,@Id,c.sha256 FROM candidates c
   LEFT JOIN knowledge_user_turns t ON t.company_id=c.company_id AND t.user_id=c.requested_by
   ORDER BY coalesce(t.last_served,0),c.company_id,c.requested_by LIMIT 100 ON CONFLICT(chunk_id,profile_id) DO NOTHING
   """,profile);
  var j=await One<KnowledgeEmbeddingJob>("""
   SELECT j.*,c.body,k.requested_by FROM knowledge_embedding_jobs j
   JOIN knowledge_chunks c ON c.id=j.chunk_id JOIN knowledge_jobs k ON k.version_id=c.version_id
   JOIN knowledge_versions_read v ON v.id=c.version_id JOIN knowledge_documents d ON d.id=v.document_id
   LEFT JOIN knowledge_user_turns t ON t.company_id=j.company_id AND t.user_id=k.requested_by
   WHERE j.profile_id=@Id AND (d.active_version_id=v.id OR d.published_version_id=v.id) AND d.removed_at IS NULL
    AND j.attempts<3 AND (j.status='queued' OR j.status='running' AND j.lease_until<now())
   ORDER BY coalesce(t.last_served,0),j.updated_at,j.id LIMIT 1 FOR UPDATE OF j SKIP LOCKED
   """,profile);
  if(j is null)return null;j.Lease=Guid.NewGuid();
  await MarkDocumentUserServedAsync(j.CompanyId,j.RequestedBy);
  await Execute("UPDATE knowledge_embedding_jobs SET status='running',attempts=attempts+1,lease=@Lease,lease_until=now()+interval '3 minutes',updated_at=now() WHERE id=@Id",j);return j;
 }
 public async Task<bool> RenewKnowledgeEmbeddingAsync(KnowledgeEmbeddingJob job)=>await Execute("""
  UPDATE knowledge_embedding_jobs j SET lease_until=now()+interval '3 minutes'
  FROM knowledge_chunks c,knowledge_versions v,knowledge_documents d
  WHERE j.id=@Id AND j.company_id=@CompanyId AND j.lease=@Lease AND j.status='running' AND j.lease_until>now()
   AND j.profile_id=@ProfileId AND j.sha256=@Sha256 AND c.id=j.chunk_id AND c.sha256=j.sha256
   AND v.id=c.version_id AND d.id=v.document_id AND d.removed_at IS NULL AND (d.active_version_id=v.id OR d.published_version_id=v.id)
  """,job)==1;
 async Task MarkDocumentUserServedAsync(Guid company,Guid user)
 {
  if(user==Guid.Empty)return;
  await Execute("INSERT INTO knowledge_user_turns(company_id,user_id,last_served) VALUES(@company,@user,nextval('knowledge_schedule_turn')) ON CONFLICT(company_id,user_id) DO UPDATE SET last_served=excluded.last_served",new{company,user});

 }
 static string VectorLiteral(float[] v){KnowledgeVectors.Validate(v);return "["+string.Join(",",v.Select(x=>x.ToString("R",CultureInfo.InvariantCulture)))+"]";}
 public async Task<bool> FinishKnowledgeEmbeddingAsync(KnowledgeEmbeddingJob j,float[]? vector,string error)
 {
  await LockSalesAsync(j.CompanyId);
  var valid=await One<bool>("SELECT EXISTS(SELECT 1 FROM knowledge_embedding_jobs j JOIN knowledge_chunks c ON c.id=j.chunk_id JOIN knowledge_versions_read v ON v.id=c.version_id JOIN knowledge_documents d ON d.id=v.document_id WHERE j.id=@Id AND j.company_id=@CompanyId AND j.profile_id=@ProfileId AND j.lease=@Lease AND j.lease_until>now() AND j.status='running' AND j.sha256=c.sha256 AND c.sha256=@Sha256 AND (d.active_version_id=v.id OR d.published_version_id=v.id) AND d.removed_at IS NULL)",j);
  if(!valid)return false;
  if(vector is not null)await Execute("INSERT INTO knowledge_embeddings(chunk_id,profile_id,sha256,embedding) VALUES(@ChunkId,@ProfileId,@Sha256,CAST(@value AS vector)) ON CONFLICT(chunk_id,profile_id) DO NOTHING",new{j.ChunkId,j.ProfileId,j.Sha256,value=VectorLiteral(vector)});
  await Execute("UPDATE knowledge_embedding_jobs SET status=@state,error_code=@error,lease=NULL,lease_until=NULL,updated_at=now() WHERE id=@Id",new{j.Id,state=vector is null?"failed":"ready",error});return true;
 }
 static readonly string AuthorizedKnowledge="SELECT c.*,d.title AS document_title FROM knowledge_chunks c JOIN knowledge_versions_read v ON v.id=c.version_id JOIN knowledge_documents d ON d.id=v.document_id WHERE c.company_id=@CompanyId AND "+KnowledgeAudienceSql+" AND c.version_id=("+KnowledgeSearchVersionSql+") AND "+ProductScope;
 public async Task<KnowledgeSearchResult> HybridKnowledgeAsync(Actor a,Guid[] audience,string[] terms,Guid? product,EmbeddingQuery vector,bool customers=false)
 {
  var profileValid=await One<bool>("SELECT EXISTS(SELECT 1 FROM embedding_profiles WHERE id=@Id AND model_hash=@ModelHash AND tokenizer_hash=@TokenizerHash AND pipeline=@Pipeline AND dimensions=@Dimensions)",vector.Profile);
  if(!profileValid)return new(await SearchKnowledgeAsync(a,audience,terms,product,customers),"keyword_only");
  var args=new{a.CompanyId,customer=customers||a.IsCustomer,viewer=audience.Length==1?audience[0]:Guid.Empty,audience,patterns=terms.Select(Pattern).ToArray(),product,profile=vector.Profile.Id,value=VectorLiteral(vector.Vector)};
  var coverage=await One<KnowledgeEmbeddingStatus>("WITH authorized AS MATERIALIZED ("+AuthorizedKnowledge+") SELECT count(*) total,count(e.chunk_id) ready FROM authorized c LEFT JOIN knowledge_embeddings e ON e.chunk_id=c.id AND e.profile_id=@profile AND e.sha256=c.sha256",args);
  if(coverage is null||coverage.Ready==0)return new(await SearchKnowledgeAsync(a,audience,terms,product,customers),"keyword_only");
  var lexical="),lexical AS (SELECT id,row_number() OVER(ORDER BY body_rank,id) ranking FROM (SELECT c.id,CASE WHEN "+BodyMatches+" THEN 0 ELSE 1 END body_rank FROM authorized c WHERE "+BodyMatches+" OR c.ordinal=1 AND "+ChunkTitleMatches+") matched ORDER BY body_rank,id LIMIT 40),";
  var hits=await Query<KnowledgeChunk>("WITH authorized AS MATERIALIZED ("+AuthorizedKnowledge+lexical+" semantic AS (SELECT c.id,row_number() OVER(ORDER BY e.embedding <=> CAST(@value AS vector),c.id) ranking FROM authorized c JOIN knowledge_embeddings e ON e.chunk_id=c.id AND e.profile_id=@profile AND e.sha256=c.sha256 ORDER BY e.embedding <=> CAST(@value AS vector),c.id LIMIT 40), fused AS (SELECT id,sum(score) score FROM (SELECT id,1.0/(60+ranking) score FROM lexical UNION ALL SELECT id,1.0/(60+ranking) score FROM semantic) r GROUP BY id) SELECT c.*,d.id document_id,d.title,v.name filename,v.revision,true AS current FROM fused f JOIN knowledge_chunks c ON c.id=f.id JOIN knowledge_versions_read v ON v.id=c.version_id JOIN knowledge_documents d ON d.id=v.document_id ORDER BY f.score DESC,c.id LIMIT 10",args);
  return new(hits,coverage.Ready==coverage.Total?"hybrid":"hybrid_partial");
 }
 public async Task<KnowledgeEmbeddingStatus> KnowledgeEmbeddingStatusAsync(Actor a,string profile)=>await One<KnowledgeEmbeddingStatus>("SELECT count(*) total,count(e.chunk_id) ready,count(*) FILTER(WHERE j.status='failed') failed,count(*) FILTER(WHERE j.status='running') processing FROM knowledge_chunks c JOIN knowledge_versions_read v ON v.id=c.version_id JOIN knowledge_documents d ON d.id=v.document_id LEFT JOIN knowledge_embeddings e ON e.chunk_id=c.id AND e.profile_id=@profile AND e.sha256=c.sha256 LEFT JOIN knowledge_embedding_jobs j ON j.chunk_id=c.id AND j.profile_id=@profile WHERE (d.active_version_id=v.id OR d.published_version_id=v.id) AND d.removed_at IS NULL",new{profile})??new();
 public async Task RetryKnowledgeEmbeddingsAsync(Actor a,string profile){await Execute("UPDATE knowledge_embedding_jobs SET status='queued',attempts=0,error_code='',lease=NULL,lease_until=NULL,updated_at=now() WHERE profile_id=@profile AND status='failed'",new{a.CompanyId,profile});await Audit(a,"knowledge.embedding.retry",a.CompanyId,"{}");}
}
