using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class WorkspaceService
{
    public Task<PageResult<UserSummary>> UsersPageAsync(ListQuery query)=>Query((db,a)=>{a.Require("system.user");query.Validate();return db.UsersPageAsync(a.CompanyId,query);});
    public Task<IReadOnlyList<UserSummary>> UsersAsync() => Query((db, actor) => { actor.Require("system.user"); return db.UsersAsync(actor.CompanyId); });
    public Task<PageResult<CustomerAccountOption>> CustomerAccountOptionsAsync(ListQuery query) => Query((db,actor) => { actor.Require("system.user");query.Validate();return db.CustomerAccountOptionsAsync(actor.CompanyId,query); });
    public Task<IReadOnlyList<RoleInfo>> RolesAsync() => Query((db, actor) => { if (!actor.Has("system.user")) actor.Require("system.role"); return db.RolesAsync(actor.CompanyId); });
    public Task<Guid> SaveUserAsync(UserEdit user) => Run(async (db, actor) =>
    {
        actor.Require("system.user"); user.Login = Rules.Code(user.Login).ToLowerInvariant(); user.Name = Rules.Required(user.Name, "用户姓名", 80);
        Rules.Length(user.Phone, 50, label: "联系电话"); Rules.Length(user.Email, 160, label: "联系邮箱");
        if (user.Version == 0 || user.Password.Length > 0) Rules.Password(user.Password);
        // 内部/外部只决定新建账号的默认上限；已有限额不由用户类型推导，编辑时留空即保留原值。
        if (user.Version == 0) user.DailyTokenBudget ??= ModelQuotaDefaults.ForUserType(user.UserType);
        if (user.DailyTokenBudget is {} budget && (budget < ModelQuotaDefaults.Unlimited || budget > 1_000_000_000)) throw new RuleViolation("每日模型额度须为 0（不限）或不超过 10 亿的 token 数。");
        await db.SaveUserAsync(actor, user); return user.Id;
    });
    // 本人额度与最近 7 个北京自然日的用量；读的是自己的数据，不需要额外权限。
    public Task<ModelQuotaView> MyModelQuotaAsync() => Query(async (db, actor) =>
    {
        var dayStart = BusinessDate.DayStartUtc;
        var quota = await db.ModelQuotaAsync(actor, dayStart);
        var days = await db.ModelUsageDaysAsync(actor, dayStart - TimeSpan.FromDays(6));
        return new ModelQuotaView(quota.Budget, quota.Used, quota.ResetAt, days);
    });
    public Task ResetUserQuotaAsync(Guid userId) => Run(async (db, actor) =>
    {
        actor.Require("system.user"); await db.ResetUserQuotaAsync(actor, userId); return true;
    });
    // 请求级用量明细：本人观测，无需额外权限；窗口按北京自然日回推 1/7/30 天。
    public Task<IReadOnlyList<ModelLatency>> ModelLatencyAsync(ModelUsageQuery query) => Query((db, actor) =>
    {
        query.Validate();
        return db.ModelLatencyAsync(actor, BusinessDate.DayStartUtc - TimeSpan.FromDays(query.Days - 1), query);
    });
    public Task<PageResult<ModelUsageRow>> ModelUsagePageAsync(ModelUsageQuery query) => Query((db, actor) =>
    {
        query.Validate();
        return db.ModelUsagePageAsync(actor, BusinessDate.DayStartUtc - TimeSpan.FromDays(query.Days - 1), query);
    });
    // Self-service: no permission is required, only the caller's own verified current password. The database
    // bumps the user version, which invalidates every session of this account including the calling circuit.
    public async Task ChangePasswordAsync(string current, string next)
    {
        // Existing credentials may predate the current password policy; verify them as entered.
        if (string.IsNullOrEmpty(current)) throw new RuleViolation("请输入当前密码。");
        Rules.Length(current, Rules.PasswordMaxLength, label: "当前密码");
        Rules.Password(next);
        if (current == next) throw new RuleViolation("新密码不能与当前密码相同，请使用其他密码。");
        await Run(async (db, actor) => { await db.ChangePasswordAsync(actor, current, next); return true; });
    }
    public Task<Guid> SaveRoleAsync(RoleInfo role) => Run(async (db, actor) =>
    {
        actor.Require("system.role"); role.Name = Rules.Required(role.Name, "角色名称", 80); PermissionCatalog.Validate(role.Grants);
        await db.SaveRoleAsync(actor, role); return role.Id;
    });
    public Task<IReadOnlyList<AuditEntry>> AuditAsync() => Query((db, actor) => { actor.Require("system.audit"); return db.AuditAsync(actor.CompanyId); });
}
