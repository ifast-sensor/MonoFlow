using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Customer_business_prioritizes_open_records_and_delivery_totals_follow_effective_quantities() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f=await Setup(cs);var user=new FixedUser(f.User);var sales=new SalesService(user,f.Db);var shipments=new ShipmentService(user,f.Db);var contracts=new ContractService(user,f.Db);
        var p=await f.Workspace.ProductAsync(f.Product);var accessory=new Product{Code="FLOW-ACCESSORY",Name="探头套件",Unit="台",CategoryId=p.CategoryId};
        await f.Workspace.SaveProductAsync(accessory);await f.Workspace.SetDefaultSkuPricesAsync(accessory.Id,1,[new(){UnitPrice=100}]);
        var active=new OrderDraft{CustomerId=f.Customer,Title="正在分批交付",Lines=[new(){ProductId=f.Product,Quantity=5,UnitPrice=100},new(){ProductId=accessory.Id,Quantity=3,UnitPrice=100}]};
        await sales.SaveDirectOrderAsync(active,Guid.NewGuid());await sales.ConfirmAsync(new(active.Id,1,Guid.NewGuid()));
        var order=await sales.OrderAsync(active.Id);
        await shipments.SavePolicyAsync(new(){Version=(await shipments.PolicyAsync()).Version,RequireSignedContract=false},Guid.NewGuid());
        var draft=new ShipmentDraft{OrderId=order.Id,Recipient=order.Recipient,Phone=order.Phone,Address=order.ShippingAddress,Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=2}]};
        await shipments.SaveAsync(draft,Guid.NewGuid());
        var before=Assert.Single((await sales.PageAsync(new(){CustomerId=f.Customer},true)).Items).DeliveryQuantities;
        Assert.Equal(0,before.First().Shipped); // Planned batches never count as shipped.
        var batch=await shipments.GetAsync(draft.Id);await shipments.ActAsync(new(batch.Id,batch.Version,Guid.NewGuid(),BusinessDate.Today),"post");
        batch=await shipments.GetAsync(draft.Id);await shipments.CorrectAsync(new(batch.Id,batch.Version,Guid.NewGuid(),"一台误确认，尚未发出",true,new(){{batch.Lines[0].Id,1}}));
        order=await sales.OrderAsync(order.Id);await new FulfillmentExceptionService(user,f.Db).TerminateAsync(new(order.Id,order.Version,Guid.NewGuid(),"一台不再交付",new(){{order.Lines[0].Id,1}}));
        var pendingContract=await contracts.SaveAsync(new(){OrderId=active.Id,Title="待签主合同",Terms="原合同正文",Payments=[new(){Label="合同款",Amount=order.Gross!.Value}]},Guid.NewGuid());
        // Read fixtures make completed records newer, so an ordinary recent-only limit hides the active record.
        Guid historicalContract=Guid.Empty;
        for(var i=0;i<6;i++)
        {
            var history=new OrderDraft{CustomerId=f.Customer,Title="历史订单 "+i,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
            await sales.SaveDirectOrderAsync(history,Guid.NewGuid());
            if(i==0)historicalContract=await contracts.SaveAsync(new(){OrderId=history.Id,Title="历史合同"},Guid.NewGuid());
            await f.Sql.ExecuteAsync("UPDATE orders SET status='closed',completion_checked=true,ended_at=now(),ended_by=owner_id,end_reason='历史已结束',updated_at=now()+interval '1 day' WHERE id=@Id",new{history.Id});
        }
        await f.Sql.ExecuteAsync("UPDATE contract_versions SET status='approved' WHERE contract_id=@pending; UPDATE contract_versions SET status='archived' WHERE contract_id=@history; UPDATE contracts SET updated_at=now()+interval '1 day' WHERE id=@history",new{pending=pendingContract,history=historicalContract});
        var overview=await f.Workspace.CustomerBusinessOverviewAsync(f.Customer);
        var section=overview.Sections.Single(s=>s.Kind=="order");Assert.Equal(7,section.Total);Assert.Equal(active.Id,section.Items[0].Id);
        Assert.Equal(1,Assert.Single(section.Filters).Count);Assert.Equal("confirmed",Assert.Single(section.Filters).Status);
        var units=section.Items[0].DeliveryQuantities;Assert.Equal(2,units.Count);
        Assert.Equal(new DeliveryQuantity(p.Name,"台",5,1,3,1),units[0]);
        Assert.Equal(new DeliveryQuantity(accessory.Name,"台",3,0,3,0),units[1]);
        var contractSection=overview.Sections.Single(s=>s.Kind=="contract");Assert.Equal(pendingContract,contractSection.Items[0].Id);
        Assert.Equal(new CustomerBusinessFilter("待签署","approved",1),Assert.Single(contractSection.Filters));
        Assert.Equal(active.Id,Assert.Single((await sales.PageAsync(new(){CustomerId=f.Customer,Status="confirmed"},true)).Items).Id);
        var reader=await GroupUser(f,"workflow-no-prices",[new("customer.view",DataScope.All),new("order.view",DataScope.All)]);
        var visible=Assert.Single((await new SalesService(new FixedUser(reader.Id),f.Db).PageAsync(new(){Status="confirmed"},true)).Items);
        Assert.Null(visible.Gross);Assert.Equal(units,visible.DeliveryQuantities);
    });
}
