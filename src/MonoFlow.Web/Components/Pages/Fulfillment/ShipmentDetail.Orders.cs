using MonoFlow.Application;
using MonoFlow.Web.Components.Shared;
using MonoFlow.Domain;
namespace MonoFlow.Web.Components.Pages.Fulfillment;

public partial class ShipmentDetail
{
 readonly List<SalesDocument> extraOrders=[];
 bool pickingOrder;
 Guid? releaseOrderId;
 IEnumerable<SalesDocument> SourceOrders=>order is null?[]:extraOrders.Prepend(order);

 async Task LoadExtraOrders()
 {
  extraOrders.Clear();
  foreach(var id in draft.Lines.Select(l=>l.OrderId).OfType<Guid>().Where(id=>id!=order?.Id).Distinct())
   extraOrders.Add(await Shipments.ProgressAsync(id));
 }

 async Task<PageResult<PickerItem>> LoadOrderChoices(ListQuery query)
 {
  var page=await Shipments.SourcesAsync(query,draft.CustomerId);
  return new(page.Items.Select(o=>new PickerItem(o.Id,o.Number,o.Title)).ToList(),page.Total,page.Page,page.PageSize);
 }
 async Task AddSourceOrder(PickerItem choice)
 {
  if(order is null||busy)return;
  error=null;busy=true;
  try{
   if(SourceOrders.Any(o=>o.Id==choice.Id))throw new RuleViolation("该订单已在发货明细中。");
   var added=await Shipments.SourceAsync(choice.Id);
   if(added.CustomerId!=draft.CustomerId)throw new RuleViolation("合并发货的订单必须属于同一客户。");
   extraOrders.Add(added);pickingOrder=false;await BuildRows();release=await OrderRelease();
  }catch(RuleViolation ex){error=ex.Message;}finally{busy=false;}
 }
 async Task<(bool Required,bool Signed)> OrderRelease()
 {
  releaseOrderId=order?.Id;
  if(draft.SourceKind=="loan")return (false,false);
  var result=await Shipments.ReleaseAsync(order?.Id);
  foreach(var extra in extraOrders)if(result.Signed&&!(await Shipments.ReleaseAsync(extra.Id)).Signed){releaseOrderId=extra.Id;return(result.Required,false);}
  return result;
 }
}
