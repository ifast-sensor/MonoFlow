using MonoFlow.Application;
using MonoFlow.Domain;
using System.Text.Json;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 static string InvoiceCondition(string state,string alias)=>
  state switch{
   "all"=>"true",
   "unknown"=>$"{alias}.remaining IS NULL","none"=>$"{alias}.remaining IS NOT NULL AND {alias}.invoiced=0",
   "partial"=>$"{alias}.invoiced>0 AND {alias}.remaining>0","full"=>$"{alias}.invoiced>0 AND {alias}.remaining=0",
   "outstanding"=>$"{alias}.remaining>0",_=>throw new RuleViolation("开票状态无效。")
  };
 static string InvoiceFilter(string state,string scope)
 {
  if(state=="all")return "";
  var condition=InvoiceCondition(state,"i");
  return $" AND EXISTS(SELECT 1 FROM contract_invoicing(c.company_id,c.id) i WHERE {scope} AND {condition})";
 }
 public Task<InvoiceBalance?> InvoiceBalanceAsync(Guid company,Guid contract)=>One<InvoiceBalance>(
  "SELECT @contract AS contract_id,i.* FROM contract_invoicing(@company,@contract) i",new{company,contract});
 public Task<IReadOnlyList<ContractInvoice>> InvoicesAsync(Guid company,Guid contract,bool order=false)=>Query<ContractInvoice>($"""
  SELECT i.*,f.order_id IS NOT NULL AS order_evidence,u.name AS created_by_name,EXISTS(SELECT 1 FROM contract_invoices x WHERE x.reversal_of=i.id) AS reversed
  FROM contract_invoices i JOIN users u ON u.id=i.created_by
  LEFT JOIN document_attachments f ON f.company_id=i.company_id AND f.id=i.attachment_id
  WHERE i.company_id=@company AND i.{(order?"order_id":"contract_id")}=@contract ORDER BY i.created_at DESC,i.id
  """,new{company,contract});
 public async Task SaveInvoiceAsync(Actor a,SettlementTarget c,ContractInvoiceInput input,InvoiceChange change)
 {
  await BumpSettlement(a,c);
  var id=Guid.NewGuid();
  await Execute("""
   INSERT INTO contract_invoices(id,company_id,contract_id,order_id,opening,revision,amount,issued_date,invoice_number,note,attachment_id,reversal_of,created_by)
   VALUES(@id,@CompanyId,@ContractId,@OrderId,@opening,@Revision,@Amount,@IssuedDate,@InvoiceNumber,@Note,@AttachmentId,@ReversalOf,@actor)
   """,new{id,c.CompanyId,ContractId=c.IsOrder?(Guid?)null:c.Id,input.OrderId,opening=input.Operation=="opening",change.Revision,change.Amount,input.IssuedDate,change.InvoiceNumber,input.Note,input.AttachmentId,input.ReversalOf,actor=a.Id});
  if(input.Operation=="opening"||change.Original?.Opening==true)
   await SetVerified(c,"invoices_verified",input.Operation=="opening");
  await Audit(a,c.Kind+".invoice."+input.Operation,c.Id,JsonSerializer.Serialize(new{id,change.Revision,change.Amount,change.Before,change.After,change.InvoiceNumber,input.IssuedDate,input.ReversalOf,input.AttachmentId,input.Note}));
 }
}
