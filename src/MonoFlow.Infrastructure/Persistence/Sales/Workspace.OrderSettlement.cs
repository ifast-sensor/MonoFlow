using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 static string SettlementScope(Actor actor,SalesQuery query)
 {
  var audience=query.BusinessSearch?.Audience??[];
  var viewers=audience.Append(actor).DistinctBy(v=>v.Id);
  var orders=string.Join(" AND ",viewers.Select(v=>v.IsCustomer?"false":
    $"({AccessSql(v,"order.view","q",true)} AND {AccessSql(v,"order.amount.read","q",true)})".Replace("@Id",$"'{v.Id:D}'::uuid")));
  var contract=ReceiptAccess(actor,audience,"sc");
  return $"({orders}) AND (s.contract_id IS NULL OR EXISTS(SELECT FROM contracts sc WHERE sc.company_id=q.company_id AND sc.id=s.contract_id AND {contract}))";
 }
 static string SettlementFilter(Actor actor,SalesQuery query)
 {
  var receipt=ReceiptCondition(query.CollectionStatus,"s","s.settlement_review_required");
  var invoice=InvoiceCondition(query.InvoiceStatus,"s");
  return $" AND EXISTS(SELECT FROM order_settlement(q.company_id,q.id,@receiptDate) s WHERE {SettlementScope(actor,query)} AND ({receipt}) AND ({invoice}))";
 }
 async Task PopulateSettlements(Actor actor,SalesQuery query,IReadOnlyList<SalesDocument> orders)
 {
  var ids=orders.Where(o=>o.Gross.HasValue&&o.Status is "confirmed" or "closed").Select(o=>o.Id).ToArray();
  if(ids.Length==0||actor.IsCustomer)return;
  var rows=await Query<OrderSettlement>($"""
   SELECT q.id order_id,s.*,c.number contract_number FROM orders q CROSS JOIN LATERAL order_settlement(q.company_id,q.id,@today) s
   LEFT JOIN contracts c ON c.company_id=q.company_id AND c.id=s.contract_id
   WHERE q.company_id=@CompanyId AND q.id=ANY(@ids) AND {SettlementScope(actor,query)}
   """,new{actor.CompanyId,ids,today=BusinessDate.Today});
  var summaries=rows.ToDictionary(s=>s.OrderId);
  foreach(var order in orders)order.Settlement=summaries.GetValueOrDefault(order.Id);
 }
 public Task<OrderSettlement?> OrderSettlementAsync(Guid company,Guid order)=>One<OrderSettlement>(
  "SELECT @order order_id,s.* FROM order_settlement(@company,@order,@today) s",new{company,order,today=BusinessDate.Today});

 public async Task TransferOrderSettlementAsync(Actor actor,Contract contract,Guid order)
 {
  // The caller holds the source order row lock. Preserve record IDs and attachment links.
  var args=new{actor.CompanyId,contract=contract.Id,order};
  Changed(await Execute("""
   UPDATE contracts c SET receipts_verified=o.receipts_verified,invoices_verified=o.invoices_verified
   FROM orders o WHERE o.company_id=c.company_id AND o.id=c.order_id AND c.id=@contract
   AND c.company_id=@CompanyId AND o.id=@order
   """,args));
  await Execute("""
   UPDATE contract_receipts SET contract_id=@contract,order_id=NULL WHERE company_id=@CompanyId AND order_id=@order;
   UPDATE contract_invoices SET contract_id=@contract,order_id=NULL WHERE company_id=@CompanyId AND order_id=@order;
   """,args);
 }
 Task BumpSettlement(Actor a,SettlementTarget c)=>c.IsOrder?BumpOrderVersionAsync(a,c.Id,c.Version)
  :BumpContract(a,new(){CompanyId=c.CompanyId,Id=c.Id,Version=c.Version});
 Task SetVerified(SettlementTarget c,string field,bool verified)=>Execute(
  $"UPDATE {(c.IsOrder?"orders":"contracts")} SET {field}=@verified WHERE company_id=@CompanyId AND id=@Id",
  new{c.CompanyId,c.Id,verified});
}
