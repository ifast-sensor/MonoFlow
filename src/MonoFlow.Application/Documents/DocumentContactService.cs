using MonoFlow.Domain;
namespace MonoFlow.Application;
internal static class DocumentContactService
{
 internal static async Task<ContactSnapshot> Resolve(IWorkspace db,Actor a,Guid customerId,ContactSnapshot? requested,ContactSnapshot inherited)
 {
  if(requested is null||requested==inherited)return inherited;
  requested.Validate();
  if(requested.Id is null)return requested;
  var customer=await db.CustomerAsync(a.CompanyId,customerId)??throw new RuleViolation("客户不存在。");ResourceAuthorization.For("customer",customer.Access).Require(a,"customer.view");
  return DocumentContacts.Resolve(customer,requested,inherited);
 }
 internal static async Task ValidateShipping(IWorkspace db,Actor a,Guid customerId,Guid? contact,Guid? address,Guid? priorContact=null,Guid? priorAddress=null)
 {
  if((contact is null||contact==priorContact)&&(address is null||address==priorAddress))return;
  var c=await db.CustomerAsync(a.CompanyId,customerId)??throw new RuleViolation("客户不存在。");ResourceAuthorization.For("customer",c.Access).Require(a,"customer.view");
  if(contact.HasValue&&contact!=priorContact&&!c.Contacts.Any(x=>x.Id==contact&&x.Active))throw new RuleViolation("收货联系人不属于当前客户或已停用。");
  if(address.HasValue&&address!=priorAddress&&!c.Addresses.Any(x=>x.Id==address&&x.Active))throw new RuleViolation("收货地址不属于当前客户或已停用。");
 }
}
