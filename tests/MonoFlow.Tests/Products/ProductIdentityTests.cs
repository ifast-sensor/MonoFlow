using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ProductIdentityTests
{
 [Theory]
 [InlineData("", "", "")][InlineData("Brand", "", "Brand")][InlineData("", "Maker", "Maker")]
 [InlineData(" Brand ", "brand", "Brand")][InlineData("Brand", "Maker", "Brand / Maker")]
 public void Combined_identity_omits_blanks_and_duplicates(string brand,string maker,string expected)
  =>Assert.Equal(expected,OfficeRenderData.BrandManufacturer(brand,maker));


 [PostgreSqlFact]
 public Task Brand_catalog_defaults_validation_and_explicit_blanks()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);var ws=f.Workspace;
  var brand=new ProductBrand{Name="Own brand",Default=true};await ws.SaveProductBrandAsync(brand);
  var fresh=await ws.NewProductAsync();Assert.Equal(brand.Id,fresh.BrandId);Assert.Equal("Own brand",fresh.Brand);
  Assert.Null((await ws.ProductAsync(f.Product.Id)).BrandId);
  fresh.BrandId=null;fresh.Name="External";fresh.CategoryId=f.Product.CategoryId;await ws.SaveProductAsync(fresh);
  Assert.Empty((await ws.ProductAsync(fresh.Id)).Brand);
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveProductBrandAsync(new(){Name="own BRAND"}));
  var other=new ProductBrand{Name="External brand",Default=true};await ws.SaveProductBrandAsync(other);
  Assert.Equal(other.Id,(await ws.ProductBrandsAsync()).Single(b=>b.Default).Id);
  fresh=await ws.ProductAsync(fresh.Id);fresh.BrandId=brand.Id;await ws.SaveProductAsync(fresh);
  brand=(await ws.ProductBrandsAsync()).Single(b=>b.Id==brand.Id);brand.Name="Renamed";brand.Active=false;await ws.SaveProductBrandAsync(brand);
  fresh=await ws.ProductAsync(fresh.Id);Assert.Equal("Renamed",fresh.Brand);fresh.Description="Other edit";await ws.SaveProductAsync(fresh);
  var invalid=await ws.NewProductAsync();invalid.Name="Invalid";invalid.CategoryId=f.Product.CategoryId;invalid.BrandId=brand.Id;
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveProductAsync(invalid));
  Assert.Equal("Renamed",(await ws.ProductPageAsync(new(){Search="External"})).Items.Single().Brand);
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveProductBrandAsync(brand));
 });
 [PostgreSqlFact]
 public Task Brand_catalog_reuses_product_permissions()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);var ws=f.Workspace;
  await ws.SaveProductBrandAsync(new(){Name="Own brand"});
  var role=new RoleInfo{Name="Products read",Grants=[new("product.view",DataScope.All)]};await ws.SaveRoleAsync(role);
  var user=new UserEdit{Login="brand-reader",Name="Reader",Password="long-test-password",Roles=[role.Id]};await ws.SaveUserAsync(user);
  var reader=new WorkspaceService(new FixedUser(user.Id),f.Db);Assert.Equal("Own brand",(await reader.ProductBrandsAsync()).Single().Name);
  await Assert.ThrowsAsync<RuleViolation>(()=>reader.SaveProductBrandAsync(new(){Name="Changed"}));
 });

 [PostgreSqlFact]
 public Task Identity_snapshots_survive_edits_conversion_contracts_and_shipments_and_print_in_both_formats()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);var ws=new WorkspaceService(f.User,f.Db);
  var product=await ws.ProductAsync(f.Product.Id);var legacy=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100}]};await f.Sales.SaveDirectOrderAsync(legacy,Guid.NewGuid());
  var brand=new ProductBrand{Name="Original brand"};await ws.SaveProductBrandAsync(brand);product.BrandId=brand.Id;await ws.SaveProductAsync(product);
  var input=new QuoteDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=product.Id,Quantity=2,UnitPrice=100}]};
  await f.Sales.SaveQuoteAsync(input,Guid.NewGuid());var quote=await f.Sales.QuoteAsync(input.Id);
  brand=(await ws.ProductBrandsAsync()).Single();brand.Name="Changed brand";await ws.SaveProductBrandAsync(brand);
  input.Version=quote.Version;input.Lines=quote.Lines.Select(QuoteLineInput.From).ToList();input.Terms="Other change";await f.Sales.SaveQuoteAsync(input,Guid.NewGuid());quote=await f.Sales.QuoteAsync(quote.Id);
  Assert.Equal("Original brand",quote.Lines.Single().Brand);
  var old=await f.Sales.OrderAsync(legacy.Id);legacy.Version=old.Version;legacy.Lines=old.Lines.Select(QuoteLineInput.From).ToList();legacy.Terms="Edit without refreshing product identity";
  await f.Sales.SaveOrderDraftAsync(legacy,Guid.NewGuid());Assert.Empty((await f.Sales.OrderAsync(legacy.Id)).Lines.Single().Brand);
  await f.Sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid()),"issue");quote=await f.Sales.QuoteAsync(quote.Id);
  await f.Sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid(),"Accepted"),"accept");quote=await f.Sales.QuoteAsync(quote.Id);
  var orderId=await f.Sales.ConvertAsync(new(quote.Id,quote.Version,Guid.NewGuid(),BusinessDate.Today,null));var order=await f.Sales.OrderAsync(orderId);
  Assert.Equal("Original brand",order.Lines.Single().Brand);await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
  var contracts=new ContractService(f.User,f.Db);var contract=new ContractDraft{OrderId=order.Id,Title="Identity contract",Payments=[new(){Label="Full",Amount=200}]};await contracts.SaveAsync(contract,Guid.NewGuid());
  Assert.Equal("Original brand",(await contracts.GetAsync(contract.Id)).Lines.Single().Brand);
  var shipments=new ShipmentService(f.User,f.Db);var shipment=new ShipmentDraft{OrderId=order.Id,Recipient="Recipient",Address="Address",Lines=order.Lines.Select(l=>new ShipmentLineDraft{OrderItemId=l.Id,Quantity=l.Quantity}).ToList()};await shipments.SaveAsync(shipment,Guid.NewGuid());
  Assert.Equal("Original brand",(await shipments.GetAsync(shipment.Id)).Lines.Single().Brand);
  await f.Db.RunAsync(async db=>{
   var actor=await db.ActorAsync((await ws.MeAsync()).Id);
   foreach(var target in new[]{new PrintTarget("quotation",quote.Id),new PrintTarget("contract",contract.Id),new PrintTarget("shipment",shipment.Id)})
   {
    var source=await DocumentPrintService.Source(db,actor,target);var item=Assert.Single(source.Data.Items);
    Assert.Equal("Original brand",item["item.brand"]);Assert.Empty(item["item.manufacturer"]);
    Assert.Equal("Original brand",item["item.brand_manufacturer"]);
    foreach(var format in new[]{"docx","xlsx"})
    {
     var entries=TemplateIntakeTests.Entries(target.Kind,format);
     entries=entries.Select(e=>(e.Name,Text:format=="docx"?e.Text.Replace("</w:tr>","<w:tc><w:p><w:r><w:t>item.brand_manufacturer</w:t></w:r></w:p></w:tc></w:tr>"):e.Text.Replace("</row><row r='21'>","<c r='Z20' t='inlineStr'><is><t>item.brand_manufacturer</t></is></c></row><row r='21'>"))).ToList();
     var bytes=TemplateIntakeTests.Zip(entries);var structure=new OfficeTemplateInspector().Inspect("source."+format,bytes);
     var mapping=TemplateIntakeTests.GoodMapping(target.Kind,structure);
     var output=new OfficeTemplateRenderer().Render(format,target.Kind,bytes,mapping,source.Data);
     Assert.Contains("Original brand",DocumentPrintTests.Text(output));Assert.DoesNotContain("Changed brand",DocumentPrintTests.Text(output));
    }
   }
   return true;
  });
  // Newly created direct orders get the new values; old documents keep their own snapshot.
  var direct=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100}]};await f.Sales.SaveDirectOrderAsync(direct,Guid.NewGuid());
  Assert.Equal("Changed brand",(await f.Sales.OrderAsync(direct.Id)).Lines.Single().Brand);
 });
}
