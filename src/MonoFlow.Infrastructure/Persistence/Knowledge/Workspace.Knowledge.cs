using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 const string KnowledgeSelect="SELECT d.*,u.name owner_name,v.name filename,v.size,v.status,v.revision,av.revision active_revision,pv.revision published_revision,j.error_code,j.progress_page,j.progress_total,coalesce(ix.status,'') index_status FROM knowledge_documents d JOIN users u ON u.id=d.owner_id JOIN knowledge_versions_read v ON v.id=d.latest_version_id LEFT JOIN knowledge_versions_read av ON av.id=d.active_version_id AND av.company_id=d.company_id LEFT JOIN knowledge_versions_read pv ON pv.id=d.published_version_id AND pv.company_id=d.company_id JOIN knowledge_jobs j ON j.version_id=v.id LEFT JOIN knowledge_index_jobs ix ON ix.version_id=v.id ";
 public async Task<PageResult<KnowledgeDocument>> KnowledgePageAsync(Actor a,ListQuery q)
 {
  var where=" WHERE d.company_id=@CompanyId AND "+KnowledgeVisibleSql+" AND (d.title ILIKE @pattern ESCAPE '!' OR v.name ILIKE @pattern ESCAPE '!') AND (@scope='all' OR d.scope_kind=@scope) AND (@status='all' OR @status='processing' AND (v.status IN ('queued','extracting') OR ix.status IN ('queued','indexing')) OR @status='ready' AND d.active_version_id IS NOT NULL OR @status='attention' AND (v.status IN ('failed','cancelled') OR ix.status IN ('failed','cancelled')))";var filter=q as KnowledgeQuery;var select=KnowledgeSelectFor(a.IsCustomer);var args=new{a.CompanyId,viewer=a.Id,customer=a.IsCustomer,pattern=Pattern(q.Search),scope=filter?.Scope??"all",status=filter?.Status??"all",offset=(q.Page-1)*q.PageSize,q.PageSize};var total=await One<long>("SELECT count(*) FROM ("+select+where+") filtered",args);return new(await Query<KnowledgeDocument>(select+where+" ORDER BY d.updated_at DESC,d.id LIMIT @PageSize OFFSET @offset",args),total,q.Page,q.PageSize);
 }
 public async Task<KnowledgeDocument?> KnowledgeAsync(Guid company,Guid id){var d=await One<KnowledgeDocument>(KnowledgeSelect+" WHERE d.company_id=@company AND d.id=@id",new{company,id});if(d is not null)d.Products=(await Query<KnowledgeProduct>("SELECT p.id,p.code,p.name FROM knowledge_products k JOIN products p ON p.id=k.product_id AND p.company_id=k.company_id WHERE k.company_id=@company AND k.document_id=@id ORDER BY p.code",new{company,id})).ToList();return d;}
 const string VersionSelect="SELECT v.cleaned_at,v.id,v.file_id,v.company_id,v.document_id,v.revision,v.name,v.content_type,v.size,v.sha256,v.origin_json::text,v.status,v.extractor,v.created_at,j.attempts,j.error_code,j.progress_page,j.progress_total,coalesce(ix.status,'') index_status ";
 public Task<IReadOnlyList<KnowledgeVersion>> KnowledgeVersionsAsync(Guid company,Guid id)=>Query<KnowledgeVersion>(VersionSelect+" FROM knowledge_versions_read v JOIN knowledge_jobs j ON j.version_id=v.id LEFT JOIN knowledge_index_jobs ix ON ix.version_id=v.id WHERE v.company_id=@company AND v.document_id=@id ORDER BY v.revision DESC",new{company,id});
 public Task<KnowledgeVersion?> KnowledgeVersionAsync(Guid company,Guid id,bool data=false)=>ReadFile(One<KnowledgeVersion>(VersionSelect+",v.sections_json::text "+" FROM knowledge_versions_read v JOIN knowledge_jobs j ON j.version_id=v.id LEFT JOIN knowledge_index_jobs ix ON ix.version_id=v.id WHERE v.company_id=@company AND v.id=@id",new{company,id}),data);
 public async Task<Guid> AddKnowledgeAsync(Actor a,KnowledgeUpload cmd,KnowledgeVersion v)
 {
  var revision=1;if(cmd.Version==0)await Execute("INSERT INTO knowledge_documents(id,company_id,owner_id,title,latest_version_id) VALUES(@DocumentId,@CompanyId,@owner,@Title,@vid)",new{cmd.DocumentId,a.CompanyId,owner=a.Id,cmd.Title,vid=v.Id});else{revision=await One<int>("SELECT max(revision)+1 FROM knowledge_versions_read WHERE company_id=@CompanyId AND document_id=@DocumentId",new{a.CompanyId,cmd.DocumentId});await CancelKnowledgeJobs(a.CompanyId,cmd.DocumentId);Changed(await Execute("UPDATE knowledge_documents SET title=@Title,latest_version_id=@vid,version=version+1,updated_at=now() WHERE company_id=@CompanyId AND id=@DocumentId AND version=@Version",new{cmd.Title,vid=v.Id,a.CompanyId,cmd.DocumentId,cmd.Version}));}
  if(await One<int>("SELECT count(*) FROM knowledge_versions WHERE company_id=@CompanyId AND document_id=@DocumentId AND cleaned_at IS NULL",new{a.CompanyId,cmd.DocumentId})>=50)throw new RuleViolation("每份资料最多保留 50 个原件版本。");var fileId=await fileService.UploadAsync(a,v.Name,v.ContentType,v.Data,v.Sha256);await Execute("INSERT INTO knowledge_versions(id,company_id,document_id,revision,file_id,origin_json) VALUES(@Id,@CompanyId,@DocumentId,@revision,@fileId,@OriginJson::jsonb); INSERT INTO knowledge_jobs(id,company_id,version_id,requested_by) VALUES(@job,@CompanyId,@Id,@requested)",new{v.Id,fileId,a.CompanyId,cmd.DocumentId,revision,v.OriginJson,requested=a.Id,job=Guid.NewGuid()});await Audit(a,"knowledge.upload",cmd.DocumentId,"{\"contentRecorded\":true}");return cmd.DocumentId;
 }
 async Task CancelKnowledgeJobs(Guid company,Guid id)
 {
  await Execute("UPDATE knowledge_index_jobs j SET status='cancelled',lease=NULL,lease_until=NULL FROM knowledge_versions_read v WHERE j.version_id=v.id AND v.company_id=@company AND v.document_id=@id AND j.status IN ('queued','indexing')",new{company,id});
  await Execute("UPDATE knowledge_jobs j SET status='cancelled',lease=NULL,lease_until=NULL,updated_at=now() FROM knowledge_versions_read v WHERE j.version_id=v.id AND v.company_id=@company AND v.document_id=@id AND j.status IN ('queued','extracting'); UPDATE knowledge_versions SET status='cancelled' WHERE company_id=@company AND document_id=@id AND status IN ('queued','extracting')",new{company,id});
 }
 public async Task ChangeKnowledgeAsync(Actor a,KnowledgeDocument d,string action,string value)
 {
  if(action=="index-retry")await Execute("UPDATE knowledge_index_jobs SET status='queued',attempts=0,error_code='',lease=NULL,lease_until=NULL WHERE version_id=@LatestVersionId AND company_id=@CompanyId",new{d.LatestVersionId,a.CompanyId});
  if(action is "cancel" or "remove")await CancelKnowledgeJobs(a.CompanyId,d.Id);
  if(action=="retry"){
   await Execute("DELETE FROM knowledge_extraction_pages p USING knowledge_jobs j WHERE p.job_id=j.id AND j.version_id=@LatestVersionId AND j.company_id=@CompanyId AND p.needs_review",new{d.LatestVersionId,a.CompanyId});
   await Execute("UPDATE knowledge_jobs SET status='queued',attempts=0,error_code='',enqueued_at=clock_timestamp(),lease=NULL,lease_until=NULL,updated_at=now(),progress_page=(SELECT count(*) FROM knowledge_extraction_pages p WHERE p.job_id=knowledge_jobs.id AND p.generation=knowledge_jobs.generation) WHERE company_id=@CompanyId AND version_id=@LatestVersionId; UPDATE knowledge_versions SET status='queued' WHERE company_id=@CompanyId AND id=@LatestVersionId",new{a.CompanyId,d.LatestVersionId});
  }
  Changed(await Execute("UPDATE knowledge_documents SET removal_reason=CASE WHEN @action='remove' THEN @value ELSE removal_reason END,removed_at=CASE WHEN @action='remove' THEN now() ELSE removed_at END,version=version+1,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{action,value,a.CompanyId,d.Id,d.Version}));await Audit(a,"knowledge."+action,d.Id,JsonSerializer.Serialize(new{reasonRecorded=action=="remove",visibility=(string?)null}));
 }
 public async Task<KnowledgeJob?> ClaimKnowledgeAsync()
 {
  // Serialize only the short scheduling transaction, including concurrent worker instances.
  await Execute("SELECT pg_advisory_xact_lock(238711204)");
  await Execute("UPDATE knowledge_jobs SET status='failed',error_code='lease_expired',lease=NULL,lease_until=NULL WHERE status='extracting' AND lease_until<now() AND attempts>=3; UPDATE knowledge_versions v SET status='failed' FROM knowledge_jobs j WHERE j.version_id=v.id AND j.status='failed' AND v.status='extracting'");
  var job=await ReadFile(One<KnowledgeJob>("""
   WITH heads AS (
    SELECT DISTINCT ON(j.company_id,j.requested_by) j.id,j.company_id,j.requested_by,j.enqueued_at,j.status,j.lease_until
    FROM knowledge_jobs j JOIN knowledge_versions_read v ON v.id=j.version_id JOIN knowledge_documents d ON d.id=v.document_id
    LEFT JOIN knowledge_index_jobs ix ON ix.version_id=v.id
    WHERE d.removed_at IS NULL AND d.latest_version_id=v.id AND
     ((j.status IN ('queued','extracting') AND j.attempts<3) OR (j.status='extracted' AND ix.status IN ('queued','indexing')))
    ORDER BY j.company_id,j.requested_by,j.enqueued_at,j.id
   )
   SELECT j.id,j.company_id,j.requested_by,j.version_id,j.generation,j.extraction_profile,v.name,v.file_id,v.sha256
   FROM heads h JOIN knowledge_jobs j ON j.id=h.id JOIN knowledge_versions_read v ON v.id=j.version_id
   LEFT JOIN knowledge_user_turns t ON t.company_id=h.company_id AND t.user_id=h.requested_by
   WHERE h.status='queued' OR (h.status='extracting' AND h.lease_until<now())
   ORDER BY coalesce(t.last_served,0),h.enqueued_at,h.id LIMIT 1 FOR UPDATE OF j
   """));
  if(job is null)return null;job.Lease=Guid.NewGuid();
  await Execute("INSERT INTO knowledge_user_turns(company_id,user_id,last_served) VALUES(@CompanyId,@RequestedBy,nextval('knowledge_schedule_turn')) ON CONFLICT(company_id,user_id) DO UPDATE SET last_served=excluded.last_served",job);
  await Execute("UPDATE knowledge_jobs SET status='extracting',attempts=attempts+1,lease=@Lease,lease_until=now()+interval '2 minutes',updated_at=now() WHERE id=@Id; UPDATE knowledge_versions SET status='extracting' WHERE id=@VersionId",job);return job;
 }
 public async Task<bool> ProgressKnowledgeAsync(KnowledgeJob job,KnowledgeExtractionProgress p)
 {
  if(p.Page<0||p.Total<1||p.Page>p.Total||p.Total>100)throw new RuleViolation("extraction_limit");
  return await Execute("UPDATE knowledge_jobs j SET progress_page=@page,progress_total=@total FROM knowledge_versions_read v,knowledge_documents d WHERE j.id=@Id AND j.company_id=@CompanyId AND j.lease=@Lease AND j.status='extracting' AND j.lease_until>now() AND v.id=j.version_id AND d.id=v.document_id AND d.latest_version_id=v.id AND d.removed_at IS NULL",new{job.Id,job.CompanyId,job.Lease,page=p.Page,total=p.Total})==1;
 }
 public async Task<bool> FinishKnowledgeAsync(KnowledgeJob job,KnowledgeExtraction? result,string error)
 {
  await LockSalesAsync(job.CompanyId);
  // 有可读文字就先发布可读部分；只有整份都没有可读文字时才保持失败。
  var clean=result?.Sections.Where(s=>s.Ocr?.NeedsReview!=true&&!string.IsNullOrWhiteSpace(s.Text)).ToArray()??[];
  var status=result is null||clean.Length==0?"failed":"extracted";var warning=result?.NeedsReview==true?"ocr_review":error;
  var updated=await Execute("UPDATE knowledge_jobs j SET status=@status,error_code=@error,lease=NULL,lease_until=NULL,updated_at=now() FROM knowledge_versions_read v,knowledge_documents d WHERE j.id=@Id AND j.company_id=@CompanyId AND j.lease=@Lease AND j.status='extracting' AND j.lease_until>now() AND v.id=j.version_id AND d.id=v.document_id AND d.latest_version_id=v.id AND d.removed_at IS NULL",new{job.Id,job.CompanyId,job.Lease,status,error=warning});if(updated!=1)return false;
  await Execute("UPDATE knowledge_versions SET status=@status,extractor=@extractor,sections_json=CAST(@sections AS jsonb) WHERE id=@VersionId AND company_id=@CompanyId",new{status,extractor=result?.Extractor??"",sections=JsonSerializer.Serialize(result?.Sections??[]),job.VersionId,job.CompanyId});if(clean.Length>0)await Execute("INSERT INTO knowledge_index_jobs(id,company_id,version_id) VALUES(@id,@company,@version) ON CONFLICT(version_id) DO UPDATE SET status='queued',attempts=0,lease=NULL,lease_until=NULL,error_code=''",new{id=Guid.NewGuid(),company=job.CompanyId,version=job.VersionId});return true;
 }
}
