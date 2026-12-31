using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<TaskHealthRow>> TaskHealthAsync(Actor a)=>Query<TaskHealthRow>("""
 WITH jobs AS (
 SELECT 'extraction' kind,status state,updated_at,enqueued_at waiting_at,error_code FROM knowledge_jobs
 UNION ALL SELECT 'index',status,updated_at,updated_at,error_code FROM knowledge_index_jobs
 UNION ALL SELECT 'vector',status,updated_at,updated_at,error_code FROM knowledge_embedding_jobs
 UNION ALL SELECT 'business_index',state,updated_at,updated_at,error_code FROM business_search_jobs
 UNION ALL SELECT 'output',state,created_at,created_at,'' FROM document_outputs WHERE (state='running' OR created_at>now()-interval '24 hours')
 UNION ALL SELECT 'agent',state,created_at,created_at,'' FROM agent_turns WHERE invoke_agent AND (state='running' OR created_at>now()-interval '24 hours')
 ), kinds AS (SELECT unnest(ARRAY['extraction','index','vector','business_index','output','agent']) kind)
 SELECT k.kind,count(*) FILTER(WHERE j.state='queued') queued,
 count(*) FILTER(WHERE j.state IN ('running','extracting','indexing')) running,
 count(*) FILTER(WHERE j.state='failed') failed,
 min(j.waiting_at) FILTER(WHERE j.state='queued') oldest_waiting_at,
 coalesce((array_agg(j.error_code ORDER BY j.updated_at DESC) FILTER(WHERE j.state='failed'))[1],'') error_code
 FROM kinds k LEFT JOIN jobs j ON j.kind=k.kind GROUP BY k.kind ORDER BY k.kind
 """,new{a.CompanyId});
 public async Task<StorageUsage> StorageUsageAsync(Actor a)
 {
  var value=(await One<StorageUsage>("""
 SELECT clock_timestamp() sampled_at,count(*) registered_files,coalesce(sum(f.size),0)::bigint registered_bytes,
 coalesce(sum(f.size) FILTER(WHERE EXISTS(SELECT 1 FROM document_attachments r WHERE r.file_id=f.id)),0)::bigint attachment_bytes,
 coalesce(sum(f.size) FILTER(WHERE EXISTS(SELECT 1 FROM knowledge_versions r WHERE r.file_id=f.id)),0)::bigint knowledge_bytes,
 coalesce(sum(f.size) FILTER(WHERE EXISTS(SELECT 1 FROM document_outputs o WHERE o.office_file_id=f.id OR o.pdf_file_id=f.id) OR EXISTS(SELECT 1 FROM agent_artifact_files r WHERE r.file_id=f.id)),0)::bigint output_bytes,
 (SELECT coalesce(sum(size),0)::bigint FROM knowledge_page_images) cache_bytes
 FROM stored_files f
 """,new{a.CompanyId}))!;
  value.DatabaseBytes=await One<long>("SELECT pg_database_size(current_database())");return value;
 }
 public Task<BackupHealth> BackupHealthAsync(Actor a)=>One<BackupHealth>("""
 SELECT (SELECT max(completed_at) FROM backup_sets WHERE state='ready') last_success_at,
 (SELECT max(completed_at) FROM restore_drills WHERE state='verified') last_verified_at,
 (SELECT backup_id FROM restore_drills WHERE state='verified' ORDER BY completed_at DESC LIMIT 1) verified_backup_id,
 (SELECT count(*) FROM backup_sets WHERE state='failed' AND created_at>now()-interval '24 hours') failed,
 (SELECT count(*) FROM backup_sets WHERE state='running') running,
 (SELECT extract(epoch FROM completed_at-created_at)::double precision FROM backup_sets WHERE state='ready' ORDER BY completed_at DESC LIMIT 1) last_duration_seconds
 """,new{a.CompanyId})!;
 public Task RecordMaintenanceAsync(Actor a,Guid id,string action,long files,long bytes)=>Audit(a,action,id,System.Text.Json.JsonSerializer.Serialize(new{files,bytes}));
}
