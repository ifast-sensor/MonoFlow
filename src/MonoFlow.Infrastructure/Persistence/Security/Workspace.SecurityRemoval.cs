using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public async Task DeleteUserAsync(Actor actor, Guid id, long version)
    {
        await LockSecurityAsync(actor.CompanyId);
        if (id == actor.Id) throw new RuleViolation("不能删除当前登录账号。");
        Changed(await Execute("""
            UPDATE users SET deleted_at=now(),active=false,security_version=security_version+1,version=version+1,updated_at=now()
            WHERE company_id=@CompanyId AND id=@id AND version=@version AND deleted_at IS NULL
            """, new { actor.CompanyId, id, version }));
        await Execute("DELETE FROM user_roles WHERE company_id=@CompanyId AND user_id=@id", new { actor.CompanyId, id });
        await ProtectLastAdmin(actor);
        await ReconcileBusinessTasksAsync(actor.CompanyId);
        await Audit(actor, "user.delete", id, "{}");
    }
    public async Task DeleteRoleAsync(Actor actor, Guid id, long version)
    {
        await LockSecurityAsync(actor.CompanyId);
        if (await One<bool>("SELECT EXISTS(SELECT 1 FROM user_roles WHERE company_id=@CompanyId AND role_id=@id)", new { actor.CompanyId, id }))
            throw new RuleViolation("此角色仍分配给用户，请先解除分配后再删除。");
        if(await One<bool>("""
            SELECT EXISTS(SELECT 1 FROM document_flow_definitions d WHERE d.company_id=@CompanyId
             AND EXISTS(SELECT 1 FROM jsonb_array_elements(d.payload->'Transitions') t WHERE t->>'RoleId'=@role)
             AND (d.active OR d.state='draft' OR EXISTS(SELECT 1 FROM document_flow_instances i
              JOIN LATERAL jsonb_array_elements(d.payload->'Stages') s ON s->>'Key'=i.stage
              WHERE i.company_id=d.company_id AND i.definition_id=d.id AND NOT (s->>'Terminal')::boolean)))
            """,new{actor.CompanyId,role=id.ToString()}))throw new RuleViolation("此角色仍用于单据流程，请先调整配置并完成使用旧流程的单据。");
        await Execute("DELETE FROM role_grants WHERE company_id=@CompanyId AND role_id=@id", new { actor.CompanyId, id });
        Changed(await Execute("UPDATE roles SET deleted_at=now(),version=version+1 WHERE company_id=@CompanyId AND id=@id AND version=@version AND deleted_at IS NULL", new { actor.CompanyId, id, version }));
        await ProtectLastAdmin(actor);
        await Audit(actor, "role.delete", id, "{}");
    }
    public async Task<AuditRetentionPreview> PreviewAuditCleanupAsync(Actor actor, int retainDays)
    {
        var cutoff = TimeZoneInfo.ConvertTimeToUtc(BusinessDate.Today.AddDays(-retainDays).ToDateTime(TimeOnly.MinValue), TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"));
        var rows = await One<long>("SELECT count(*) FROM audit_log WHERE company_id=@CompanyId AND at<@cutoff AND action<>'audit.cleanup'", new { actor.CompanyId, cutoff });
        return new(retainDays, cutoff, rows);
    }
    public async Task<long> CleanupAuditAsync(Actor actor, AuditRetentionPreview preview)
    {
        await LockSecurityAsync(actor.CompanyId);
        var fresh = await PreviewAuditCleanupAsync(actor, preview.RetainDays);
        if (fresh != preview) throw new RuleViolation("清理范围已变化，请重新预览后确认。");
        if (fresh.Rows == 0) return 0;
        var removed = await One<long>("""
            WITH removed AS (DELETE FROM audit_log WHERE company_id=@CompanyId AND at<@Cutoff AND action<>'audit.cleanup' RETURNING id)
            SELECT count(*) FROM removed
            """, new { actor.CompanyId, fresh.Cutoff });
        await Audit(actor, "audit.cleanup", actor.CompanyId, JsonSerializer.Serialize(new { retainDays = fresh.RetainDays, cutoff = fresh.Cutoff, removed }));
        return removed;
    }
}
