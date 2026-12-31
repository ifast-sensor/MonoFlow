using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 const string ImageKey="company_id=@CompanyId AND version_id=@VersionId AND renderer=@renderer AND page=@page";
 const string ImageInUse="EXISTS(SELECT 1 FROM knowledge_jobs j WHERE j.version_id=c.version_id AND j.status='extracting' AND j.lease_until>now())";
 // Coordinate eviction with claims so a newly started lease cannot be missed by cleanup.
 Task<int> LockPageCache()=>Execute("SELECT pg_advisory_xact_lock(238711204); SELECT pg_advisory_xact_lock(238711205)");
 async Task<bool> ImageLease(KnowledgeJob job)=>await One<Guid?>("SELECT j.id"+CurrentKnowledgeLease+" AND j.version_id=@VersionId AND v.sha256=@Sha256 FOR UPDATE OF j",job) is not null;
 public async Task<KnowledgePageImage?> ReadKnowledgePageImageAsync(KnowledgeJob job,int page,string renderer,int retentionDays)
 {
  await LockPageCache();if(!await ImageLease(job))return null;
  await Execute("DELETE FROM knowledge_page_images WHERE "+ImageKey+" AND last_used_at<now()-(@retentionDays*interval '1 day')",new{job.CompanyId,job.VersionId,page,renderer,retentionDays});
  return await One<KnowledgePageImage>("UPDATE knowledge_page_images SET last_used_at=now(),hits=hits+1 WHERE "+ImageKey+" AND source_sha256=@Sha256 RETURNING data,sha256",new{job.CompanyId,job.VersionId,job.Sha256,page,renderer});
 }
 public async Task<bool> RemoveKnowledgePageImageAsync(KnowledgeJob job,int page,string renderer)
 {await LockPageCache();if(!await ImageLease(job))return false;return await Execute("DELETE FROM knowledge_page_images WHERE "+ImageKey,new{job.CompanyId,job.VersionId,page,renderer})>0;}
 public async Task<bool> StoreKnowledgePageImageAsync(KnowledgeJob job,int page,string renderer,KnowledgePageImage image,KnowledgePageCachePolicy policy)
 {
  policy.Validate();if(!policy.Enabled||image.Data.Length>Math.Min(policy.MaximumBytes,33554432)||image.Data.Length==0)return false;
  if(page is <1 or >100||renderer.Length is <1 or >200)throw new RuleViolation("invalid_structure");
  await LockPageCache();if(!await ImageLease(job))return false;
  if(await One<bool>("SELECT EXISTS(SELECT 1 FROM knowledge_page_images WHERE "+ImageKey+")",new{job.CompanyId,job.VersionId,page,renderer}))return true;
  await CleanImages(policy,image.Data.Length,1);
  var status=await One<KnowledgePageCacheStatus>("SELECT count(*) pages,coalesce(sum(size),0)::bigint bytes FROM knowledge_page_images",null);
  if(status!.Bytes+image.Data.Length>policy.MaximumBytes||status.Pages+1>policy.MaximumPages)return false;
  await Execute("INSERT INTO knowledge_page_images(company_id,version_id,source_sha256,renderer,page,data,size,sha256) VALUES(@CompanyId,@VersionId,@source,@renderer,@page,@Data,@size,@Sha256)",new{job.CompanyId,job.VersionId,source=job.Sha256,renderer,page,image.Data,size=image.Data.Length,image.Sha256});return true;
 }
 public async Task<int> CleanKnowledgePageImagesAsync(KnowledgePageCachePolicy policy)
 {policy.Validate();await LockPageCache();return await CleanImages(policy,0,0);}
 async Task<int> CleanImages(KnowledgePageCachePolicy policy,long incoming,int extra)
 {
  var removed=await Execute("DELETE FROM knowledge_page_images c USING knowledge_versions_read v,knowledge_documents d WHERE v.id=c.version_id AND d.id=v.document_id AND NOT "+ImageInUse+" AND (NOT @Enabled OR c.last_used_at<now()-(@RetentionDays*interval '1 day') OR d.removed_at IS NOT NULL OR d.latest_version_id<>v.id OR c.source_sha256<>v.sha256)",policy);
  var all=await Query<ImageSize>("SELECT c.company_id,c.version_id,c.renderer,c.page,c.size,"+ImageInUse+" in_use FROM knowledge_page_images c ORDER BY c.last_used_at,c.version_id,c.page");var bytes=all.Sum(x=>x.Size);var pages=all.Count;
  foreach(var row in all){if(bytes+incoming<=policy.MaximumBytes&&pages+extra<=policy.MaximumPages)break;if(row.InUse)continue;removed+=await Execute("DELETE FROM knowledge_page_images WHERE company_id=@CompanyId AND version_id=@VersionId AND renderer=@Renderer AND page=@Page",row);bytes-=row.Size;pages--;}
  return removed;
 }
 public Task<KnowledgePageCacheStatus> KnowledgePageCacheStatusAsync(Actor actor)=>One<KnowledgePageCacheStatus>("SELECT count(*) pages,coalesce(sum(size),0)::bigint bytes,coalesce(sum(hits),0)::bigint hits FROM knowledge_page_images WHERE company_id=@CompanyId",new{actor.CompanyId})!;
 sealed class ImageSize{public Guid CompanyId{get;set;}public Guid VersionId{get;set;}public string Renderer{get;set;}="";public int Page{get;set;}public long Size{get;set;}public bool InUse{get;set;}}
}
