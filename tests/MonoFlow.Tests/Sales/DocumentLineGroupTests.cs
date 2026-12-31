using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DocumentLineGroupTests
{
    [PostgreSqlFact]
    public Task Groups_survive_quote_conversion_contract_and_shipment_without_changing_money()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var draft=new QuoteDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,Quantity=2,UnitPrice=100,GroupName="设备"},new(){ProductId=f.Product.Id,Quantity=1,UnitPrice=100,GroupName="服务"}]};
        await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var quote=await f.Sales.QuoteAsync(draft.Id);
        Assert.Equal(new[]{"设备","服务"},quote.Lines.Select(l=>l.GroupName));Assert.Equal(300m,quote.Gross);
        Assert.Equal("设备",QuoteLineInput.From(quote.Lines[0]).GroupName);
        await f.Sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid()),"issue");quote=await f.Sales.QuoteAsync(quote.Id);
        await f.Sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid(),"客户接受"),"accept");quote=await f.Sales.QuoteAsync(quote.Id);
        var orderId=await f.Sales.ConvertAsync(new(quote.Id,quote.Version,Guid.NewGuid(),BusinessDate.Today,null));var order=await f.Sales.OrderAsync(orderId);
        Assert.Equal(new[]{"设备","服务"},order.Lines.Select(l=>l.GroupName));await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
        var contracts=new ContractService(f.User,f.Db);var contract=new ContractDraft{OrderId=order.Id,Title="分组合同",Terms="测试",Payments=[new(){Label="全款",Amount=300}]};
        await contracts.SaveAsync(contract,Guid.NewGuid());Assert.Equal(new[]{"设备","服务"},(await contracts.GetAsync(contract.Id)).Lines.Select(l=>l.GroupName));
        var shipments=new ShipmentService(f.User,f.Db);var shipment=new ShipmentDraft{OrderId=order.Id,Recipient="测试收货人",Address="测试地址",Lines=order.Lines.Select(l=>new ShipmentLineDraft{OrderItemId=l.Id,Quantity=l.Quantity}).ToList()};
        await shipments.SaveAsync(shipment,Guid.NewGuid());Assert.Equal(new[]{"设备","服务"},(await shipments.GetAsync(shipment.Id)).Lines.Select(l=>l.GroupName));
    });
}
