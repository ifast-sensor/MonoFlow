using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<SystemHealth> SystemHealthAsync(Actor a)=>One<SystemHealth>("""
 SELECT clock_timestamp() sampled_at,
 (SELECT count(*) FROM knowledge_jobs WHERE status='queued') extraction_queued,
 (SELECT count(*) FROM knowledge_jobs WHERE status='extracting') extraction_running,
 (SELECT count(*) FROM knowledge_index_jobs WHERE status='queued') index_queued,
 (SELECT count(*) FROM knowledge_embedding_jobs WHERE status='queued') vector_queued,
 (SELECT count(*) FROM document_outputs WHERE state='running') outputs_running,
 (SELECT count(*) FROM business_outbox WHERE processed_at IS NULL AND attempts<8) outbox_pending,
 (SELECT count(*) FROM business_outbox WHERE processed_at IS NULL AND attempts>=8) outbox_failed,
 (SELECT max(created_at) FROM agent_turns WHERE invoke_agent) last_model_at,
 coalesce((SELECT state FROM agent_turns WHERE invoke_agent ORDER BY created_at DESC LIMIT 1),'unknown') last_model_state,
 (SELECT coalesce(sum(size),0)::bigint FROM knowledge_page_images) cache_bytes
 """,new{a.CompanyId})!;
 const string Evictable="c.last_used_at<@Cutoff AND NOT EXISTS(SELECT 1 FROM knowledge_jobs j WHERE j.version_id=c.version_id AND j.status='extracting' AND j.lease_until>now())";
 public async Task<MaintenanceEstimate> EstimatePageCacheAsync(Actor a,Guid id,DateTimeOffset cutoff){var counts=await One<MaintenanceEstimate>("SELECT count(*) rows,coalesce(sum(size),0)::bigint bytes FROM knowledge_page_images c WHERE "+Evictable,new{a.CompanyId,Cutoff=cutoff});await Execute("INSERT INTO maintenance_jobs(id,company_id,actor_id,kind,cutoff,rows,bytes,state) VALUES(@id,@CompanyId,@actor,'page_cache',@cutoff,@Rows,@Bytes,'estimated')",new{id,a.CompanyId,actor=a.Id,cutoff,counts!.Rows,counts.Bytes});await Audit(a,"maintenance.estimate",id,"估算过期派生页图缓存，不包括原件和正式输出");return(await MaintenanceEstimateAsync(a,id))!;}
 public Task<MaintenanceEstimate?> MaintenanceEstimateAsync(Actor a,Guid id)=>One<MaintenanceEstimate>("SELECT id,cutoff,rows,bytes,state,removed,created_at FROM maintenance_jobs WHERE actor_id=@actor AND id=@id",new{a.CompanyId,actor=a.Id,id});
 public async Task ExecutePageCacheMaintenanceAsync(Actor a,MaintenanceEstimate e){await LockPageCache();var removed=await Execute("DELETE FROM knowledge_page_images c WHERE "+Evictable,new{a.CompanyId,e.Cutoff});Changed(await Execute("UPDATE maintenance_jobs SET state='completed',removed=@removed,completed_at=now() WHERE id=@Id AND state='estimated'",new{a.CompanyId,e.Id,removed}));await Audit(a,"maintenance.execute",e.Id,"清理完成，执行时重查在用租约；移除页数 "+removed);}
 public async Task RetryBusinessIndexAsync(Actor a){await Execute("UPDATE business_search_jobs SET state='queued',attempts=0,error_code='',lease=NULL,lease_until=NULL,updated_at=now() WHERE state='failed'");await Audit(a,"maintenance.business_index.retry",a.Id,"重新排队整实例失败业务索引");}
 public async Task RetryBusinessEventsAsync(Actor a){await Execute("UPDATE business_outbox SET attempts=0,next_attempt_at=now(),error_code='' WHERE attempts>=8 AND processed_at IS NULL",new{a.CompanyId});await Audit(a,"outbox.retry",a.Id,"重新排队整实例失败业务事件");}
}
