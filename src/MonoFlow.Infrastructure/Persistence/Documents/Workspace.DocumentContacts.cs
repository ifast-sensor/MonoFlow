using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task TouchOrderContactAsync(Actor actor,SalesDocument order)
 {
  Changed(await Execute("UPDATE orders SET version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND status='draft'",new{order.CompanyId,order.Id,order.Version,by=actor.Id}));
  await Audit(actor,"order.contact",order.Id,$"修改订单联系人；版本 {order.Version+1}");
 }
 public Task SaveBusinessContactAsync(string table,Guid company,Guid id,ContactSnapshot c)
 {
  if(table is not ("quotation_versions" or "orders" or "contract_versions"))throw new RuleViolation("无效的联系人目标。");
  return Execute($"UPDATE {table} SET contact_id=@contact,contact_name=@Name,contact_phone=@Phone,contact_email=@Email WHERE company_id=@company AND id=@id",new{company,id,contact=c.Id,c.Name,c.Phone,c.Email});
 }
}
