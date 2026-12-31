using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public async Task CaptureOrderSnapshotAsync(Actor actor,SalesDocument order,string captureKind)
    {
        if(captureKind=="existing")order=(await OrderAsync(actor.CompanyId,order.Id))??throw new RuleViolation("订单不存在。");
        var content=JsonSerializer.SerializeToNode(order)!.AsObject();
        content.Remove(nameof(SalesDocument.DeliveryUsers));content.Remove(nameof(SalesDocument.BusinessUsers));content.Remove(nameof(SalesDocument.Access));
        var inserted=await Execute("""
            INSERT INTO order_confirmation_snapshots(company_id,order_id,order_version,capture_kind,captured_by,snapshot)
            VALUES(@CompanyId,@orderId,@version,@captureKind,@Id,@json::jsonb)
            ON CONFLICT(company_id,order_id) DO NOTHING
            """,new{actor.CompanyId,actor.Id,orderId=order.Id,version=order.Version,captureKind,json=content.ToJsonString()});
        if(inserted>0)await Audit(actor,"order.snapshot",order.Id,JsonSerializer.Serialize(new{version=order.Version}));
    }
    public Task<OrderConfirmationSnapshot?> OrderSnapshotAsync(Guid company,Guid id)=>One<OrderConfirmationSnapshot>("""
        SELECT s.order_id,s.order_version,s.capture_kind,s.captured_at,u.name AS captured_by_name,s.snapshot::text AS snapshot_json
        FROM order_confirmation_snapshots s JOIN users u ON u.company_id=s.company_id AND u.id=s.captured_by
        WHERE s.company_id=@company AND s.order_id=@id
        """,new{company,id});
}
