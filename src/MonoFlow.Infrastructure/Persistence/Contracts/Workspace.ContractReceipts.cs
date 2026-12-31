using MonoFlow.Application;
using MonoFlow.Domain;
using System.Text.Json;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 // Reuse the same per-contract amount and document scopes, including every chat participant.
 static string ReceiptAccess(Actor actor,IReadOnlyList<Actor>? audience,string alias)
 {
  var viewers=(audience??[]).Append(actor).DistinctBy(a=>a.Id);
  return string.Join(" AND ",viewers.Select(a=>a.IsCustomer?"false":
   $"({AccessSql(a,"contract.view",alias)} AND {AccessSql(a,"contract.amount.read",alias)})".Replace("@Id",$"'{a.Id:D}'::uuid")));
 }
 static string ReceiptCondition(string state,string alias,string review)=>
  state switch{
   "all"=>"true",
   "outstanding"=>$"{alias}.outstanding>0","overdue"=>$"{alias}.overdue>0","unknown"=>$"{alias}.outstanding IS NULL",
   "review"=>review,"settled"=>$"{alias}.outstanding=0 AND NOT {review}","partial"=>$"{alias}.received>0 AND {alias}.outstanding>0","unpaid"=>$"{alias}.received=0",
   _=>throw new RuleViolation("回款状态无效。")
  };
 static string ReceiptFilter(string state,string scope,bool customer)
 {
  if(state=="all")return "";
  var review=(customer?"rc":"c")+".settlement_review_required";
  var condition=ReceiptCondition(state,"b",review);
  var source=customer?"contracts rc CROSS JOIN LATERAL contract_receivable(rc.company_id,rc.id,@receiptDate) b WHERE rc.company_id=c.company_id AND rc.customer_id=c.id AND ":"contract_receivable(c.company_id,c.id,@receiptDate) b WHERE ";
  return $" AND EXISTS(SELECT 1 FROM {source}{scope} AND {condition})";
 }
 public async Task<IReadOnlyDictionary<Guid,CustomerReceipts>> CustomerReceiptsAsync(Actor actor,IReadOnlyList<Actor> audience,Guid[] ids)
 {
  if(ids.Length==0)return new Dictionary<Guid,CustomerReceipts>();
  var rows=await Query<CustomerReceipts>($"""
   SELECT rc.customer_id,array_agg(rc.id) contract_ids,
     coalesce(sum(b.gross) FILTER(WHERE b.received IS NOT NULL),0) gross,
     coalesce(sum(b.received),0) received,coalesce(sum(b.outstanding),0) outstanding,
     coalesce(sum(b.overdue),0) overdue,count(*) FILTER(WHERE b.received IS NULL) unverified,
     count(*) FILTER(WHERE rc.settlement_review_required) pending_review
   FROM contracts rc CROSS JOIN LATERAL contract_receivable(rc.company_id,rc.id,@today) b
   WHERE rc.company_id=@CompanyId AND rc.customer_id=ANY(@ids) AND {ReceiptAccess(actor,audience,"rc")}
   GROUP BY rc.customer_id
   """,new{actor.CompanyId,ids,today=BusinessDate.Today});
  return rows.ToDictionary(r=>r.CustomerId);
 }
 public Task<IReadOnlyList<Guid>> ReadableReceiptContractsAsync(Actor actor,Guid[] ids)=>Query<Guid>($"""
  SELECT rc.id FROM contracts rc
  WHERE rc.company_id=@CompanyId AND rc.id=ANY(@ids) AND {ReceiptAccess(actor,[],"rc")}
  """,new{actor.CompanyId,ids});
 public Task<ContractBalance?> ContractBalanceAsync(Guid company,Guid contract)=>One<ContractBalance>(
  """
   SELECT c.id AS contract_id,r.*,c.settlement_review_required,v.status='archived' AS archived
   FROM contract_receivable(@company,@contract,@today) r
   JOIN contracts c ON c.company_id=@company AND c.id=@contract
   JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id AND v.revision=r.revision
   """,new{company,contract,today=BusinessDate.Today});
 public Task<IReadOnlyList<ContractReceipt>> ContractReceiptsAsync(Guid company,Guid contract,bool order=false)=>Query<ContractReceipt>($"""
  SELECT r.*,f.order_id IS NOT NULL AS order_evidence,u.name AS created_by_name,EXISTS(SELECT 1 FROM contract_receipts x WHERE x.reversal_of=r.id) AS reversed
  FROM contract_receipts r JOIN users u ON u.id=r.created_by
  LEFT JOIN document_attachments f ON f.company_id=r.company_id AND f.id=r.attachment_id
  WHERE r.company_id=@company AND r.{(order?"order_id":"contract_id")}=@contract ORDER BY r.created_at DESC,r.id
  """,new{company,contract});
 // 收款与结清确认分开。冲销和归档后纠正总额都使原确认失效。
 Task InvalidateSettlement(Guid company,Guid contract,bool? verified=null)=>Execute("""
  UPDATE contracts SET settlement_review_required=true,settled_at=NULL,settled_by=NULL,
    receipts_verified=coalesce(@verified,receipts_verified) WHERE company_id=@company AND id=@contract
  """,new{company,contract,verified});
 public async Task SaveReceiptAsync(Actor a,SettlementTarget c,ContractReceiptInput input,ReceiptChange change,bool bump=true)
 {
  if(bump)await BumpSettlement(a,c);
  if(input.Operation=="settle"){
   await Execute("UPDATE contracts SET settlement_review_required=false,settled_at=now(),settled_by=@actor WHERE company_id=@CompanyId AND id=@Id",new{c.CompanyId,c.Id,actor=a.Id});
   await Audit(a,"contract.receipt.settle",c.Id,JsonSerializer.Serialize(new{change.Revision,change.Gross,change.After}));
   return;
  }
  var id=Guid.NewGuid();
  var payer=string.IsNullOrWhiteSpace(input.Payer)&&input.Operation=="record"?c.CustomerName:input.Payer;
  await Execute("""
   INSERT INTO contract_receipts(id,company_id,contract_id,order_id,kind,amount,received_date,method,payer,reference_no,attachment_id,reversal_of,note,created_by)
   VALUES(@id,@CompanyId,@ContractId,@OrderId,@Operation,@Amount,@ReceivedDate,@Method,@payer,@ReferenceNo,@AttachmentId,@ReversalOf,@Note,@actor)
   """,new{id,c.CompanyId,ContractId=c.IsOrder?(Guid?)null:c.Id,input.OrderId,input.Operation,change.Amount,input.ReceivedDate,input.Method,payer,input.ReferenceNo,input.AttachmentId,input.ReversalOf,input.Note,actor=a.Id});
  if(input.Operation=="reverse"&&change.SettlementReviewRequired)
   await InvalidateSettlement(c.CompanyId,c.Id,change.After.HasValue);
  else if(input.Operation=="opening"||input.Operation=="reverse")
   await SetVerified(c,"receipts_verified",change.After.HasValue);
  await Audit(a,c.Kind+".receipt."+input.Operation,c.Id,JsonSerializer.Serialize(new{id,change.Amount,change.Before,change.After,change.SettlementReviewRequired,input.ReversalOf,input.AttachmentId,input.ReceivedDate,input.Note}));
 }
}
