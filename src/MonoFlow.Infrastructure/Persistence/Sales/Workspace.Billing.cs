using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task SaveBillingAsync(string table,Guid company,Guid id,BillingSnapshot? value,DateOnly? poDate=null)
 {
  if(table is not("quotation_versions" or "orders" or "contract_versions"))throw new RuleViolation("快照类型无效。");
  return Execute($"UPDATE {table} SET billing_snapshot=@json::jsonb"+(table=="orders"?",customer_po_date=@poDate":"")+" WHERE company_id=@company AND id=@id",new{company,id,json=value is null?null:JsonSerializer.Serialize(value),poDate});
 }
}
