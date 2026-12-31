using MonoFlow.Domain;
namespace MonoFlow.Application;

public interface ICurrentUser { Task<Guid> GetIdAsync(); }
public sealed record MessageConfirmationTarget(Guid ProposalId,string ExpectedHash);
public interface ITransactionalCurrentUser:ICurrentUser
{
    bool IsAutomation {get;}
    bool ManualConfirmationOnly=>false;
    MessageConfirmationTarget? ConfirmationTarget=>null;
    Task ValidateWithinAsync(IWorkspace workspace);
}

// 小易模型额度按单个用户控制，与角色授权无关；内部/外部只决定新建账号时的默认上限。
public static class ModelQuotaDefaults
{
    public const long Internal = 40_000_000;
    public const long Customer = 4_000_000;
    public const long Unlimited = 0;
    public static long ForUserType(string userType) => userType == "customer" ? Customer : Internal;
}
public sealed record ModelQuotaState(long Budget, long Used, DateTime? ResetAt);
public sealed record ModelUsageDay(DateOnly Day, long Tokens, int Requests);
public sealed record ModelQuotaView(long Budget, long Used, DateTime? ResetAt, IReadOnlyList<ModelUsageDay> Days);
// 请求级用量明细：每个账号只看得到自己的账本，窗口以北京自然日回推。
public sealed class ModelUsageQuery : ListQuery
{
    public int Days { get; set; } = 7;
    public override void Validate()
    {
        base.Validate();
        if (Days is not (1 or 7 or 30)) throw new RuleViolation("用量时间范围无效。");
    }
}
public sealed class ModelLatency
{
    public string? Tool { get; set; }
    public int Turns { get; set; }
    public long P50Ms { get; set; }
    public long P95Ms { get; set; }
    public decimal AverageRounds { get; set; }
}
public sealed class ModelUsageRow
{
    public Guid Id { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid ConversationId { get; set; }
    public string ConversationTitle { get; set; } = "";
    public string Phase { get; set; } = "";
    public string ProviderModel { get; set; } = "";
    public long? PromptTokens { get; set; }
    public long? CompletionTokens { get; set; }
    public long? CachedTokens { get; set; }
    public long DurationMs { get; set; }
    public long? FirstOutputMs { get; set; }
    public int Round { get; set; }
    public int ResponseRounds { get; set; }
    public long? TurnDurationMs { get; set; }
    public string Status { get; set; } = "";
    public string ToolName { get; set; } = "";
    public long Tokens => (PromptTokens ?? 0) + (CompletionTokens ?? 0);
}
public sealed record CustomerAccountOption(Guid Id,string Code,string Name);
public sealed class UserSummary
{
    public Guid Id { get; set; }
    public string Login { get; set; } = "";
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public bool Active { get; set; }
    public long Version { get; set; }
    public Guid[] Roles { get; set; } = [];
    public Guid? CustomerId { get; set; }
    public string CustomerCode { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public long DailyTokenBudget { get; set; } = ModelQuotaDefaults.Internal;
    public long QuotaUsed { get; set; }
    public DateTime? QuotaResetAt { get; set; }
    public string UserType => CustomerId.HasValue ? "customer" : "internal";
}
public sealed class UserEdit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Login { get; set; } = "";
    public string Name { get; set; } = "";
    // null = 保留账号已填联系方式，空字符串 = 清空。
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public bool Active { get; set; } = true;
    public long Version { get; set; }
    public string Password { get; set; } = "";
    public string UserType { get; set; } = "internal";
    public Guid? CustomerId { get; set; }
    public Guid[] Roles { get; set; } = [];
    // null = 新建时取用户类型默认值，编辑时保留账号已有限额；0 表示不限。
    public long? DailyTokenBudget { get; set; }
}
public sealed class RoleInfo
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public long Version { get; set; }
    public List<Grant> Grants { get; set; } = [];
}
public sealed class AuditEntry
{
    public DateTime At { get; set; }
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public Guid? ResourceId { get; set; }
    public bool LegacyDetails {get;set;}
    public bool SpecialDelete {get;set;}
    public string? DocumentNumber {get;set;}
    public string? PreviousStatus {get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public string? DeletionReason {get;set;}
    public string Details { get; set; } = "";
}
public interface IAuthenticationService
{
    Task<(Guid Id, string Name, long Version)?> LoginAsync(string login, string password);
    Task<bool> IsActiveAsync(Guid userId, long version);
    Task CreateSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires);
    Task<DateTimeOffset?> SessionExpiryAsync(Guid id,Guid userId,long version);
    Task<DateTimeOffset?> RenewSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires);
    Task RevokeSessionAsync(Guid id,Guid userId);
}

public partial interface IWorkspace
{
 Task<DateTimeOffset?> LoginSessionExpiryAsync(Guid id,Guid userId,long version);
 Task FailOwnedAgentTurnAsync(Guid userId,Guid conversation,Guid turn,string error);
}
