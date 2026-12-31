using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 const string CurrentKnowledgeLease=" FROM knowledge_jobs j JOIN knowledge_versions_read v ON v.id=j.version_id JOIN knowledge_documents d ON d.id=v.document_id WHERE j.id=@Id AND j.company_id=@CompanyId AND j.lease=@Lease AND j.status='extracting' AND j.lease_until>now() AND d.latest_version_id=v.id AND d.removed_at IS NULL";
 public async Task<bool> RenewKnowledgeProcessingAsync(KnowledgeJob job)=>await Execute("UPDATE knowledge_jobs j SET lease_until=now()+interval '2 minutes' FROM knowledge_versions v,knowledge_documents d WHERE j.id=@Id AND j.company_id=@CompanyId AND j.lease=@Lease AND j.status='extracting' AND j.lease_until>now() AND v.id=j.version_id AND d.id=v.document_id AND d.latest_version_id=v.id AND d.removed_at IS NULL",job)==1;
 public Task<bool> KnowledgeLeaseCurrentAsync(KnowledgeJob job)=>One<bool>("SELECT EXISTS(SELECT 1"+CurrentKnowledgeLease+")",job);
 public async Task<KnowledgePageCheckpoint> PrepareKnowledgePagesAsync(KnowledgeJob job,string profile)
 {
  if(profile.Length is <1 or >500)throw new RuleViolation("invalid_structure");
  var current=await One<KnowledgeJob>("SELECT j.generation,j.extraction_profile"+CurrentKnowledgeLease+" FOR UPDATE OF j",job)??throw new RuleViolation("lease_expired");
  job.Generation=current.Generation;job.ExtractionProfile=profile;
  if(current.ExtractionProfile!=profile){job.Generation++;await Execute("DELETE FROM knowledge_extraction_pages WHERE job_id=@Id; UPDATE knowledge_jobs SET generation=@Generation,extraction_profile=@ExtractionProfile,progress_page=0,progress_total=0 WHERE id=@Id",job);}
  var rows=await PageRows(job);return new(rows.FirstOrDefault()?.Total??0,rows.Count,rows.Any(r=>r.NeedsReview));
 }
 public async Task<bool> SaveKnowledgePageAsync(KnowledgeJob job,KnowledgePageResult p)
 {
  if(p.Page<1||p.Total<p.Page||p.Total>100||p.Sections.Count>1||p.Sections.Any(s=>s.Text.Length>200000||s.Text.Contains('\0')))throw new RuleViolation("extraction_limit");
  var current=await One<KnowledgeJob>("SELECT j.generation,j.extraction_profile"+CurrentKnowledgeLease+" FOR UPDATE OF j",job);
  if(current is null||current.Generation!=job.Generation||current.ExtractionProfile!=job.ExtractionProfile)return false;
  var rows=await PageRows(job);if(p.Page!=rows.Count+1||rows.Any(r=>r.Total!=p.Total))throw new RuleViolation("invalid_structure");
  if(rows.Sum(r=>Sections(r).Sum(s=>s.Text.Length))+p.Sections.Sum(s=>s.Text.Length)>200000)throw new RuleViolation("extraction_limit");
  await Execute("INSERT INTO knowledge_extraction_pages(job_id,generation,page,total,sections_json,needs_review) VALUES(@Id,@Generation,@Page,@Total,CAST(@json AS jsonb),@review); UPDATE knowledge_jobs SET progress_page=@Page,progress_total=@Total WHERE id=@Id",new{job.Id,job.Generation,p.Page,p.Total,json=JsonSerializer.Serialize(p.Sections),review=p.Sections.Any(s=>s.Ocr?.NeedsReview==true)});return true;
 }
 public async Task<bool> FinishKnowledgeSliceAsync(KnowledgeJob job,KnowledgeSliceResult slice)
 {
  await LockSalesAsync(job.CompanyId);
  var current=await One<KnowledgeJob>("SELECT j.generation,j.extraction_profile"+CurrentKnowledgeLease+" FOR UPDATE OF j",job);
  if(current is null||current.Generation!=job.Generation||current.ExtractionProfile!=job.ExtractionProfile)return false;
  var rows=await PageRows(job);if(rows.Count==0||rows.Count!=slice.LastPage||rows.Any(r=>r.Total!=slice.Total)||rows.Where((r,i)=>r.Page!=i+1).Any())throw new RuleViolation("invalid_structure");
  var sections=rows.SelectMany(Sections).ToArray();var review=rows.Any(r=>r.NeedsReview);
  if(rows.Count==slice.Total){if(sections.Length==0)return await FinishKnowledgeAsync(job,null,"empty_text");return await FinishKnowledgeAsync(job,new(job.ExtractionProfile,sections,review),review?"ocr_review":"");}
  await Execute("UPDATE knowledge_jobs SET status='queued',attempts=0,lease=NULL,lease_until=NULL,error_code='',updated_at=now() WHERE id=@Id; UPDATE knowledge_versions SET status='queued' WHERE id=@VersionId",job);return true;
 }
 Task<IReadOnlyList<KnowledgePageRow>> PageRows(KnowledgeJob job)=>Query<KnowledgePageRow>("SELECT page,total,sections_json::text,needs_review FROM knowledge_extraction_pages WHERE job_id=@Id AND generation=@Generation ORDER BY page",job);
 static IReadOnlyList<KnowledgeSection> Sections(KnowledgePageRow row)=>JsonSerializer.Deserialize<List<KnowledgeSection>>(row.SectionsJson)??[];
 sealed class KnowledgePageRow{public int Page{get;set;}public int Total{get;set;}public string SectionsJson{get;set;}="[]";public bool NeedsReview{get;set;}}
}
