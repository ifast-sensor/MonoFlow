using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class ServiceItemTests
{
 [Fact]public void Quantity_and_template_sources_share_explicit_semantics()
 {
  Assert.True(QuantityRules.Valid(.5m,"人天"));Assert.False(QuantityRules.Valid(.5m,"次"));Assert.False(QuantityRules.Valid(.001m,"小时"));
  Assert.Equal(120m,TierPricing.Match([new(){Minimum=.5m,UnitPrice=120}],.5m));
  var mapping=new TemplateMapping{RepeatRegions=new(){{"row/1",new("goods")},{"row/2",new("service")}}};
  var data=new OfficeRenderData([], [new(){{"item.kind","goods"},{"item.product_name","设备"}},new(){{"item.kind","service"},{"item.product_name","标定 M12"}},new(){{"item.kind","service"},{"item.product_name","现场安装"}}],"");
  Assert.Single(data.Rows(mapping)["row/1"]);Assert.Equal(2,data.Rows(mapping)["row/2"].Count);
  mapping.RepeatRegions.Remove("row/2");Assert.Throws<RuleViolation>(()=>data.Rows(mapping));
  mapping.RepeatRegions["row/2"]=new("all");Assert.Throws<RuleViolation>(()=>data.Rows(mapping));
  var old=new TemplateMapping{RepeatGroups=new(){{"row/1",""}}};old.NormalizeLoops();Assert.Equal("all",old.Loops["row/1"].Source);Assert.Empty(old.RepeatGroups);
 }
 [PostgreSqlFact]public async Task Service_specs_snapshots_fractional_completion_and_reversal_preserve_goods_flow()
 {
  var name="monoflow_test_"+Guid.NewGuid().ToString("N");await using var admin=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));await admin.OpenAsync();await admin.ExecuteAsync($"CREATE DATABASE {name}");var cs=new NpgsqlConnectionStringBuilder(admin.ConnectionString){Database=name,Pooling=false}.ConnectionString;
  try{
   await using var db=new Database(cs);await db.MigrateAsync();await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var user=new FixedUser(id);var ws=new WorkspaceService(user,db);var sales=new SalesService(user,db);var work=new ServiceCompletionService(user,db);var ship=new ShipmentService(user,db);
   var role=new RoleInfo{Name="测试全权",Grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(role);var u=(await ws.UsersAsync()).Single();await ws.SaveUserAsync(new(){Id=id,Login=u.Login,Name=u.Name,Version=u.Version,Roles=u.Roles.Append(role.Id).ToArray()});
   var cat=new Category{Name="检测"};await ws.SaveCategoryAsync(cat);var goods=new Product{Code="DEVICE",Name="设备",CategoryId=cat.Id};var service=new Product{Code="INSTALL",Name="安装服务",Kind=ProductKinds.Service,Unit="人天",CategoryId=cat.Id};await ws.SaveProductAsync(goods);await ws.SaveProductAsync(service);
   await ws.SetDefaultSkuPricesAsync(goods.Id,1,[new(){UnitPrice=100}]);await ws.SetDefaultSkuPricesAsync(service.Id,1,[new(){Minimum=.5m,UnitPrice=200}]);Assert.Equal(ProductKinds.Service,(await ws.ProductAsync(service.Id)).Kind);
   Assert.Single((await ws.ProductPageAsync(new(){Kind="service"})).Items);Assert.Single((await ws.SalesSkuPageAsync(new(){Kind="service"})).Items);
   var customer=new Customer{Code="TEST-C",Name="测试客户",Addresses=[new(){Label="工厂",Recipient="测试联系人",Line="测试地址",DefaultShipping=true}]};await ws.SaveCustomerAsync(customer);
   var draft=new OrderDraft{CustomerId=customer.Id,Lines=[new(){ProductId=goods.Id,Quantity=1,UnitPrice=100},new(){ProductId=service.Id,Quantity=1.5m,UnitPrice=200,Description="现场安装与交付说明"}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);
   Assert.Equal(400m,order.Net);Assert.Equal(ProductKinds.Service,order.Lines[1].Kind);Assert.Equal("现场安装与交付说明",order.Lines[1].Description);Assert.Equal(1.5m,order.Lines[1].Quantity);
   var product=await ws.ProductAsync(service.Id);product.Kind=ProductKinds.Goods;await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveProductAsync(product));
   await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);var line=order.Lines[1];
   await Assert.ThrowsAsync<RuleViolation>(()=>ship.SaveAsync(new(){OrderId=order.Id,Recipient=order.Recipient,Address=order.ShippingAddress,Lines=[new(){OrderItemId=line.Id,Quantity=1}]},Guid.NewGuid()));
   await Assert.ThrowsAsync<RuleViolation>(()=>work.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid(),order.Lines[0].Id,1,BusinessDate.Today,"不应接受实物")));
   var complete=new ServiceCompletionCommand(order.Id,order.Version,Guid.NewGuid(),line.Id,.5m,BusinessDate.Today,"已完成半天安装");await work.ConfirmAsync(complete);await work.ConfirmAsync(complete);order=await sales.OrderAsync(order.Id);Assert.Equal(.5m,order.Lines[1].ServiceCompletedQuantity);Assert.Equal(1m,order.Lines[1].RemainingQuantity);Assert.Equal(0,order.Lines[1].ShippedQuantity);Assert.Single(await work.HistoryAsync(order.Id));
   await Assert.ThrowsAsync<RuleViolation>(()=>sales.EndOrderAsync(new(order.Id,order.Version,Guid.NewGuid(),"取消"),"cancel"));
   await Assert.ThrowsAsync<RuleViolation>(()=>work.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid(),line.Id,1.5m,BusinessDate.Today,"超量")));
   var record=(await work.HistoryAsync(order.Id)).Single();var reverse=new ServiceReversalCommand(order.Id,order.Version,Guid.NewGuid(),record.Id,"误登记");await work.ReverseAsync(reverse);await work.ReverseAsync(reverse);order=await sales.OrderAsync(order.Id);Assert.Equal(0,order.Lines[1].ServiceCompletedQuantity);Assert.Equal(1.5m,order.Lines[1].RemainingQuantity);Assert.True((await work.HistoryAsync(order.Id)).Single().Reversed);
   await work.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid(),line.Id,1.5m,BusinessDate.Today,"完成安装"));order=await sales.OrderAsync(order.Id);Assert.Equal(0,order.Lines[1].RemainingQuantity);
   var shipment=new ShipmentDraft{OrderId=order.Id,Recipient=order.Recipient,Address=order.ShippingAddress,Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=1}]};await ship.SaveAsync(shipment,Guid.NewGuid());var s=await ship.GetAsync(shipment.Id);await ship.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");order=await sales.OrderAsync(order.Id);Assert.All(order.Lines,l=>Assert.Equal(0,l.RemainingQuantity));
   var snap=await sales.ConfirmationSnapshotAsync(order.Id);Assert.Equal(ProductKinds.Service,snap!.Document.Lines[1].Kind);Assert.Equal("现场安装与交付说明",snap.Document.Lines[1].Description);
  }finally{NpgsqlConnection.ClearAllPools();if(!TestDatabaseRetention.Enabled)await admin.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
 }
}
