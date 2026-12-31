using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public async Task<Actor> ActorAsync(Guid userId)
    {
        var user = await One<UserRow>("SELECT * FROM users WHERE id=@userId", new { userId });
        if (user is null || !user.Active) throw SessionErrors.Revoked();
        if(user.CustomerId is Guid customer && !await One<bool>("SELECT EXISTS(SELECT 1 FROM customers WHERE company_id=@CompanyId AND id=@customer AND active)",new{user.CompanyId,customer}))throw SessionErrors.Revoked();
        var rows = await Query<GrantRow>("SELECT DISTINCT g.permission,g.scope FROM role_grants g JOIN user_roles ur ON ur.role_id=g.role_id AND ur.company_id=g.company_id WHERE ur.user_id=@userId", new { userId });
        return new(user.Id, user.CompanyId, user.Name, user.Active, rows.Select(x => new Grant(x.Permission, Enum.Parse<DataScope>(x.Scope))).ToList()){CustomerId=user.CustomerId};
    }
    public async Task<IReadOnlyList<Actor>> ActorsAsync(IReadOnlyList<Guid> userIds)
    {
        var ids=userIds.Distinct().ToArray();if(ids.Length==0)return Array.Empty<Actor>();
        var users=await Query<UserRow>("SELECT * FROM users WHERE id=ANY(@ids)",new{ids});var byId=users.ToDictionary(u=>u.Id);
        var customerIds=users.Where(u=>u.CustomerId.HasValue).Select(u=>u.CustomerId!.Value).Distinct().ToArray();
        var activeCustomers=customerIds.Length==0?new HashSet<Guid>():(await Query<Guid>("SELECT id FROM customers WHERE id=ANY(@ids) AND active",new{ids=customerIds})).ToHashSet();
        var grants=await Query<ActorGrantRow>("SELECT DISTINCT ur.user_id,g.permission,g.scope FROM role_grants g JOIN user_roles ur ON ur.role_id=g.role_id AND ur.company_id=g.company_id WHERE ur.user_id=ANY(@ids)",new{ids});
        var byUser=grants.GroupBy(g=>g.UserId).ToDictionary(g=>g.Key,g=>g.Select(x=>new Grant(x.Permission,Enum.Parse<DataScope>(x.Scope))).ToList());
        return ids.Select(id=>{
            if(!byId.TryGetValue(id,out var user)||!user.Active)throw SessionErrors.Revoked();
            if(user.CustomerId is Guid customer&&!activeCustomers.Contains(customer))throw SessionErrors.Revoked();
            return new Actor(user.Id,user.CompanyId,user.Name,user.Active,byUser.GetValueOrDefault(id)??new List<Grant>()){CustomerId=user.CustomerId};
        }).ToArray();
    }
    private sealed class UserRow { public Guid Id { get; set; } public Guid CompanyId { get; set; } public string Name { get; set; } = ""; public bool Active { get; set; } public Guid? CustomerId { get; set; } }
    private sealed class ActorGrantRow { public Guid UserId { get; set; } public string Permission { get; set; } = ""; public string Scope { get; set; } = ""; }
    // 写入只需要 company_id 来定位销售锁；完整 Actor 留给锁后的那一次装配，避免每次写都装配两遍。
    public Task<Guid?> UserCompanyAsync(Guid userId)=>One<Guid?>("SELECT company_id FROM users WHERE id=@userId",new{userId});
    private sealed class GrantRow { public string Permission { get; set; } = ""; public string Scope { get; set; } = ""; }
}
