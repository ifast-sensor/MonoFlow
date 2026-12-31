using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<PageResult<AuditEntry>> AuditPageAsync(Actor a,ListQuery q,DateOnly? from,DateOnly? to)
 {
  const string fields="""
   a.at,u.name AS actor,a.action,a.resource_id,coalesce(a.safe_details,@legacy) AS details,(a.safe_details IS NULL) AS legacy_details,
   d.special AS special_delete,n.number AS document_number,
   CASE WHEN d.special THEN d.payload->>'status' END AS previous_status,
   CASE WHEN d.special AND @readReason THEN d.payload->>'reason' END AS deletion_reason
   """;
  const string source="""
   FROM audit_log a JOIN users u ON u.id=a.actor_id AND u.company_id=a.company_id
   LEFT JOIN document_number_allocations n ON n.company_id=a.company_id AND n.document_id=a.resource_id
   LEFT JOIN LATERAL (
     SELECT p.payload,coalesce(p.payload->'admin'='true'::jsonb,false) AS special FROM
     (SELECT CASE WHEN a.action IN ('quotation.delete','order.delete','contract.delete','shipment.delete','loan.delete')
                   AND a.details IS JSON OBJECT THEN a.details::jsonb END AS payload) p
   ) d ON true
   """;
  const string filter="""
   (@maintenance OR a.company_id=@CompanyId) AND (NOT @maintenance OR a.action LIKE 'maintenance.%' OR a.action LIKE 'backup.%' OR a.action LIKE 'outbox.%' OR a.action='knowledge.embedding.retry')
   AND (@Search='' OR a.action ILIKE @pattern ESCAPE '!' OR u.name ILIKE @pattern ESCAPE '!' OR n.number ILIKE @pattern ESCAPE '!')
   AND (@from::date IS NULL OR a.at>=(@from::date::timestamp AT TIME ZONE 'Asia/Shanghai'))
   AND (@to::date IS NULL OR a.at<((@to::date+1)::timestamp AT TIME ZONE 'Asia/Shanghai'))
   """;
  return PageAsync<AuditEntry>(fields,source,filter,"a.at DESC,a.id DESC",new{a.CompanyId,maintenance=q is AuditQuery{MaintenanceOnly:true},q.Search,pattern=Pattern(q.Search),from,to,legacy=AuditSummaries.Legacy,readReason=a.Has("system.audit")&&a.Has(DeleteKinds.SpecialDeletePermission)},q);
 }
}
