using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class WorkspaceService
{
    public Task<Customer> CustomerAsync(Guid id) => Query(async (db, actor) =>
    {
        var customer = await db.CustomerAsync(actor.CompanyId, id) ?? throw new RuleViolation("客户不存在或不可访问。");
        ResourceAuthorization.For("customer",customer.Access).Require(actor,"customer.view"); return customer;
    });
    public Task<Guid> SaveCustomerAsync(Customer customer) => Run((db, actor) => SaveCustomerWithinAsync(db, actor, customer));
    internal static async Task<Guid> SaveCustomerWithinAsync(IWorkspace db, Actor actor, Customer customer)
    {
        var previous = await db.CustomerAsync(actor.CompanyId, customer.Id);
        if (previous is null && customer.Version != 0) throw new RuleViolation("客户不存在。");
        customer.CompanyId = actor.CompanyId;
        customer.OwnerId = previous?.OwnerId ?? actor.Id;
        customer.BusinessUsers = previous?.BusinessUsers ?? new HashSet<Guid>();
        ResourceAuthorization.For("customer",customer.Access).Require(actor,"customer.write");
        if(previous is null&&string.IsNullOrWhiteSpace(customer.Code)){
            customer.Code="C";customer.Validate();customer.Code=await db.AllocateCustomerCodeAsync(actor.CompanyId,BusinessDate.Today.Year);
        }
        customer.Validate();await SalesMasterDataService.CheckCustomerCodeAsync(db,actor.CompanyId,customer.Code,customer.Id);
        await db.SaveCustomerAsync(actor, customer); return customer.Id;
    }
    public Task<string> CheckCustomerCodeAsync(Guid id,string code)=>Query(async(db,actor)=>{
        var existing=await db.CustomerAsync(actor.CompanyId,id);actor.Require("customer.write",existing?.Access??new(actor.CompanyId,actor.Id));
        if(existing is null&&string.IsNullOrWhiteSpace(code))return "";
        return await SalesMasterDataService.CheckCustomerCodeAsync(db,actor.CompanyId,code,id);
    });
}
