using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed class ShipmentDeletionAccessTests
{
    [Theory]
    [InlineData("order")]
    [InlineData("loan")]
    [InlineData("direct")]
    public void Draft_cleanup_relationship_does_not_grant_other_operations_or_cross_scope_access(string source)
    {
        var shipment=new Shipment{CompanyId=Guid.NewGuid(),OwnerId=Guid.NewGuid(),CreatedBy=Guid.NewGuid(),SourceKind=source,
            OrderId=source=="order"?Guid.NewGuid():null,LoanId=source=="loan"?Guid.NewGuid():null};
        var grants=new List<Grant>{new("shipment.view",DataScope.All),new("order.view",DataScope.All),new("loan.view",DataScope.All),
            new("shipment.delete",DataScope.Delivery),new("shipment.confirm",DataScope.Delivery)};
        var creator=new Actor(shipment.CreatedBy,shipment.CompanyId,"创建人",true,grants);
        Assert.True(shipment.CanDelete(creator));
        Assert.True(shipment.CanDelete(creator with{Id=shipment.OwnerId}));
        Assert.False(shipment.CanDelete(creator with{Id=Guid.NewGuid()}));
        Assert.False(shipment.CanDelete(creator with{CompanyId=Guid.NewGuid()}));
        Assert.False(shipment.CanDelete(creator with{Active=false}));
        Assert.False(shipment.CanDelete(creator with{Grants=grants.Where(g=>g.Permission!="shipment.delete").ToArray()}));
        Assert.False(creator.Can("shipment.confirm",shipment.Access));
        Assert.True(shipment.CanDelete(creator with{Id=Guid.NewGuid(),Grants=[new("shipment.view",DataScope.All),
            new("order.view",DataScope.All),new("loan.view",DataScope.All),new("shipment.delete",DataScope.All)]}));
        shipment.ShippedDate=BusinessDate.Today;
        Assert.False(shipment.CanDelete(creator));
        shipment.ShippedDate=null;shipment.Status="posted";
        Assert.False(shipment.CanDelete(creator));
    }
}
