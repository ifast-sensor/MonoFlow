using MonoFlow.Web.Components.Shared;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SalesUiTests
{
 [Fact]public void Delivery_filter_validates_and_persists_independently_of_quotations()
 {
  Assert.Throws<RuleViolation>(()=>new SalesQuery{DeliveryProgress="unknown"}.Validate());
  var state=new MonoFlow.Web.WorkspaceListState();state.Bind(Guid.NewGuid(),Guid.NewGuid());
  state.Open<SalesQuery>("orders");state.Save("orders",new SalesQuery{DeliveryProgress="partial"});
  Assert.Equal("partial",state.Open<SalesQuery>("orders").DeliveryProgress);
  Assert.Equal("all",state.Open<SalesQuery>("quotations").DeliveryProgress);
 }

 [PostgreSqlFact]public Task Delivery_filters_match_displayed_progress_before_pagination()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);
  var ships=new ShipmentService(f.User,f.Db);var exceptions=new FulfillmentExceptionService(f.User,f.Db);
  var service=new Product{Code="SERVICE",Name="服务",Kind="service",CategoryId=f.Product.CategoryId};await f.Workspace.SaveProductAsync(service);
  await f.Workspace.SetDefaultSkuPricesAsync(service.Id,1,[new(){UnitPrice=100}]);
  var expected=new Dictionary<string,List<Guid>>();
  foreach(var progress in new[]{"unshipped","unshipped","partial","fulfilled","received","delivery_ended","not_required"})
  {
   var draft=new OrderDraft{CustomerId=f.Customer.Id,Title="交付筛选 "+progress,Lines=[new(){ProductId=progress=="not_required"?service.Id:f.Product.Id,Quantity=10,UnitPrice=100}]};
   await f.Sales.SaveOrderDraftAsync(draft,Guid.NewGuid());var order=await f.Sales.OrderAsync(draft.Id);
   await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
   if(progress is "partial" or "fulfilled" or "received" or "delivery_ended")
   {
    var draftShipment=new ShipmentDraft{OrderId=order.Id,Recipient="收货人",Address="地址",AddressReason="本批地址",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=progress is "fulfilled" or "received"?10:4}]};
    await ships.SaveAsync(draftShipment,Guid.NewGuid());var shipment=await ships.GetAsync(draftShipment.Id);
    await ships.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");
    if(progress is "received" or "delivery_ended")
    {
     shipment=await ships.GetAsync(shipment.Id);await ships.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today,"收货人"),"receive");
    }
    if(progress=="delivery_ended")
    {
     order=await f.Sales.OrderAsync(order.Id);await exceptions.TerminateAsync(new(order.Id,order.Version,Guid.NewGuid(),"客户终止剩余交付",new(){{order.Lines[0].Id,6}}));
    }
   }
   if(!expected.TryGetValue(progress,out var ids))expected[progress]=ids=[];ids.Add(order.Id);
  }
  foreach(var (progress,ids) in expected)
  {
   var query=new SalesQuery{DeliveryProgress=progress,PageSize=1,Status="confirmed",Search="交付筛选",DateFrom=BusinessDate.Today,DateTo=BusinessDate.Today};
   var found=new List<Guid>();
   for(var page=1;page<=ids.Count;page++)
   {
    query.Page=page;var result=await f.Sales.PageAsync(query,true);Assert.Equal(ids.Count,result.Total);found.Add(Assert.Single(result.Items).Id);
   }
   Assert.Equal(ids.Order(),found.Order());
  }
  Assert.Equal(7,(await f.Sales.PageAsync(new(),true)).Total);
  Assert.Empty((await f.Sales.PageAsync(new(){DeliveryProgress="partial",Status="draft"},true)).Items);
  var quote=f.Quote();await f.Sales.SaveQuoteAsync(quote,Guid.NewGuid());
  Assert.Equal(quote.Id,Assert.Single((await f.Sales.PageAsync(new(){DeliveryProgress="received"})).Items).Id);
 });

 [Theory]
 [InlineData("fulfilled","received","全部签收","green")]
 [InlineData("fulfilled","pending","全部发货","green")]
 [InlineData("partial","pending","部分发货","amber")]
 [InlineData("delivery_ended","received","剩余交付已终止","amber")]
 [InlineData("delivery_ended","pending","剩余交付已终止","amber")]
 [InlineData("not_required","","无需发货","")]
 [InlineData("unshipped","","未发货","")]
 public void Delivery_progress_uses_the_same_language_as_the_order_detail(string delivery,string receipt,string label,string tone)
 {
  Assert.Equal(label,SalesUi.DeliveryState(delivery,receipt));
  Assert.Equal(tone,SalesUi.DeliveryTone(delivery));
 }
}
