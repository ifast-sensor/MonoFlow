using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record CustomerActivityDraft
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CustomerId { get; set; }
    public long Version { get; set; }
    public DateOnly OccurredOn { get; set; } = BusinessDate.Today;
    public string Channel { get; set; } = "other";
    public string ContactName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string NextStep { get; set; } = "";
    public DateOnly? FollowUpOn { get; set; }
}

public sealed class CustomerActivityQuery : ListQuery
{
    public Guid? CustomerId { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? Through { get; set; }
    public override void Validate()
    {
        base.Validate();
        if (CustomerId == Guid.Empty || From > Through) throw new RuleViolation("沟通记录筛选条件无效。");
    }
}

public sealed class CustomerFollowUpQuery : ListQuery
{
    public DateOnly? LastContactBefore { get; set; }
    public DateOnly? FollowUpThrough { get; set; }
}

public sealed class CustomerFollowUp
{
    public Guid CustomerId { get; set; }
    public string CustomerCode { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public Guid? ActivityId { get; set; }
    public DateOnly? LastContactOn { get; set; }
    public string Title { get; set; } = "";
    public string NextStep { get; set; } = "";
    public DateOnly? FollowUpOn { get; set; }
}

public partial interface IWorkspace
{
    Task<CustomerActivity?> CustomerActivityAsync(Guid company, Guid id);
    Task<PageResult<CustomerActivity>> CustomerActivityPageAsync(IReadOnlyList<Actor> audience, CustomerActivityQuery query);
    Task<PageResult<CustomerFollowUp>> CustomerFollowUpPageAsync(IReadOnlyList<Actor> audience, CustomerFollowUpQuery query);
    Task SaveCustomerActivityAsync(Actor actor, CustomerActivityDraft draft);
}

public sealed class CustomerActivityService(ICurrentUser current, IUnitOfWork database, IKnowledgeEmbedding? embedding = null)
{
    readonly BusinessExecutor run = new(current, database);
    internal static void RequireInternal(Actor actor)
    {
        if (actor.IsCustomer) throw new RuleViolation("客户沟通记录仅供内部人员使用。", "access_denied");
        actor.Require("customer.view");
    }
    internal static async Task<Customer> ReadCustomerWithinAsync(IWorkspace db, Actor actor, Guid id)
    {
        RequireInternal(actor);
        var customer = await db.CustomerAsync(actor.CompanyId, id) ?? throw new RuleViolation("客户不存在或不可访问。");
        ResourceAuthorization.For("customer",customer.Access).Require(actor,"customer.view");
        return customer;
    }
    public async Task<PageResult<CustomerActivity>> PageAsync(CustomerActivityQuery query)
    {
        var actor = await run.Read(async (db, a) => { RequireInternal(a); query.Validate(); if (query.CustomerId is Guid id) await ReadCustomerWithinAsync(db, a, id); return a; });
        using var user = DocumentWorkContext.Use(actor.CompanyId, actor.Id);
        await BusinessSearchService.PrepareAsync(query, embedding);
        return await run.Read((db, a) => PageWithinAsync(db, [a], query));
    }
    internal static async Task<PageResult<CustomerActivity>> PageWithinAsync(IWorkspace db, IReadOnlyList<Actor> audience, CustomerActivityQuery query)
    {
        query.Validate();
        foreach (var viewer in audience)
        {
            RequireInternal(viewer);
            if (query.CustomerId is Guid id) await ReadCustomerWithinAsync(db, viewer, id);
        }
        return await db.CustomerActivityPageAsync(audience, query);
    }
    public Task<PageResult<CustomerFollowUp>> CheckAsync(CustomerFollowUpQuery query) => run.Read((db, a) => CheckWithinAsync(db, [a], query));
    internal static Task<PageResult<CustomerFollowUp>> CheckWithinAsync(IWorkspace db, IReadOnlyList<Actor> audience, CustomerFollowUpQuery query)
    {
        query.Validate(); foreach (var viewer in audience) RequireInternal(viewer);
        return db.CustomerFollowUpPageAsync(audience, query);
    }
    internal static async Task<(Customer Customer, CustomerActivity? Before, CustomerActivityDraft Draft)> ValidateWithinAsync(IWorkspace db, Actor actor, CustomerActivityDraft input)
    {
        var customer = await ReadCustomerWithinAsync(db, actor, input.CustomerId);
        ResourceAuthorization.For("customer",customer.Access).Require(actor,"customer.write");
        if (!customer.Active) throw new RuleViolation("客户已停用，不能新增或修改沟通记录。");
        var old = await db.CustomerActivityAsync(actor.CompanyId, input.Id);
        if (old is not null && (old.CustomerId != input.CustomerId || old.CreatedBy != actor.Id)) throw new RuleViolation("只能修改本人记录，且不能更换所属客户。");
        BusinessExecutor.Version(old?.Version ?? 0, input.Version);
        if (input.Id == Guid.Empty || input.OccurredOn.Year < 2000 || input.OccurredOn > BusinessDate.Today) throw new RuleViolation("沟通日期须为 2000 年以后且不晚于今天。");
        if (input.Channel is not ("phone" or "wechat" or "visit" or "email" or "other")) throw new RuleViolation("沟通方式无效。");
        if (input.FollowUpOn < input.OccurredOn) throw new RuleViolation("约定联系日期不能早于沟通日期。");
        Rules.Length(input.ContactName, 80); Rules.Length(input.NextStep, 1000);
        var draft = input with { Title = Rules.Required(input.Title, "沟通主题", 100), Body = Rules.Required(input.Body, "沟通内容", 4000), ContactName = input.ContactName.Trim(), NextStep = input.NextStep.Trim() };
        return (customer, old, draft);
    }
    public Task<Guid> SaveAsync(CustomerActivityDraft input, Guid key) => run.Write((db, a) => SaveWithinAsync(db, a, input, key));
    internal static async Task<Guid> SaveWithinAsync(IWorkspace db, Actor actor, CustomerActivityDraft input, Guid key)
    {
        var customer = await ReadCustomerWithinAsync(db, actor, input.CustomerId); ResourceAuthorization.For("customer",customer.Access).Require(actor,"customer.write");
        return await BusinessExecutor.Once(db, actor, "customer.activity.save", key, input, async () =>
        {
            var validated = await ValidateWithinAsync(db, actor, input);
            await db.SaveCustomerActivityAsync(actor, validated.Draft);
            return input.Id;
        });
    }
}
