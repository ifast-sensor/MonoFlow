using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Specification_pages_are_bounded_default_first_and_keep_price_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);
  var added=Enumerable.Range(0,11).Select(i=>new ProductSpecification{ProductId=product.Id,Code=$"A-{i:00}",Name=$"规格 {i}",Active=i!=2,Prices=[new(){Minimum=1,UnitPrice=50,TaxRate=13}],Values=[new(){Name="长度",Number=i+1,Unit="m"}]}).ToList();
  await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,added);
  var all=await f.Workspace.SpecificationsAsync(product.Id);var retired=all.Single(s=>s.Code=="A-10");product=await f.Workspace.ProductAsync(product.Id);
  await f.Workspace.DeleteSpecificationAsync(product.Id,product.Version,retired.Id,retired.Version);
  var pages=new List<PageResult<ProductSpecification>>();
  for(var page=1;page<=3;page++)pages.Add(await f.Workspace.SpecificationsPageAsync(product.Id,new(){Page=page,PageSize=5}));
  Assert.Equal(new[]{5,5,1},pages.Select(p=>p.Items.Count));Assert.All(pages,p=>{Assert.Equal(11,p.Total);Assert.Equal(5,p.PageSize);});
  var rows=pages.SelectMany(p=>p.Items).ToArray();Assert.Equal(11,rows.Select(s=>s.Id).Distinct().Count());Assert.True(rows[0].IsDefault);
  Assert.Equal(rows.Skip(1).Select(s=>s.Code).Order(StringComparer.Ordinal),rows.Skip(1).Select(s=>s.Code));
  Assert.DoesNotContain(rows,s=>s.Id==retired.Id);Assert.Contains(rows,s=>s.Code=="A-02"&&!s.Active);
  Assert.Equal(56.50m,Assert.Single(rows.Single(s=>s.Code=="A-01").Prices!).InclusiveUnitPrice);
  Assert.Empty((await f.Workspace.SpecificationsPageAsync(Guid.NewGuid(),new(){PageSize=5})).Items);
  Assert.Empty((await f.Db.QueryAsync(db=>db.ProductSpecificationsPageAsync(Guid.NewGuid(),product.Id,true,new(){PageSize=5}))).Items);
  var reader=await GroupUser(f,"sku-page-reader",[new("product.view",DataScope.All)]);var service=new WorkspaceService(new FixedUser(reader.Id),f.Db);
  var hidden=await service.SpecificationsPageAsync(product.Id,new(){PageSize=5});
  Assert.All(hidden.Items,s=>{Assert.Null(s.Prices);Assert.Null(s.PricesJson);Assert.Equal(0,s.PriceVersion);});
  var denied=await GroupUser(f,"sku-page-denied",[new("customer.view",DataScope.All)]);
  await Assert.ThrowsAsync<RuleViolation>(()=>new WorkspaceService(new FixedUser(denied.Id),f.Db).SpecificationsPageAsync(product.Id,new(){PageSize=5}));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SpecificationsPageAsync(product.Id,new(){PageSize=0}));
 });
}
