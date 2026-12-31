using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record ShipmentOverageLine(Guid LineId, Guid OrderId, string OrderNumber, Guid? OrderItemId,
    string Product, string Sku, string Unit, decimal Remaining, decimal Quantity, decimal Excess);
public sealed record ShipmentOverageRelease(Guid Id,long Version,Guid Key,IReadOnlyList<ShipmentOverageLine> Lines);

public sealed partial class ShipmentService
{
    public static IReadOnlyList<ShipmentOverageLine> OverageLines(Shipment shipment,IReadOnlyDictionary<Guid,SalesDocument> orders)
    {
        var result=new List<ShipmentOverageLine>();
        foreach(var line in shipment.Lines)
        {
            var order=orders[line.OrderId!.Value];
            var remaining=line.OrderItemId is Guid item?order.Lines.Single(l=>l.Id==item).RemainingQuantity:0;
            if(line.Quantity<=remaining)continue;
            result.Add(new(line.Id,order.Id,order.Number,line.OrderItemId,line.ProductName,
                LineSpecification.SalesCode(line.ProductCode,line.SpecificationJson),line.Unit,remaining,line.Quantity,line.Quantity-remaining));
        }
        return result;
    }

    public static bool OverageCovered(Shipment shipment,IReadOnlyList<ShipmentOverageLine> lines)=>
        lines.Count==0||shipment.OverageApprovedVersion==shipment.Version&&lines.All(l=>shipment.Lines.Single(x=>x.Id==l.LineId).ApprovedOverage>=l.Excess);

    internal static async Task<IReadOnlyList<ShipmentOverageLine>> ReviewOverageWithinAsync(IWorkspace db,Actor actor,Shipment shipment)
    {
        BusinessExecutor.State(shipment.Status,"draft");
        if(shipment.SourceKind!="order")throw new RuleViolation("只有订单来源发货单可申请超发。");
        var orders=new Dictionary<Guid,SalesDocument>();
        foreach(var id in shipment.OrderIds()){
            var order=await Order(db,actor,id);
            BusinessExecutor.State(order.Status,"confirmed");
            orders.Add(id,order);
        }
        return OverageLines(shipment,orders);
    }

    public Task<Guid> ReleaseOverageAsync(ShipmentOverageRelease input)=>run.Write((db,a)=>ReleaseOverageWithinAsync(db,a,input));
    internal static async Task<Guid> ReleaseOverageWithinAsync(IWorkspace db,Actor a,ShipmentOverageRelease input)
    {
        var initial=await Load(db,a,input.Id);
        await LockShipmentSourcesAsync(db,a.CompanyId,initial);
        var shipment=await Load(db,a,input.Id);
        RequireAccess(a,shipment,"shipment.overage.release");
        return await BusinessExecutor.Once(db,a,"shipment.overage.release",input.Key,input,async()=>{
            BusinessExecutor.Version(shipment.Version,input.Version);
            await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("shipment",shipment.Id));
            var lines=await ReviewOverageWithinAsync(db,a,shipment);
            if(OverageCovered(shipment,lines))throw new RuleViolation("当前数量无需再批准超发。");
            if(input.Lines is null||!lines.SequenceEqual(input.Lines))throw new RuleViolation("待核对的超发明细已变化，请刷新后确认。","version_conflict");
            Rules.Required(shipment.OverageReason,"超发说明",1000);
            await db.ReleaseShipmentOverageAsync(a,shipment,lines);
            return shipment.Id;
        });
    }
}
