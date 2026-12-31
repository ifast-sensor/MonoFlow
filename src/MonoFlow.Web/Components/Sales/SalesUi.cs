using MonoFlow.Domain;
namespace MonoFlow.Web.Components.Shared;
public static class SalesUi
{
    public static bool CanStartSalesContract(Actor? actor)=>actor is not null&&actor.Has("order.view")&&actor.Has("order.amount.read")&&
        ResourceAuthorization.For("contract",new(actor.CompanyId,actor.Id)).Can(actor,"contract.write","contract.amount.read");
    public static string State(string s)=>s switch{"draft"=>"草稿","issued"=>"已发布","accepted"=>"客户已接受","declined"=>"客户已拒绝","void"=>"已作废","confirmed"=>"已确认","approved"=>"已批准","signed"=>"已签署","archived"=>"已归档","posted"=>"已发货","received"=>"已签收","cancelled"=>"已取消","closed"=>"已关闭","terminated"=>"已解除","unshipped"=>"未发货","partial"=>"部分发货","delivery_ended"=>"剩余交付已终止","not_required"=>"无需发货","fulfilled"=>"全部发货",_=>s};
    public static string DeliveryState(string delivery,string receipt)=>delivery switch{"fulfilled" when receipt=="received"=>"全部签收","fulfilled"=>"全部发货","partial"=>"部分发货","delivery_ended"=>"剩余交付已终止","not_required"=>"无需发货",_=>"未发货"};
    public static string DeliveryTone(string delivery)=>delivery switch{"fulfilled"=>"green","partial" or "delivery_ended"=>"amber",_=>""};
    public static MonoFlow.Domain.SalesDocument SnapshotLines(List<MonoFlow.Domain.SalesLine> lines)=>new()
    {
        Lines=lines,OriginalGross=lines.Sum(l=>l.OriginalGross),Gross=lines.Sum(l=>l.Gross),
        Net=lines.Sum(l=>l.Net),Tax=lines.Sum(l=>l.Tax)
    };
    public static string Money(decimal? n)=>n?.ToString("N2")??"—";
}
