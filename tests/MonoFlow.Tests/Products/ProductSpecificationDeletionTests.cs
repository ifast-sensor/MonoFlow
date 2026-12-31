using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Sku_delete_preserves_default_enforces_versions_and_prevents_new_selection()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var standard=Assert.Single(await f.Workspace.SpecificationsAsync(p.Id));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.DeleteSpecificationAsync(p.Id,p.Version,standard.Id,standard.Version));
  var sku=Cable(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);p=await f.Workspace.ProductAsync(p.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.DeleteSpecificationAsync(p.Id,p.Version-1,sku.Id,sku.Version));await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.DeleteSpecificationAsync(p.Id,p.Version,sku.Id,sku.Version-1));
  var other=new Product{CategoryId=p.CategoryId,Code="OTHER-DELETE",Name="其他型号"};await f.Workspace.SaveProductAsync(other);other=await f.Workspace.ProductAsync(other.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.DeleteSpecificationAsync(other.Id,other.Version,sku.Id,sku.Version));
  await f.Workspace.DeleteSpecificationAsync(p.Id,p.Version,sku.Id,sku.Version);Assert.Equal(standard.Id,Assert.Single(await f.Workspace.SpecificationsAsync(p.Id)).Id);Assert.Equal(p.Version+1,(await f.Workspace.ProductAsync(p.Id)).Version);
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT removed_at IS NOT NULL AND NOT active FROM product_specifications WHERE id=@Id",sku));
  var sales=new SalesService(new FixedUser(f.User),f.Db);await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(SkuOrder(f,sku),Guid.NewGuid()));await Assert.ThrowsAsync<RuleViolation>(()=>sales.SuggestSpecificationAsync(p.Id,sku.Id,1));
  // A stale edit cannot resurrect a retired specification.
  p=await f.Workspace.ProductAsync(p.Id);await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.delete'");
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.DeleteSpecificationAsync(p.Id,p.Version,standard.Id,standard.Version));
 });
 [PostgreSqlFact]
 public Task Retired_sku_saved_quote_can_edit_convert_confirm_contract_and_ship_using_frozen_snapshot()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var sku=Cable(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);
  var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new QuoteDraft{CustomerId=f.Customer,Lines=SkuOrder(f,sku).Lines};await sales.SaveQuoteAsync(draft,Guid.NewGuid());var quote=await sales.QuoteAsync(draft.Id);var snapshot=quote.Lines[0].SpecificationJson;
  p=await f.Workspace.ProductAsync(p.Id);await f.Workspace.DeleteSpecificationAsync(p.Id,p.Version,sku.Id,sku.Version);
  var edit=(QuoteDraft)SalesService.Draft(quote,"quotation");edit.Terms="按原规格交付";await sales.SaveQuoteAsync(edit,Guid.NewGuid());quote=await sales.QuoteAsync(draft.Id);Assert.Equal(snapshot,quote.Lines[0].SpecificationJson);Assert.Equal(50,quote.Lines[0].UnitPrice);Assert.False(quote.NeedsReview);
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.CopyAsync(new("quotation",quote.Id,quote.Version,Guid.NewGuid())));
  // Appending a new line is a new selection, even in an old document.
  var append=(QuoteDraft)SalesService.Draft(quote,"quotation");append.Lines.Add(SkuOrder(f,sku).Lines[0]);await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveQuoteAsync(append,Guid.NewGuid()));
  await sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid()),"issue");quote=await sales.QuoteAsync(quote.Id);await sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid(),"接受原规格"),"accept");quote=await sales.QuoteAsync(quote.Id);
  var orderId=await sales.ConvertAsync(new(quote.Id,quote.Version,Guid.NewGuid(),BusinessDate.Today,null));var order=await sales.OrderAsync(orderId);Assert.Equal(snapshot,order.Lines[0].SpecificationJson);
  await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
  var contracts=new ContractService(new FixedUser(f.User),f.Db);var contractId=await contracts.SaveAsync(new(){OrderId=order.Id,Title="原规格合同",Terms="按原规格交付",Payments=[new(){Position=1,Label="货款",Amount=300,Trigger="签署后"}]},Guid.NewGuid());var contract=await contracts.GetAsync(contractId);Assert.Equal(snapshot,contract.Lines[0].SpecificationJson);
  var shipments=new ShipmentService(new FixedUser(f.User),f.Db);var shipmentId=await shipments.SaveAsync(new(){OrderId=order.Id,Recipient="张工",Phone="123",Address="上海测试路",Lines=order.Lines.Select(l=>new ShipmentLineDraft{OrderItemId=l.Id,Quantity=l.Quantity}).ToList()},Guid.NewGuid());var shipment=await shipments.GetAsync(shipmentId);Assert.Equal(snapshot,shipment.Lines[0].SpecificationJson);
  await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);var print=await DocumentPrintService.Source(db,actor,new("quotation",quote.Id,quote.Revision));Assert.Contains("5 m",print.Data.Items[0]["item.name"]);return true;});
 });
}
