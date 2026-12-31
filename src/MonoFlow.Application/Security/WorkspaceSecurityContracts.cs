using MonoFlow.Domain;
namespace MonoFlow.Application;

public partial interface IWorkspace
{
    Task<Actor> ActorAsync(Guid userId);
    Task<IReadOnlyList<Actor>> ActorsAsync(IReadOnlyList<Guid> userIds);
    Task<Guid?> UserCompanyAsync(Guid userId);
    Task<IReadOnlyList<UserSummary>> UsersAsync(Guid company);
    Task<PageResult<UserSummary>> UsersPageAsync(Guid company,ListQuery query);
    Task<PageResult<CustomerAccountOption>> CustomerAccountOptionsAsync(Guid company,ListQuery query);
    Task<IReadOnlyList<RoleInfo>> RolesAsync(Guid company);
    Task LockSecurityAsync(Guid company,bool shared=false);
    Task SaveUserAsync(Actor actor, UserEdit user);
    Task ResetUserQuotaAsync(Actor actor, Guid userId);
    Task ChangePasswordAsync(Actor actor, string currentPassword, string newPassword);
    Task SaveRoleAsync(Actor actor, RoleInfo role);
    Task<IReadOnlyList<AuditEntry>> AuditAsync(Guid company);
}
