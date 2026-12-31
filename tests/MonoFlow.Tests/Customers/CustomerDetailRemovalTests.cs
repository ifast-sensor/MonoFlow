using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class CustomerDetailRemovalTests
{
 private sealed class User(Guid id):ICurrentUser { public Task<Guid> GetIdAsync()=>Task.FromResult(id); }
 [PostgreSqlFact] public async Task Removed_details_stay_hidden_keep_history_and_enforce_permissions_and_versions()
 {
  var name="monoflow_test_"+Guid.NewGuid().ToString("N");await using var admin=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));await admin.OpenAsync();await admin.ExecuteAsync($"CREATE DATABASE {name}");
  var cs=new NpgsqlConnectionStringBuilder(admin.ConnectionString){Database=name,Pooling=false}.ConnectionString;bool passed=false;
  try
  {
   await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var who=new User(id);var ws=new WorkspaceService(who,db);
   Assert.True((await ws.MeAsync()).Has("customer.delete")); // 预置业务数据管理员含整记录删除；明细删除的前置条件在下文用无删除角色单独验证。
   var record=new Customer{Code="DETAIL",Name="联系人地址验证",Contacts=[new(){Name="原主联系人",Primary=true},new(){Name="替补联系人"},new(){Name="停用联系人",Active=false}],Addresses=[new(){Label="原收货地址",Line="上海原地址",Recipient="原收货人",DefaultShipping=true,DefaultBilling=true},new(){Label="新地址",Line="北京新地址",Recipient="新收货人"},new(){Label="停用地址",Line="旧资料",Active=false}]};await ws.SaveCustomerAsync(record);record=await ws.CustomerAsync(record.Id);
   var category=new Category{Name="测试"};await ws.SaveCategoryAsync(category);var product=new Product{Code="P01",Name="测试型号",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);var sales=new SalesService(who,db);var quote=new QuoteDraft{CustomerId=record.Id,Lines=[new(){ProductId=product.Id,UnitPrice=100,Quantity=1}]};await sales.SaveQuoteAsync(quote,Guid.NewGuid());var original=await sales.QuoteAsync(quote.Id);
   var stale=await ws.CustomerAsync(record.Id);var contact=record.Contacts.Single(x=>x.Primary);var address=record.Addresses.Single(x=>x.DefaultShipping);record.Name="尚未保存的客户名称";record.Version=await ws.RemoveCustomerContactAsync(record.Id,record.Version,contact.Id);Assert.Equal("联系人地址验证",(await ws.CustomerAsync(record.Id)).Name);record.Contacts.Remove(contact);record.Version=await ws.RemoveCustomerAddressAsync(record.Id,record.Version,address.Id);Assert.Equal("联系人地址验证",(await ws.CustomerAsync(record.Id)).Name);record.Addresses.Remove(address);record.Contacts.Single(x=>x.Active).Primary=true;record.Addresses.Single(x=>x.Active).DefaultShipping=true;record.Addresses.Single(x=>x.Active).DefaultBilling=true;await ws.SaveCustomerAsync(record);
   var loaded=await ws.CustomerAsync(record.Id);Assert.Equal(2,loaded.Contacts.Count);Assert.Equal(2,loaded.Addresses.Count);Assert.Contains(loaded.Contacts,x=>!x.Active);Assert.Contains(loaded.Addresses,x=>!x.Active);Assert.Equal("替补联系人",loaded.Contacts.Single(x=>x.Primary).Name);Assert.Equal("新地址",loaded.Addresses.Single(x=>x.DefaultShipping).Label);
   Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT removed_at IS NOT NULL AND removed_by=@id AND NOT active AND NOT is_primary FROM customer_contacts WHERE id=@contact",new{id,contact=contact.Id}));Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT removed_at IS NOT NULL AND removed_by=@id AND NOT active AND NOT default_shipping AND NOT default_billing FROM customer_addresses WHERE id=@address",new{id,address=address.Id}));
   var unchanged=await sales.QuoteAsync(quote.Id);Assert.Equal(original.Recipient,unchanged.Recipient);Assert.Equal(original.ShippingAddress,unchanged.ShippingAddress);Assert.Equal("上海原地址",unchanged.ShippingAddress);
   var later=new QuoteDraft{CustomerId=record.Id,Lines=[new(){ProductId=product.Id,UnitPrice=100,Quantity=1}]};await sales.SaveQuoteAsync(later,Guid.NewGuid());Assert.Equal("北京新地址",(await sales.QuoteAsync(later.Id)).ShippingAddress);
   await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveCustomerAsync(stale));await Assert.ThrowsAsync<RuleViolation>(()=>ws.RemoveCustomerContactAsync(stale.Id,stale.Version,loaded.Contacts[0].Id));
   contact.Primary=false;loaded.Contacts.Add(contact);await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveCustomerAsync(loaded));Assert.DoesNotContain((await ws.CustomerAsync(record.Id)).Contacts,x=>x.Id==contact.Id); // No forged resurrection through upsert.
   loaded=await ws.CustomerAsync(record.Id);var keepVersion=loaded.Version;loaded.Addresses.Add(loaded.Addresses[0]);await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveCustomerAsync(loaded));Assert.Equal(keepVersion,(await ws.CustomerAsync(record.Id)).Version);
   var readerRole=new RoleInfo{Name="只读客户",Grants=[new("customer.view",DataScope.All)]};await ws.SaveRoleAsync(readerRole);var reader=new UserEdit{Login="reader",Name="只读",Password="long-test-password",Roles=[readerRole.Id]};await ws.SaveUserAsync(reader);var limited=new WorkspaceService(new User(reader.Id),db);var cannotEdit=await limited.CustomerAsync(record.Id);await Assert.ThrowsAsync<RuleViolation>(()=>limited.RemoveCustomerContactAsync(cannotEdit.Id,cannotEdit.Version,cannotEdit.Contacts[0].Id));await Assert.ThrowsAsync<RuleViolation>(()=>limited.RemoveCustomerAddressAsync(cannotEdit.Id,cannotEdit.Version,cannotEdit.Addresses[0].Id));cannotEdit.Contacts.Clear();cannotEdit.Addresses.Clear();await Assert.ThrowsAsync<RuleViolation>(()=>limited.SaveCustomerAsync(cannotEdit));
   var detailRole=new RoleInfo{Name="资料维护",Grants=[new("customer.view",DataScope.All),new("customer.write",DataScope.All)]};await ws.SaveRoleAsync(detailRole);var detail=new UserEdit{Login="detail-editor",Name="资料维护",Password="long-test-password",Roles=[detailRole.Id]};await ws.SaveUserAsync(detail);var detailWs=new WorkspaceService(new User(detail.Id),db);
   Assert.False((await detailWs.MeAsync()).Has("customer.delete"));var own=new Customer{Code="DETAIL-GUARD",Name="无删除权限的明细维护",Contacts=[new(){Name="联系人",Primary=true}],Addresses=[new(){Label="地址",Line="上海守卫路",Recipient="收",DefaultShipping=true}]};await detailWs.SaveCustomerAsync(own);own=await detailWs.CustomerAsync(own.Id);own.Version=await detailWs.RemoveCustomerContactAsync(own.Id,own.Version,own.Contacts[0].Id);Assert.Empty((await detailWs.CustomerAsync(own.Id)).Contacts); // 明细删除只要求 customer.write，不要求整记录删除。
   loaded=await ws.CustomerAsync(record.Id);loaded.Contacts.Clear();loaded.Addresses.Clear();await ws.SaveCustomerAsync(loaded);loaded=await ws.CustomerAsync(record.Id);Assert.Empty(loaded.Contacts);Assert.Empty(loaded.Addresses);Assert.Equal(3,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_contacts WHERE customer_id=@Id AND removed_at IS NOT NULL",record));Assert.Equal(3,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_addresses WHERE customer_id=@Id AND removed_at IS NOT NULL",record));
   loaded.Contacts.Add(new(){Name="再次添加"});loaded.Addresses.Add(new(){Label="再次添加",Line="第三处地址",Recipient="新联系人",DefaultShipping=true});await ws.SaveCustomerAsync(loaded);Assert.Single((await ws.CustomerAsync(record.Id)).Contacts);Assert.Single((await ws.CustomerAsync(record.Id)).Addresses);
   if(Environment.GetEnvironmentVariable("MONOFLOW_KEEP_CUSTOMER_QA")=="1")
   {
    var ui=new Customer{Code="BROWSER",Name="明细删除界面验证",Contacts=[new(){Name="张工",Primary=true},new(){Name="李工"}],Addresses=[new(){Label="工厂",Line="上海工厂",Recipient="张工",DefaultShipping=true},new(){Label="办公室",Line="上海办公室",Recipient="李工"}]};await ws.SaveCustomerAsync(ui);
    await File.WriteAllTextAsync("/private/tmp/monoflow-customer-qa.txt",name+"\n"+ui.Id);
   }
   passed=true;
  }
  finally{NpgsqlConnection.ClearAllPools();if(!passed||Environment.GetEnvironmentVariable("MONOFLOW_KEEP_CUSTOMER_QA")!="1")if(!TestDatabaseRetention.Enabled)await admin.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
 }
}
