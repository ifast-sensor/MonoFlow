using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 // 存续订单可查看原单删除前的换单摘要；访问权限仍由 HistoryAsync 按当前订单核验。
 public Task<IReadOnlyList<FulfillmentRecord>> FulfillmentRecordsAsync(Guid company,Guid order)=>Query<FulfillmentRecord>("""
  SELECT * FROM (
   SELECT r.id,r.kind,r.reason,r.details::text,r.created_at,u.name actor
   FROM fulfillment_records r JOIN users u ON u.company_id=r.company_id AND u.id=r.created_by
   WHERE r.company_id=@company AND r.order_id=@order
   UNION ALL
   SELECT r.id,r.kind,'原订单 '||r.old_number||'（已删除） → 新订单 '||r.new_number||'；'||r.reason,
       r.details::text,r.created_at,u.name
   FROM audit_log a
   CROSS JOIN LATERAL jsonb_to_recordset(coalesce(a.details::jsonb->'replacementHistory','[]'::jsonb))
       AS r(id uuid,kind text,resource_id uuid,reason text,details jsonb,created_at timestamptz,created_by uuid,old_number text,new_number text)
   JOIN users u ON u.company_id=a.company_id AND u.id=r.created_by
   WHERE a.company_id=@company AND a.action='order.delete' AND r.kind='replacement' AND r.resource_id=@order
  ) history ORDER BY created_at DESC,id LIMIT 100
  """,new{company,order});
 public Task<Guid?> ReplacementOrderAsync(Guid company,Guid order)=>One<Guid?>("SELECT resource_id FROM fulfillment_records WHERE company_id=@company AND order_id=@order AND kind='replacement' UNION SELECT id FROM orders WHERE company_id=@company AND replaces_order_id=@order LIMIT 1",new{company,order});
 async Task<Guid> ExceptionRecord(Actor a,Guid? order,string kind,Guid resource,string reason,object details)
 {
  var id=Guid.NewGuid();await Execute("INSERT INTO fulfillment_records(id,company_id,order_id,kind,resource_id,reason,details,created_by) VALUES(@id,@CompanyId,@order,@kind,@resource,@reason,@json::jsonb,@actor)",new{id,a.CompanyId,order,kind,resource,reason,json=JsonSerializer.Serialize(details),actor=a.Id});return id;
 }
 public async Task RecordReplacementAsync(Actor a,Guid oldOrder,Guid newOrder,string reason)
 {
  Changed(await Execute("UPDATE orders SET replaces_order_id=@oldOrder WHERE company_id=@CompanyId AND id=@newOrder AND replaces_order_id IS NULL",new{a.CompanyId,oldOrder,newOrder}));await ExceptionRecord(a,oldOrder,"replacement",newOrder,reason,new{newOrder});await Audit(a,"order.replace",oldOrder,"关联替代订单已创建");await Event(a,"order.replace",oldOrder,oldOrder);
 }
 public async Task TerminateQuantityAsync(Actor a,SalesDocument order,QuantityTermination c)
 {
  var record=await ExceptionRecord(a,order.Id,"quantity_termination",order.Id,c.Reason,new{Quantities=c.Quantities.OrderBy(x=>x.Key)});
  foreach(var line in c.Quantities)await Execute("INSERT INTO order_quantity_terminations VALUES(@CompanyId,@record,@order,@line,@quantity)",new{a.CompanyId,record,order=order.Id,line=line.Key,quantity=line.Value});
  Changed(await Execute("UPDATE orders SET version=version+1,updated_by=@actor,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,order.Id,order.Version,actor=a.Id}));await Audit(a,"order.terminate",order.Id,"剩余交付终止凭证已记录");await Event(a,"order.terminate",order.Id,order.Id);
 }
 public async Task ReopenOrderAsync(Actor a,SalesDocument order,OrderExceptionCommand c)
 {
  await ExceptionRecord(a,order.Id,"reopen",order.Id,c.Reason,new{before="closed",after="confirmed",order.EndedAt,order.EndReason});
  Changed(await Execute("UPDATE orders SET status='confirmed',ended_at=NULL,ended_by=NULL,end_reason=NULL,completion_checked=false,version=version+1,updated_by=@actor,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND status='closed'",new{a.CompanyId,c.Id,c.Version,actor=a.Id}));await Audit(a,"order.reopen",order.Id,"关闭后纠错及重新打开已记录");await Event(a,"order.reopen",order.Id,order.Id);
 }
 public async Task TerminateContractAsync(Actor a,Contract c,OrderExceptionCommand command)
 {
  await Execute("INSERT INTO contract_termination_evidence(company_id,contract_id,version_id,file_id) VALUES(@CompanyId,@Id,@VersionId,@evidence)",new{a.CompanyId,c.Id,c.VersionId,evidence=command.EvidenceId});await BumpContract(a,c);Changed(await Execute("UPDATE contract_versions SET status='terminated' WHERE company_id=@CompanyId AND id=@VersionId AND status IN('signed','archived')",c));await ExceptionRecord(a,c.OrderId,"contract_termination",c.Id,command.Reason,new{c.VersionId,c.SignedDate,c.SignedFileId,command.EvidenceId});await Audit(a,"contract.terminate",c.Id,"解除依据已记录，原签署事实保留");await Event(a,"contract.terminate",c.Id,c.OrderId);
 }
 public async Task<Dictionary<Guid,decimal>> ReturnedQuantitiesAsync(Guid company,Guid shipment)=>(await Query<ReturnedLine>("SELECT shipment_item_id id,sum(quantity) quantity FROM shipment_returns WHERE company_id=@company AND shipment_id=@shipment GROUP BY shipment_item_id",new{company,shipment})).ToDictionary(x=>x.Id,x=>x.Quantity);
 sealed class ReturnedLine{public Guid Id{get;set;}public decimal Quantity{get;set;}}
 public async Task ReturnShipmentAsync(Actor a,Shipment s,ActualReturn c)
 {
  foreach(var group in s.Lines.Where(l=>c.Quantities.ContainsKey(l.Id)).GroupBy(l=>l.OrderId)){
   var quantities=group.ToDictionary(l=>l.Id,l=>c.Quantities[l.Id]);
   var record=await ExceptionRecord(a,group.Key,"actual_return",s.Id,c.Reason,new{c.Date,Quantities=quantities.OrderBy(x=>x.Key)});
   foreach(var line in quantities)await Execute("INSERT INTO shipment_returns VALUES(@CompanyId,@record,@shipment,@line,@quantity,@Date)",new{a.CompanyId,record,shipment=s.Id,line=line.Key,quantity=line.Value,c.Date});
  }
  Changed(await Execute("UPDATE shipments SET version=version+1,updated_by=@actor,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,s.Id,s.Version,actor=a.Id}));await Audit(a,"shipment.return",s.Id,"实际退货凭证已记录，历史已发数量不改写");await Event(a,"shipment.return",s.Id,s.OrderId);
 }
}
