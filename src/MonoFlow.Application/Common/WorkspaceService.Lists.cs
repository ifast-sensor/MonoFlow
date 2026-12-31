using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class WorkspaceService
{
    public async Task<PageResult<Customer>> CustomerPageAsync(CustomerQuery query) { var actor=await Query((db,a)=>{a.Require("customer.view");return Task.FromResult(a);});using var user=DocumentWorkContext.Use(actor.CompanyId,actor.Id);await BusinessSearchService.PrepareAsync(query,embedding);return await Query((db, a) => { a.Require("customer.view"); query.Validate(); return db.CustomerPageAsync(a, query); }); }
    public async Task<PageResult<Product>> ProductPageAsync(ProductQuery query) { var actor=await Query((db,a)=>{a.Require("product.view");return Task.FromResult(a);});using var user=DocumentWorkContext.Use(actor.CompanyId,actor.Id);await BusinessSearchService.PrepareAsync(query,embedding);return await Query((db, a) => { a.Require("product.view"); query.Validate(); return db.ProductPageAsync(a.CompanyId, query); }); }
    public Task<PageResult<AliasSubmission>> AliasPageAsync(AliasQuery query) => Query((db, a) =>
    {
        a.Require("product.view"); if (query.ProductId is null) a.Require("product.alias.review");
        query.Validate(); return db.AliasPageAsync(a.CompanyId, query);
    });
    public Task<CustomerCollaboration> CustomerCollaborationAsync(Guid id) => Query(async (db, a) =>
    {
        var customer = await db.CustomerAsync(a.CompanyId, id) ?? throw new RuleViolation("客户不存在或不可访问。");
        ResourceAuthorization.For("customer",customer.Access).Require(a,"customer.view");
        var people = await db.PeopleAsync(a.CompanyId, customer.BusinessUsers.Append(customer.OwnerId).Distinct().ToArray());
        return new CustomerCollaboration(customer, people);
    });
    public Task<PageResult<PersonOption>> CollaborationCandidatesAsync(Guid id, ListQuery query) => Query(async (db, a) =>
    {
        var customer = await db.CustomerAsync(a.CompanyId, id) ?? throw new RuleViolation("客户不存在或不可访问。");
        ResourceAuthorization.For("customer",customer.Access).Require(a,"customer.view"); a.Require("document.share", customer.Access);
        query.Validate(); return await db.PeoplePageAsync(a.CompanyId, query);
    });
    public Task SaveCollaborationAsync(CollaborationChange change) => Run((db, a) => SaveCollaborationWithinAsync(db, a, change));
    // Shared transaction boundary for the page and confirmed agent proposals.
    public static async Task<bool> SaveCollaborationWithinAsync(IWorkspace db, Actor a, CollaborationChange change)
    {
        var previous = await db.CustomerAsync(a.CompanyId, change.CustomerId) ?? throw new RuleViolation("客户不存在或不可访问。");
        ResourceAuthorization.For("customer",previous.Access).Require(a,"customer.view"); a.Require("document.share", previous.Access);
        if (previous.OwnerId != change.OwnerId) ResourceAuthorization.For("customer",previous.Access).Require(a,"customer.write");
        change.Reason = Rules.Required(change.Reason, "变更说明", 500);
        if (change.OwnerId == Guid.Empty || change.Collaborators.Count > 50 || change.Collaborators.Distinct().Count() != change.Collaborators.Count || change.Collaborators.Contains(change.OwnerId)) throw new RuleViolation("负责人不能重复列为协作人，协作人不能重复或超过 50 人。");
        var ids = change.Collaborators.Append(change.OwnerId).ToArray();
        var people = await db.PeopleAsync(a.CompanyId, ids);
        if (people.Count != ids.Length || people.Any(p => !p.Active && (p.Id == change.OwnerId || !previous.BusinessUsers.Contains(p.Id)))) throw new RuleViolation("请选择本公司启用的账号；停用负责人须先移交。");
        await db.SaveCollaborationAsync(a, previous, change); return true;
    }
}
