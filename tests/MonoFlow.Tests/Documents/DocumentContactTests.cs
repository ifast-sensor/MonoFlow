using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed class DocumentContactTests
{
 [Fact]public void Contacts_validate_membership_and_preserve_historical_snapshots()
 {
  var contact=new Contact{Name="采购",Phone="123",Primary=true};var c=new Customer{Contacts=[contact]};var snapshot=DocumentContacts.Resolve(c,null);Assert.Equal(contact.Id,snapshot.Id);
  contact.Active=false;Assert.Equal(snapshot,DocumentContacts.Resolve(c,snapshot,snapshot));Assert.Throws<RuleViolation>(()=>DocumentContacts.Resolve(c,snapshot));Assert.Throws<RuleViolation>(()=>DocumentContacts.Resolve(c,new(Guid.NewGuid(),"其他客户","","")));
  Assert.Equal(ContactSnapshot.Empty,DocumentContacts.Resolve(c,ContactSnapshot.Empty,snapshot));Assert.Throws<RuleViolation>(()=>new ContactSnapshot(null,"","123","").Validate());
 }
 [PostgreSqlFact]public Task Business_chain_independent_contacts_two_shipments_and_master_deletion()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("select id from users where login='admin'");var current=new FixedUser(user);var ws=new WorkspaceService(current,db);await DocumentPrintTests.GrantAll(ws,user);var sales=new SalesService(current,db);var contracts=new ContractService(current,db);var shipments=new ShipmentService(current,db);
  var contacts=new[]{new Contact{Name="张采购",JobTitle="采购经理",Phone="13800000001",Email="zhang@example.test",Primary=true},new Contact{Name="李助理",Phone="13800000002"},new Contact{Name="王法务",JobTitle="法务",Phone="13800000003"},new Contact{Name="赵仓管",Phone="13800000004"},new Contact{Name="陈现场",Phone="13800000005"}};
  var customer=new Customer{Code="CONTACT-C",Name="联系人闭环客户",Contacts=contacts.ToList(),Addresses=[new(){Label="上海仓库",Line="上海仓库路1号",Recipient="赵仓管",Phone="13800000004",DefaultShipping=true},new(){Label="苏州现场",Line="苏州现场路2号",Recipient="陈现场",Phone="13800000005"}]};await ws.SaveCustomerAsync(customer);
  var category=new Category{Name="联系人测试"};await ws.SaveCategoryAsync(category);var product=new Product{Code="CONTACT-P",Name="联系人测试型号",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);
  var qd=new QuoteDraft{CustomerId=customer.Id,Terms="按约定交付",Lines=[new(){ProductId=product.Id,Quantity=10,UnitPrice=100,TaxRate=0,DeliveryDate=BusinessDate.Today.AddDays(7)}]};await sales.SaveQuoteAsync(qd,Guid.NewGuid());var q=await sales.QuoteAsync(qd.Id);Assert.Equal(contacts[0].Id,q.ContactId);Assert.Equal("赵仓管",q.Recipient);
  await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");q=await sales.QuoteAsync(q.Id);await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid(),"邮件确认"),"accept");q=await sales.QuoteAsync(q.Id);var orderId=await sales.ConvertAsync(new(q.Id,q.Version,Guid.NewGuid(),BusinessDate.Today,BusinessDate.Today.AddDays(7)));var order=await sales.OrderAsync(orderId);Assert.Equal(q.BusinessContact,order.BusinessContact);
  var dates=order.Lines.ToDictionary(l=>l.Id,l=>l.DeliveryDate!.Value);await sales.SaveDeliveryAsync(new(order.Id,order.Version,Guid.NewGuid(),order.Recipient,order.Phone,order.ShippingAddress,"PO-CONTACT","",dates){Contact=ContactSnapshot.From(contacts[1]),RecipientContactId=contacts[3].Id,ShippingAddressId=customer.Addresses[0].Id});order=await sales.OrderAsync(order.Id);Assert.Equal("李助理",order.ContactName);Assert.Equal("张采购",(await sales.QuoteAsync(q.Id)).ContactName);Assert.Equal(1000,order.Gross);
  var foreign=new Customer{Code="FOREIGN-C",Name="其他客户",Contacts=[new(){Name="外部联系人"}]};await ws.SaveCustomerAsync(foreign);
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDeliveryAsync(new(order.Id,order.Version,Guid.NewGuid(),order.Recipient,order.Phone,order.ShippingAddress,"","",dates){Contact=ContactSnapshot.From(foreign.Contacts[0])}));Assert.Equal("李助理",(await sales.OrderAsync(order.Id)).ContactName);
  await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDeliveryAsync(new(order.Id,order.Version,Guid.NewGuid(),order.Recipient,order.Phone,order.ShippingAddress,"","",dates){Contact=ContactSnapshot.Empty}));
  var cd=new ContractDraft{OrderId=order.Id,Title="联系人测试合同",Terms="按约定交付",Payments=[new(){Label="合同款",Amount=1000}]};await contracts.SaveAsync(cd,Guid.NewGuid());var ct=await contracts.GetAsync(cd.Id);Assert.Equal("李助理",ct.ContactName);cd.Version=ct.Version;cd.Contact=ContactSnapshot.From(contacts[2]);cd.CounterpartySigner="刘总";cd.CounterpartySignerTitle="总经理";await contracts.SaveAsync(cd,Guid.NewGuid());ct=await contracts.GetAsync(ct.Id);Assert.Equal("王法务",ct.ContactName);Assert.Equal("刘总",ct.CounterpartySigner);Assert.Equal("李助理",(await sales.OrderAsync(order.Id)).ContactName);
  await contracts.ActAsync(new(ct.Id,ct.Version,Guid.NewGuid()),"approve");ct=await contracts.GetAsync(ct.Id);await contracts.ActAsync(new(ct.Id,ct.Version,Guid.NewGuid()),"revise");var revised=await contracts.GetAsync(ct.Id);Assert.Equal("王法务",revised.ContactName);Assert.Equal("刘总",revised.CounterpartySigner);Assert.Equal("王法务",(await contracts.GetAsync(ct.Id,1)).ContactName);
  var batches=new List<Guid>();for(var i=0;i<2;i++){var address=customer.Addresses[i];var recipient=contacts[3+i];var sd=new ShipmentDraft{OrderId=order.Id,RecipientContactId=recipient.Id,ShippingAddressId=address.Id,Recipient=recipient.Name,Phone=recipient.Phone,Address=address.Line,AddressReason=i==0?"":"第二批交付现场",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=i==0?4:6}]};await shipments.SaveAsync(sd,Guid.NewGuid());var sh=await shipments.GetAsync(sd.Id);await shipments.ActAsync(new(sh.Id,sh.Version,Guid.NewGuid(),BusinessDate.Today),"post");batches.Add(sh.Id);}
  Assert.Equal("赵仓管",(await shipments.GetAsync(batches[0])).Recipient);Assert.Equal("陈现场",(await shipments.GetAsync(batches[1])).Recipient);Assert.Equal(0,(await sales.OrderAsync(order.Id)).Lines[0].RemainingQuantity);
  customer=await ws.CustomerAsync(customer.Id);customer.Contacts[0].Phone="后来电话";await ws.SaveCustomerAsync(customer);customer=await ws.CustomerAsync(customer.Id);await ws.RemoveCustomerContactAsync(customer.Id,customer.Version,contacts[2].Id);Assert.Equal("13800000001",(await sales.QuoteAsync(q.Id)).ContactPhone);Assert.Equal("王法务",(await contracts.GetAsync(ct.Id,1)).ContactName);Assert.Equal("陈现场",(await shipments.GetAsync(batches[1])).Recipient);
  var destination=Environment.GetEnvironmentVariable("MONOFLOW_CONTACT_OUTPUT");if(destination is not null){Directory.CreateDirectory(destination);await File.WriteAllTextAsync(Path.Combine(destination,"seed.json"),JsonSerializer.Serialize(new{database=new NpgsqlConnectionStringBuilder(cs).Database,user,customer=customer.Id,quote=q.Id,order=order.Id,contract=ct.Id,shipments=batches,contacts=contacts.Select(c=>new{c.Id,c.Name}),addresses=customer.Addresses.Select(a=>new{a.Id,a.Label})}));}
 });
}
