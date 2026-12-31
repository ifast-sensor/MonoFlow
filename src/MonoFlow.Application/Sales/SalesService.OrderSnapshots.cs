using MonoFlow.Domain;
namespace MonoFlow.Application;

public partial interface IWorkspace
{
    Task CaptureOrderSnapshotAsync(Actor actor,SalesDocument order,string captureKind);
    Task<OrderConfirmationSnapshot?> OrderSnapshotAsync(Guid company,Guid id);
}
public sealed partial class SalesService
{
    // Read-only path for the agent: history must never capture a snapshot as a side effect of a read. The
    // UI keeps ConfirmationSnapshotAsync, which backfills legacy orders so the page always has something to show.
    public Task<OrderConfirmationSnapshot?> SnapshotAsync(Guid id)=>Read(async(db,a)=>
    {
        var o=await Load(db,a,id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.amount.read");
        return await db.OrderSnapshotAsync(a.CompanyId,id);
    });
    public async Task<OrderConfirmationSnapshot?> ConfirmationSnapshotAsync(Guid id)
    {
        var state=await Read(async(db,a)=>
        {
            var order=await Load(db,a,id,true);ResourceAuthorization.For("order",order.Access).Require(a,"order.amount.read");
            return (Snapshot:await db.OrderSnapshotAsync(a.CompanyId,id),NeedsCapture:order.Status is "confirmed" or "closed" or "cancelled");
        });
        if(state.Snapshot is not null||!state.NeedsCapture)return state.Snapshot;
        return await Write(async(db,a)=>
    {
        var o=await Load(db,a,id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.amount.read");
        var snapshot=await db.OrderSnapshotAsync(a.CompanyId,id);
        if(snapshot is null&&o.Status is "confirmed" or "closed" or "cancelled")
        {
            // Older orders have no historical confirmation record. Label this as a current archival capture.
            await db.CaptureOrderSnapshotAsync(a,o,"existing");snapshot=await db.OrderSnapshotAsync(a.CompanyId,id);
        }
        return snapshot;
    });
    }
}
