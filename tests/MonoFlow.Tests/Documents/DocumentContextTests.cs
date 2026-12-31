using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DocumentContextTests
{
 [Theory][InlineData("shipments")][InlineData("contracts")]
 public void Related_lists_have_independent_tabs_and_keep_object_tabs_stable(string module)
 {
  var one=Guid.NewGuid();var two=Guid.NewGuid();
  Assert.NotEqual(WorkspaceTabs.Group(module).Key,WorkspaceTabs.Group($"{module}?order={one}").Key);
  Assert.NotEqual(WorkspaceTabs.Group($"{module}?order={one}").Key,WorkspaceTabs.Group($"{module}?order={two}").Key);
  Assert.Equal(WorkspaceTabs.Group($"{module}?order={one}").Key,WorkspaceTabs.Group($"{module}?order={one}&status=received").Key);
  Assert.Equal(WorkspaceTabs.Group($"{module}/{two}").Key,WorkspaceTabs.Group($"{module}/{two}?fromOrder={one}").Key);
  Assert.Equal(WorkspaceTabs.Group(module).Key,WorkspaceTabs.Group($"{module}?order=invalid").Key);
 }
 [Fact]public void Scoped_shipments_do_not_offer_tabs_that_drop_the_source_filter()
 {
  Assert.Null(InternalTabRoutes.Match($"shipments?order={Guid.NewGuid()}"));
  Assert.NotNull(InternalTabRoutes.Match("shipments"));
  Assert.NotEqual(WorkspaceTabs.Group("knowledge").Key,WorkspaceTabs.Group($"knowledge?product={Guid.NewGuid()}").Key);
 }
 [Fact]public void Delivery_reminders_open_the_delivery_area_and_manual_items_open_collaboration()
 {
  var entry=new InboxEntry{Kind="order",ResourceId=Guid.NewGuid(),Code="delivery_details"};
  Assert.EndsWith("?section=delivery",entry.Url);
  entry.Code="manual_delivery";Assert.EndsWith("?section=activity",entry.Url);
 }
 [PostgreSqlFact]public Task Shipping_and_correction_reconcile_parent_reminders_without_completing_manual_work()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);
  var draft=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=100,Quantity=10}]};
  await f.Sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await f.Sales.OrderAsync(draft.Id);
  await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await f.Sales.OrderAsync(order.Id);
  var ships=new ShipmentService(f.User,f.Db);var actor=await f.Workspace.MeAsync();
  await ships.AssignAsync(new(order.Id,order.Version,Guid.NewGuid(),[actor.Id],"本单交付"));
  var work=new DeliveryWorkService(f.User,f.Db);await work.SaveAsync(new(){OrderId=order.Id,AssigneeId=actor.Id,Title="核对安装结果"},Guid.NewGuid());
  await Drain(f);Assert.Equal("open",await DeliveryReminder(f,order.Id));
  var input=new ShipmentDraft{OrderId=order.Id,Recipient="仓库",Address="验收地址",AddressReason="本批收货资料",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=6}]};
  await ships.SaveAsync(input,Guid.NewGuid());var shipment=await ships.GetAsync(input.Id);
  await ships.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");await Drain(f);
  order=await f.Sales.OrderAsync(order.Id);Assert.Equal("partial",order.DeliveryStatus);Assert.Equal("pending",order.ReceiptStatus);
  shipment=await ships.GetAsync(shipment.Id);
  await ships.CorrectAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),"未实际发出",true,shipment.Lines.ToDictionary(l=>l.Id,l=>l.Quantity)));await Drain(f);
  Assert.Equal("open",await DeliveryReminder(f,order.Id));
  Assert.Equal("cancelled",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM automatic_work_items WHERE resource_id=@id AND code LIKE 'flow/%' AND title LIKE '%登记签收%' LIMIT 1",new{id=shipment.Id}));
  Assert.Equal("unshipped",(await f.Sales.OrderAsync(order.Id)).ReceiptStatus);
  Assert.True(Assert.Single((await ships.PageAsync(new(){OrderId=order.Id})).Items).FullyCorrected);
  input=new(){OrderId=order.Id,Recipient="仓库",Address="验收地址",AddressReason="本批收货资料",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=10}]};
  await ships.SaveAsync(input,Guid.NewGuid());shipment=await ships.GetAsync(input.Id);
  await ships.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");await Drain(f);
  Assert.Equal("cancelled",await DeliveryReminder(f,order.Id));
  Assert.Equal("pending",(await f.Sales.OrderAsync(order.Id)).ReceiptStatus);
  shipment=await ships.GetAsync(shipment.Id);await ships.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today,"签收人"),"receive");await Drain(f);
  order=await f.Sales.OrderAsync(order.Id);Assert.Equal("received",order.ReceiptStatus);Assert.Equal("fulfilled",order.DeliveryStatus);
  Assert.Contains("已全部签收",DocumentProgressState.Order(order).Summary);
  var item=Assert.Single(await work.GetAsync(order.Id));Assert.Equal("open",item.State);
  await work.CompleteAsync(order.Id,item.Id,item.Version,Guid.NewGuid(),"安装已验收");Assert.Equal("安装已验收",Assert.Single(await work.GetAsync(order.Id)).CompletionNote);
  Assert.Equal(10,(await f.Sales.OrderAsync(order.Id)).Lines[0].ShippedQuantity);
  Assert.False(await new BusinessEventProcessor(f.Db).ProcessOneAsync());
 });
 [PostgreSqlFact]public Task Quantity_summary_keeps_units_and_does_not_treat_one_corrected_unit_as_the_whole_batch()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);
  var product=new Product{Code="PACK",Name="配件",CategoryId=f.Product.CategoryId,Unit="套"};await f.Workspace.SaveProductAsync(product);await f.Workspace.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=50}]);
  var draft=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=100,Quantity=1},new(){ProductId=product.Id,UnitPrice=50,Quantity=2}]};await f.Sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await f.Sales.OrderAsync(draft.Id);await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
  var ships=new ShipmentService(f.User,f.Db);var input=new ShipmentDraft{OrderId=order.Id,Recipient="仓库",Address="验收地址",AddressReason="本批地址",Lines=order.Lines.Select(l=>new ShipmentLineDraft{OrderItemId=l.Id,Quantity=l.Quantity}).ToList()};await ships.SaveAsync(input,Guid.NewGuid());var s=await ships.GetAsync(input.Id);await ships.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await ships.GetAsync(s.Id);
  var first=s.Lines.Single(l=>l.ProductCode==f.Product.Code);await ships.CorrectAsync(new(s.Id,s.Version,Guid.NewGuid(),"此行未发出",true,new(){{first.Id,1}}));
  var batch=Assert.Single((await ships.PageAsync(new(){OrderId=order.Id})).Items);Assert.False(batch.FullyCorrected);Assert.Contains("2 套",batch.QuantitySummary);Assert.Contains("0 ",batch.QuantitySummary);
  var stranger=new UserEdit{Login="unassigned",Name="其他成员",Password="long-test-password",Roles=[]};await f.Workspace.SaveUserAsync(stranger);
  await Assert.ThrowsAsync<RuleViolation>(()=>new ShipmentService(new FixedUser(stranger.Id),f.Db).PageAsync(new(){OrderId=order.Id}));
 });
 static Task<string?> DeliveryReminder(RemainingRolloutTests.Fixture f,Guid order)=>f.Sql.ExecuteScalarAsync<string>("SELECT status FROM automatic_work_items WHERE resource_id=@order AND code='delivery_details'",new{order});
 static async Task Drain(RemainingRolloutTests.Fixture f){var worker=new BusinessEventProcessor(f.Db);var count=0;while(await worker.ProcessOneAsync()){Assert.True(++count<60,"Unexpected reconciliation loop.");}}
}
