using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 // Explain the actual dependency; never delete another business document implicitly.
 private async Task<DeletePreview?> OrderDeletionBlocker(Actor a,Guid id)
 {
  var args=new{company=a.CompanyId,id};
  if(await One<Guid?>("SELECT id FROM shipments s WHERE company_id=@company AND (order_id=@id OR EXISTS(SELECT 1 FROM shipment_source_orders so WHERE so.company_id=s.company_id AND so.shipment_id=s.id AND so.order_id=@id)) ORDER BY CASE WHEN status IN ('posted','received') THEN 0 ELSE 1 END,created_at,id LIMIT 1",args) is Guid shipmentId)
  {
   var shipment=await ShipmentAsync(a.CompanyId,shipmentId);
   var reason=shipment?.Status is "posted" or "received"?"已有关联的实际发货单，订单及履约历史须保留。":"仍有关联发货单；已取消的发货单也需先单独删除，再删除订单。";
   return new(id,"",reason){RelatedUrl=shipment?.CanView(a)==true?$"/shipments/{shipmentId}":null};
  }
  var services=await ServiceCompletionsAsync(a.CompanyId,id);
  if(services.Count>0)return new(id,"","已有服务完成或撤销记录，订单须保留。");
  if(await One<bool>("SELECT EXISTS(SELECT 1 FROM order_quantity_terminations WHERE company_id=@company AND order_id=@id)",args))return new(id,"","已有订单数量终止记录，订单须保留。");
  if(await One<bool>("SELECT EXISTS(SELECT 1 FROM fulfillment_records WHERE company_id=@company AND order_id=@id AND kind<>'replacement')",args))return new(id,"","已有履约变更记录，订单须保留。");
  if(await One<bool>("SELECT EXISTS(SELECT 1 FROM delivery_work_items WHERE company_id=@company AND order_id=@id AND state='open')",args))return new(id,"","仍有未结束的交付待办，请先完成待办。");
  if(await One<bool>("SELECT EXISTS(SELECT 1 FROM orders o WHERE o.company_id=@company AND o.replaces_order_id=@id AND NOT EXISTS(SELECT 1 FROM fulfillment_records r WHERE r.company_id=o.company_id AND r.order_id=@id AND r.kind='replacement' AND r.resource_id=o.id))",args))return new(id,"","换单关联缺少历史记录，请先核对数据后重试。");
  return null;
 }
 private async Task<DeletePreview?> CommercialCopyBlocker(Actor a,string kind,Guid id)
 {
  var copyId=await One<Guid?>("SELECT target_id FROM commercial_copy_sources WHERE company_id=@company AND kind=@kind AND source_id=@id ORDER BY target_id LIMIT 1",new{company=a.CompanyId,kind,id});
  if(copyId is not Guid target)return null;
  var order=kind=="order";
  var copy=order?await OrderAsync(a.CompanyId,target,false):await QuoteAsync(a.CompanyId,target,null,false);
  return new(id,"",order?"仍被其他订单作为复制来源引用；请先处理关联订单。":"仍被其他报价作为复制来源引用；请先处理关联报价。")
  {RelatedUrl=copy is not null&&ResourceAuthorization.For(kind,copy.Access).Can(a,kind+".view")?$"/{(order?"orders":"quotations")}/{target}":null};
 }
}
