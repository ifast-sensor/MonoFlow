using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SalesQuickCreateTests
{
 [PostgreSqlFact]public Task Quick_customer_is_owned_by_the_actor_idempotent_and_usable_in_orders_and_quotes()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");var login=(await new AuthenticationService(db).LoginAsync("admin","long-test-password"))!.Value;var current=new FixedUser(login.Id);var ws=new WorkspaceService(current,db);await DocumentPrintTests.GrantAll(ws,login.Id);
  var input=new SalesCustomerCreate("quick-c","快捷客户",ContactName:"张工",Phone:"123",Email:"contact@example.com");var key=Guid.NewGuid();var id=await ws.CreateSalesCustomerAsync(key,input);Assert.Equal(id,await ws.CreateSalesCustomerAsync(key,input));var c=await ws.CustomerAsync(id);Assert.Equal(login.Id,c.OwnerId);Assert.Equal("QUICK-C",c.Code);Assert.Equal("张工",Assert.Single(c.Contacts).Name);Assert.True(c.Contacts[0].Primary);
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesCustomerAsync(key,input with{Name="替换请求"}));await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesCustomerAsync(Guid.NewGuid(),input));await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesCustomerAsync(Guid.NewGuid(),new("BAD-CONTACT","无联系人姓名",Phone:"123")));
  var category=new Category{Name="快捷分类"};await ws.SaveCategoryAsync(category);var product=await ws.CreateSalesProductAsync(Guid.NewGuid(),new("QUICK-P","快捷型号",category.Id,"台",12.345678m));var sales=new SalesService(current,db);var price=await sales.SuggestAsync(product,1);Assert.Equal(12.345678m,price.UnitPrice);
  var order=await sales.SaveOrderDraftAsync(new(){CustomerId=id,Lines=[new(){ProductId=product,Quantity=1,UnitPrice=price.UnitPrice}]},Guid.NewGuid());var quote=await sales.SaveQuoteAsync(new(){CustomerId=id,Lines=[new(){ProductId=product,Quantity=1,UnitPrice=price.UnitPrice}]},Guid.NewGuid());Assert.Equal(id,(await sales.OrderAsync(order)).CustomerId);Assert.Equal(id,(await sales.QuoteAsync(quote)).CustomerId);
  await using var sql=new NpgsqlConnection(cs);Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));
 });
 [PostgreSqlFact]public Task Quick_product_and_starting_price_commit_together_and_reject_invalid_category_or_price()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");var login=(await new AuthenticationService(db).LoginAsync("admin","long-test-password"))!.Value;var ws=new WorkspaceService(new FixedUser(login.Id),db);await DocumentPrintTests.GrantAll(ws,login.Id);var category=new Category{Name="分类"};await ws.SaveCategoryAsync(category);await using var sql=new NpgsqlConnection(cs);
  var input=new SalesProductCreate("P-QC","设备",category.Id,"台",9m);var key=Guid.NewGuid();var id=await ws.CreateSalesProductAsync(key,input);Assert.Equal(id,await ws.CreateSalesProductAsync(key,input));var p=await ws.ProductAsync(id);Assert.Equal(2,p.Version);Assert.Equal(1,p.DefaultSkuPriceVersion);Assert.Equal(9m,Assert.Single(p.DefaultSkuPrices!).UnitPrice);Assert.Equal(1,p.DefaultSkuPrices![0].Minimum);
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesProductAsync(key,input with{UnitPrice=10}));await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesProductAsync(Guid.NewGuid(),input));
  foreach(var price in new decimal?[]{null,-1,0.1234567m})await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesProductAsync(Guid.NewGuid(),input with{Code="BAD-PRICE",UnitPrice=price}));await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesProductAsync(Guid.NewGuid(),input with{Code="BAD-CAT",CategoryId=Guid.NewGuid()}));
  var inactive=new Category{Name="停用分类",Active=false};await ws.SaveCategoryAsync(inactive);await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesProductAsync(Guid.NewGuid(),input with{Code="INACTIVE",CategoryId=inactive.Id}));
  await sql.ExecuteAsync("ALTER TABLE sku_price_versions ADD CONSTRAINT quick_price_probe CHECK((tiers_json->0->>'UnitPrice')::numeric<100)");await Assert.ThrowsAsync<RuleViolation>(()=>ws.CreateSalesProductAsync(Guid.NewGuid(),input with{Code="ROLLBACK",UnitPrice=100}));Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM sku_price_versions"));
 });
 [PostgreSqlFact]public Task Quick_create_requires_read_and_write_permissions_and_never_adds_missing_price_authority()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");var login=(await new AuthenticationService(db).LoginAsync("admin","long-test-password"))!.Value;var ws=new WorkspaceService(new FixedUser(login.Id),db);await DocumentPrintTests.GrantAll(ws,login.Id);var category=new Category{Name="分类"};await ws.SaveCategoryAsync(category);
  var role=new RoleInfo{Name="销售录入",Grants=[new("customer.view",DataScope.Owner),new("customer.write",DataScope.Owner),new("product.view",DataScope.All),new("product.write",DataScope.All),new("product.price.read",DataScope.All)]};await ws.SaveRoleAsync(role);var user=new UserEdit{Login="seller",Name="业务员",Password="long-test-password",Roles=[role.Id]};await ws.SaveUserAsync(user);var own=new WorkspaceService(new FixedUser(user.Id),db);var c=await own.CreateSalesCustomerAsync(Guid.NewGuid(),new("OWN-C","本人客户"));Assert.Equal(user.Id,(await own.CustomerAsync(c)).OwnerId);
  await Assert.ThrowsAsync<RuleViolation>(()=>own.CreateSalesProductAsync(Guid.NewGuid(),new("NO-PRICE","无价格权限",category.Id,"台",9)));
  await using var sql=new NpgsqlConnection(cs);await sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id=@id AND permission='customer.view'",new{id=role.Id});await Assert.ThrowsAsync<RuleViolation>(()=>own.CreateSalesCustomerAsync(Guid.NewGuid(),new("NO-READ","无查看权限")));Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));
 });
}
