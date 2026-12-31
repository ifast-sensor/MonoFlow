using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public async Task<IReadOnlyList<UserSummary>> UsersAsync(Guid company)
    {
        // quota_used is the same window the agent spend guard charges against, so the admin list and the
        // rejection message can never disagree.
        return await Query<UserSummary>($"SELECT {UserSummarySelect} FROM users u LEFT JOIN customers c ON c.company_id=u.company_id AND c.id=u.customer_id WHERE u.company_id=@company AND u.deleted_at IS NULL ORDER BY u.login,u.id",new{company,dayStart=BusinessDate.DayStartUtc});
    }
    const string UserSummarySelect="""
        u.id,u.login,u.name,u.phone,u.email,u.active,u.version,u.customer_id,u.daily_token_budget,u.quota_reset_at,
        ARRAY(SELECT ur.role_id FROM user_roles ur WHERE ur.company_id=u.company_id AND ur.user_id=u.id) AS roles,
        coalesce(c.code,'') customer_code,coalesce(c.name,'') customer_name,
        (SELECT CAST(COALESCE(SUM(GREATEST(COALESCE(o.prompt_tokens,0),0)+GREATEST(COALESCE(o.completion_tokens,0),0)),0) AS bigint)
           FROM model_observations o WHERE o.company_id=u.company_id AND o.user_id=u.id
           AND o.created_at>=GREATEST(@dayStart,COALESCE(u.quota_reset_at,@dayStart))) quota_used
        """;
    public Task<PageResult<UserSummary>> UsersPageAsync(Guid company,ListQuery query)=>PageAsync<UserSummary>(
        UserSummarySelect,"FROM users u LEFT JOIN customers c ON c.company_id=u.company_id AND c.id=u.customer_id",
        "u.company_id=@company AND u.deleted_at IS NULL AND (u.login ILIKE @pattern ESCAPE '!' OR u.name ILIKE @pattern ESCAPE '!')",
        "u.login,u.id",new{company,pattern=Pattern(query.Search),dayStart=BusinessDate.DayStartUtc},query);
    public Task<PageResult<CustomerAccountOption>> CustomerAccountOptionsAsync(Guid company,ListQuery q) => PageAsync<CustomerAccountOption>("id,code,name","FROM customers","company_id=@company AND active AND (@Search='' OR code ILIKE @pattern ESCAPE '!' OR name ILIKE @pattern ESCAPE '!')","name,id",new{company,q.Search,pattern=Pattern(q.Search)},q);
    public async Task<IReadOnlyList<RoleInfo>> RolesAsync(Guid company)
    {
        var roles = await Query<RoleInfo>("SELECT id,name,version FROM roles WHERE company_id=@company AND deleted_at IS NULL ORDER BY name", new { company });
        var grants=await Query<RoleListGrant>("SELECT role_id,permission,scope FROM role_grants WHERE company_id=@company AND role_id=ANY(@ids)",new{company,ids=roles.Select(r=>r.Id).ToArray()});
        var byRole=grants.ToLookup(g=>g.RoleId);
        foreach(var role in roles)role.Grants=byRole[role.Id].Select(g=>new Grant(g.Permission,Enum.Parse<DataScope>(g.Scope))).ToList();
        return roles;
    }
    sealed record RoleListGrant(Guid RoleId,string Permission,string Scope);
    public Task LockSecurityAsync(Guid company,bool shared=false) => Execute($"SELECT {(shared?"pg_advisory_xact_lock_shared":"pg_advisory_xact_lock")}(hashtextextended(@company::text,42))",new{company});
    private async Task ProtectLastAdmin(Actor actor)
    {
        if (!await connection.ExecuteScalarAsync<bool>("""
            SELECT EXISTS(SELECT 1 FROM users u WHERE u.company_id=@CompanyId AND u.active AND u.deleted_at IS NULL AND u.customer_id IS NULL
              AND EXISTS(SELECT 1 FROM user_roles ur JOIN role_grants g ON g.role_id=ur.role_id WHERE ur.user_id=u.id AND g.permission='system.user')
              AND EXISTS(SELECT 1 FROM user_roles ur JOIN role_grants g ON g.role_id=ur.role_id WHERE ur.user_id=u.id AND g.permission='system.role'))
            """, actor, transaction)) throw new RuleViolation("必须保留至少一个启用且同时具有用户与角色管理权限的内部账号。");
    }
    public async Task SaveUserAsync(Actor actor, UserEdit u)
    {
        await LockSecurityAsync(actor.CompanyId);
        if(u.UserType is not("internal" or "customer"))throw new RuleViolation("用户类型无效。");
        if(u.UserType=="internal")u.CustomerId=null;
        else{
            if(u.CustomerId is not Guid customer||customer==Guid.Empty)throw new RuleViolation("客户账号必须关联客户档案。");
            if(!await One<bool>("SELECT EXISTS(SELECT 1 FROM customers WHERE company_id=@CompanyId AND id=@customer AND (active OR NOT @Active))",new{actor.CompanyId,customer,u.Active}))throw new RuleViolation("请选择当前公司的启用客户；关联客户已停用时，请停用账号或重新关联。");
            if(await One<bool>("SELECT EXISTS(SELECT 1 FROM agent_conversations WHERE company_id=@CompanyId AND owner_id=@Id AND kind='group' AND NOT closed)",new{actor.CompanyId,u.Id}))throw new RuleViolation("请先移交或关闭此用户负责的内部群聊，再改为客户账号。");
        }
        var roles = await RolesAsync(actor.CompanyId);
        if (u.Roles.Distinct().Count() != u.Roles.Length || u.Roles.Any(id => roles.All(r => r.Id != id))) throw new RuleViolation("角色无效。");
        var previous = await One<AccountSecurityRow>("SELECT password_hash AS hash,active,customer_id FROM users WHERE id=@Id AND company_id=@CompanyId AND deleted_at IS NULL", new { u.Id, actor.CompanyId });
        var previousRoles=await Query<Guid>("SELECT role_id FROM user_roles WHERE user_id=@Id AND company_id=@CompanyId",new{u.Id,actor.CompanyId});
        var revoke=previous is not null&&(u.Password.Length>0||previous.Active!=u.Active||previous.CustomerId!=u.CustomerId||!previousRoles.ToHashSet().SetEquals(u.Roles));
        var hash = u.Password.Length > 0 ? Passwords.Hash(u.Password) : previous?.Hash ?? throw new RuleViolation("新用户须设置密码。");
        // null 表示保留账号已填的联系方式；空字符串才清空，避免只传必要字段的更新误删资料。
        var args = new { revoke, u.Id, actor.CompanyId, u.Login, u.Name, u.Active, u.Version, u.CustomerId, hash, u.DailyTokenBudget, Phone = u.Phone ?? "", Email = u.Email ?? "", KeepPhone = u.Phone is null, KeepEmail = u.Email is null };
        if (u.Version == 0) await Execute("INSERT INTO users(id,company_id,login,name,password_hash,active,customer_id,daily_token_budget,phone,email) VALUES(@Id,@CompanyId,@Login,@Name,@hash,@Active,@CustomerId,@DailyTokenBudget,@Phone,@Email)", args);
        else Changed(await Execute("UPDATE users SET name=@Name,active=@Active,customer_id=@CustomerId,password_hash=@hash,daily_token_budget=COALESCE(@DailyTokenBudget,daily_token_budget),phone=CASE WHEN @KeepPhone THEN phone ELSE @Phone END,email=CASE WHEN @KeepEmail THEN email ELSE @Email END,security_version=security_version+CASE WHEN @revoke THEN 1 ELSE 0 END,version=version+1,updated_at=now(),failures=0,locked_until=NULL WHERE id=@Id AND company_id=@CompanyId AND version=@Version AND deleted_at IS NULL", args));
        await Execute("DELETE FROM user_roles WHERE company_id=@CompanyId AND user_id=@Id", args);
        foreach (var role in u.Roles) await Execute("INSERT INTO user_roles VALUES(@CompanyId,@Id,@role)", new { actor.CompanyId, u.Id, role });
        await ProtectLastAdmin(actor);
        await ReconcileBusinessTasksAsync(actor.CompanyId);
        static string Contact(string? value) => value is null ? "保留" : value.Length > 0 ? "已填写" : "已清空";
        await Audit(actor, "user.save", u.Id, $"用户 {u.Login}；启用 {u.Active}；角色 {string.Join(',', u.Roles)}；用户类型 {u.UserType}；关联客户 {u.CustomerId}；重置密码 {u.Password.Length > 0}；每日模型额度 {(u.DailyTokenBudget is null ? "保留" : u.DailyTokenBudget == ModelQuotaDefaults.Unlimited ? "不限" : u.DailyTokenBudget.ToString())}；电话 {Contact(u.Phone)}；邮箱 {Contact(u.Email)}");
    }
    public async Task ResetUserQuotaAsync(Actor actor, Guid userId)
    {
        await LockSecurityAsync(actor.CompanyId);
        var target = await One<QuotaRow>("SELECT login,daily_token_budget AS budget FROM users WHERE company_id=@CompanyId AND id=@Id AND deleted_at IS NULL FOR UPDATE", new { actor.CompanyId, Id = userId })
            ?? throw new RuleViolation("账号不存在或已删除。");
        // A reset moves the window forward instead of deleting observations: the spend happened and stays auditable,
        // only the day's counter starts again. The user version is untouched because this must not log anyone out.
        Changed(await Execute("UPDATE users SET quota_reset_at=clock_timestamp(),updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND deleted_at IS NULL", new { actor.CompanyId, Id = userId }));
        await Audit(actor, "user.quota.reset", userId, $"重置 {target.Login} 的当日模型额度；上限 {(target.Budget == ModelQuotaDefaults.Unlimited ? "不限" : target.Budget.ToString())}");
    }
    private sealed class QuotaRow { public string Login { get; set; } = ""; public long Budget { get; set; } }
    // 单据经办人快照：按负责人读取一次，写入版本后不再跟随账号资料变化。
    private sealed class HandlerRow { public string Name { get; set; } = ""; public string Phone { get; set; } = ""; public string Email { get; set; } = ""; }
    private async Task<(string Name, string Phone, string Email)> HandlerSnapshotAsync(Guid company, Guid userId)
    {
        var row = await One<HandlerRow>("SELECT name,phone,email FROM users WHERE company_id=@company AND id=@userId", new { company, userId });
        return (row?.Name ?? "", row?.Phone ?? "", row?.Email ?? "");
    }
    public async Task ChangePasswordAsync(Actor actor, string current, string next)
    {
        await LockSecurityAsync(actor.CompanyId);
        var row = await One<PasswordRow>("SELECT password_hash AS hash,version FROM users WHERE id=@Id AND company_id=@CompanyId AND deleted_at IS NULL FOR UPDATE", new { actor.Id, actor.CompanyId })
            ?? throw new RuleViolation("账号不存在或已删除，请重新登录。");
        if (!Passwords.Verify(current, row.Hash)) throw new RuleViolation("当前密码不正确。");
        // The version bump is what logs the account out everywhere, including the circuit that just submitted
        // this change; the denial above is deliberately not audited because the transaction rolls back.
        Changed(await Execute("UPDATE users SET password_hash=@hash,security_version=security_version+1,version=version+1,updated_at=now(),failures=0,locked_until=NULL WHERE id=@Id AND company_id=@CompanyId AND version=@Version",
            new { actor.Id, actor.CompanyId, row.Version, hash = Passwords.Hash(next) }));
        await Audit(actor, "password.change", actor.Id, "自助修改登录密码；当前密码已验证，所有已登录会话需要重新登录");
    }
    private sealed class AccountSecurityRow { public string Hash {get;set;}=""; public bool Active {get;set;} public Guid? CustomerId {get;set;} }
    private sealed class PasswordRow { public string Hash { get; set; } = ""; public long Version { get; set; } }
    public async Task SaveRoleAsync(Actor actor, RoleInfo role)
    {
        await LockSecurityAsync(actor.CompanyId);
        var args = new { role.Id, actor.CompanyId, role.Name, role.Version };
        if (role.Version == 0) await Execute("INSERT INTO roles(id,company_id,name) VALUES(@Id,@CompanyId,@Name)", args);
        else Changed(await Execute("UPDATE roles SET name=@Name,version=version+1 WHERE id=@Id AND company_id=@CompanyId AND version=@Version AND deleted_at IS NULL", args));
        await Execute("DELETE FROM role_grants WHERE role_id=@Id AND company_id=@CompanyId", args);
        foreach (var grant in role.Grants) await Execute("INSERT INTO role_grants VALUES(@CompanyId,@Id,@Permission,@scope)", new { actor.CompanyId, role.Id, grant.Permission, scope = grant.Scope.ToString() });
        await ProtectLastAdmin(actor);
        await ReconcileBusinessTasksAsync(actor.CompanyId);
        await Audit(actor, "role.save", role.Id, $"角色 {role.Name}；授权 {string.Join(',', role.Grants.Select(g => g.Permission + ":" + g.Scope))}");
    }
    public Task<IReadOnlyList<AuditEntry>> AuditAsync(Guid company) => Query<AuditEntry>("SELECT a.at,u.name AS actor,a.action,a.resource_id,coalesce(a.safe_details,@legacy) AS details,(a.safe_details IS NULL) AS legacy_details FROM audit_log a JOIN users u ON u.id=a.actor_id AND u.company_id=a.company_id WHERE a.company_id=@company ORDER BY a.at DESC,a.id DESC LIMIT 200", new { company,legacy=AuditSummaries.Legacy });
}
