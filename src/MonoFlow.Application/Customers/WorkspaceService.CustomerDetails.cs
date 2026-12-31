using MonoFlow.Domain;
namespace MonoFlow.Application;

public partial interface IWorkspace
{
    Task<long> RemoveCustomerDetailAsync(Actor actor, Guid customer, long version, Guid detail, bool address);
}
public sealed partial class WorkspaceService
{
    public Task<long> RemoveCustomerContactAsync(Guid customer, long version, Guid contact) => RemoveCustomerDetail(customer, version, contact, false);
    public Task<long> RemoveCustomerAddressAsync(Guid customer, long version, Guid address) => RemoveCustomerDetail(customer, version, address, true);
    private Task<long> RemoveCustomerDetail(Guid customer, long version, Guid detail, bool address) => Run(async (db, actor) =>
    {
        var record = await db.CustomerAsync(actor.CompanyId, customer) ?? throw new RuleViolation("客户不存在或不可访问。");
        ResourceAuthorization.For("customer",record.Access).Require(actor,"customer.view"); ResourceAuthorization.For("customer",record.Access).Require(actor,"customer.write");
        if (record.Version != version) throw new RuleViolation("记录已变化，请刷新后重试；此次修改未保存。");
        if (address ? record.Addresses.All(x=>x.Id!=detail) : record.Contacts.All(x=>x.Id!=detail)) throw new RuleViolation("联系人或地址不存在或已删除，请刷新客户资料。");
        return await db.RemoveCustomerDetailAsync(actor, customer, version, detail, address);
    });
}
