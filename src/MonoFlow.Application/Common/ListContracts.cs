using MonoFlow.Domain;
namespace MonoFlow.Application;

public class ListQuery
{
    public string Search { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public BusinessSearchContext? BusinessSearch { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public virtual void Validate()
    {
        Search = Search.Trim(); Rules.Length(Search, 100);
        if (Page < 1 || Page > 1_000_000 || PageSize < 1 || PageSize > 100) throw new RuleViolation("分页参数无效。");
    }
}
public class KnowledgeQuery:ListQuery
{
 public string Scope{get;set;}="all";public string Status{get;set;}="all";
 public override void Validate(){base.Validate();if(Scope is not("all" or "products" or "general" or "unassigned")||Status is not("all" or "processing" or "ready" or "attention"))throw new RuleViolation("资料筛选条件无效。");}
}
public sealed class CustomerQuery : ListQuery
{
 public string CollectionStatus{get;set;}="all";
 [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<Actor>? ReceiptAudience{get;set;}
    public bool ExactMatch { get; set; }
    public string Status { get; set; } = "all";
    public string Type { get; set; } = "";
    public string Relation { get; set; } = "all";
    public string Sort { get; set; } = "updated";
    public override void Validate()
    {
        base.Validate();
        if (Status is not ("all" or "active" or "inactive") || Type is not ("" or "企业" or "个人" or "其他") || Relation is not ("all" or "owner" or "collaborator") || Sort is not ("updated" or "code" or "name")) throw new RuleViolation("客户筛选条件无效。");
    }
}
public sealed class ProductQuery : ListQuery
{
    public string Kind {get;set;}="all";
    public string Status { get; set; } = "all";
    public Guid? CategoryId { get; set; }
    public string Fulfillment { get; set; } = "all";
    public string Sort { get; set; } = "updated";
    public override void Validate()
    {
        base.Validate();
        if (Status is not ("all" or "active" or "inactive") || Kind!="all"&&!ProductKinds.Contains(Kind) || Fulfillment is not ("all" or "available" or "blocked") || Sort is not ("updated" or "code" or "name")) throw new RuleViolation("产品筛选条件无效。");
    }
}
public sealed class AliasQuery : ListQuery
{
    public Guid? ProductId { get; set; }
    public string Status { get; set; } = "pending";
    public override void Validate() { base.Validate(); if (Status is not ("all" or "pending" or "approved" or "rejected")) throw new RuleViolation("审核状态无效。"); }
}
public sealed record PageResult<T>(IReadOnlyList<T> Items, long Total, int Page, int PageSize)
{
    public string SearchMode { get; init; } = "browse";
    public long TotalPages => Math.Max(1, (Total + PageSize - 1) / PageSize);
}
public sealed class PersonOption
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Login { get; set; } = "";
    public bool Active { get; set; }
}
public sealed record CustomerCollaboration(Customer Customer, IReadOnlyList<PersonOption> People);
public sealed class CollaborationChange
{
    public Guid CustomerId { get; set; }
    public long Version { get; set; }
    public Guid OwnerId { get; set; }
    public List<Guid> Collaborators { get; set; } = [];
    public string Reason { get; set; } = "";
}
public partial interface IWorkspace
{
    Task<PageResult<Customer>> CustomerPageAsync(Actor actor, CustomerQuery query);
    Task<PageResult<Product>> ProductPageAsync(Guid company, ProductQuery query, bool includeSkuExamples=true);
    Task<PageResult<AliasSubmission>> AliasPageAsync(Guid company, AliasQuery query);
    Task<IReadOnlyList<PersonOption>> PeopleAsync(Guid company, Guid[] ids);
    Task<PageResult<PersonOption>> PeoplePageAsync(Guid company, ListQuery query);
    Task SaveCollaborationAsync(Actor actor, Customer previous, CollaborationChange change);
}
