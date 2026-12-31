using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record AuditRetentionPreview(int RetainDays, DateTime Cutoff, long Rows);
public partial interface IWorkspace
{
    Task DeleteUserAsync(Actor actor, Guid id, long version);
    Task DeleteRoleAsync(Actor actor, Guid id, long version);
    Task<AuditRetentionPreview> PreviewAuditCleanupAsync(Actor actor, int retainDays);
    Task<long> CleanupAuditAsync(Actor actor, AuditRetentionPreview preview);
}
public sealed partial class WorkspaceService
{
    public Task DeleteUserAsync(Guid id, long version) => Run(async (db, actor) =>
    {
        actor.Require("system.user");
        if (id == actor.Id) throw new RuleViolation("不能删除当前登录账号。");
        await db.DeleteUserAsync(actor, id, version); return true;
    });
    public Task DeleteRoleAsync(Guid id, long version) => Run(async (db, actor) =>
    {
        actor.Require("system.role");
        await db.DeleteRoleAsync(actor, id, version); return true;
    });
    private static void RequireAuditCleanup(Actor actor, int retainDays)
    {
        actor.Require("system.audit"); actor.Require("system.maintenance");
        if (retainDays is < 30 or > 3650) throw new RuleViolation("审计日志保留天数须为 30–3650 天。");
    }
    public Task<AuditRetentionPreview> PreviewAuditCleanupAsync(int retainDays) => Run((db, actor) =>
    {
        RequireAuditCleanup(actor, retainDays); return db.PreviewAuditCleanupAsync(actor, retainDays);
    });
    public Task<long> CleanupAuditAsync(AuditRetentionPreview preview) => Run((db, actor) =>
    {
        RequireAuditCleanup(actor, preview.RetainDays); return db.CleanupAuditAsync(actor, preview);
    });
}
