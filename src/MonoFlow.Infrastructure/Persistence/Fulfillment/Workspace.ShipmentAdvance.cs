using MonoFlow.Application;
using MonoFlow.Domain;
using System.Text.Json;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task ReleaseShipmentOverageAsync(Actor a,Shipment s,IReadOnlyList<ShipmentOverageLine> lines)
 {
  Changed(await Execute("UPDATE shipments SET overage_approved_version=version+1,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{s.Id,s.Version,a.CompanyId,by=a.Id}));
  await Execute("UPDATE shipment_items SET approved_overage=0 WHERE company_id=@CompanyId AND shipment_id=@Id",new{a.CompanyId,s.Id});
  foreach(var line in lines)Changed(await Execute("UPDATE shipment_items SET approved_overage=@Excess WHERE company_id=@CompanyId AND shipment_id=@Id AND id=@LineId",new{a.CompanyId,s.Id,line.LineId,line.Excess}));
  await Audit(a,"shipment.overage.release",s.Id,JsonSerializer.Serialize(new{s.Number,s.OverageReason,approvedBy=a.Id,approvedVersion=s.Version+1,lines}));
 }
 public async Task ReleaseShipmentAdvanceAsync(Actor a,Shipment s,string reason)
 {
  Changed(await Execute("UPDATE shipments SET advance_reason=@reason,advance_approved_by=@by,advance_approved_at=now(),advance_approved_version=version+1,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,s.Id,s.Version,reason,by=a.Id}));
  await Audit(a,"shipment.advance.release",s.Id,JsonSerializer.Serialize(new{s.Number,reason,approvedVersion=s.Version+1}));
 }
 public async Task LinkShipmentOrderAsync(Actor a,Shipment s,SalesDocument order,ShipmentOrderLink input)
 {
  await Execute("SET CONSTRAINTS shipment_items_source_fk DEFERRED");
  Changed(await Execute("UPDATE shipments SET source_kind='order',order_id=@orderId,order_number=@number,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,s.Id,s.Version,orderId=order.Id,number=order.Number,by=a.Id}));
  foreach(var pair in input.Lines)await Execute("UPDATE shipment_items SET source_kind='order',order_id=@orderId,order_item_id=@line WHERE company_id=@CompanyId AND shipment_id=@Id AND id=@item",new{a.CompanyId,s.Id,orderId=order.Id,line=pair.Value,item=pair.Key});
  await ExceptionRecord(a,order.Id,"shipment_link",s.Id,input.Reason,new{shipmentNumber=s.Number,originalSource=s.OriginalSourceKind,orderNumber=order.Number,input.Lines,s.ShippedDate,s.ReceivedDate});
  await Audit(a,"shipment.order.link",s.Id,JsonSerializer.Serialize(new{orderId=order.Id,order.Number,input.Reason,input.Lines}));await Event(a,"shipment.order.link",s.Id,order.Id);
 }
}
