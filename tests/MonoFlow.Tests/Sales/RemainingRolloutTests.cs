using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class RemainingRolloutTests
{
 [Fact]public void List_queries_are_independent_snapshots_and_close_cannot_resurrect_them()
 {
  var state=new WorkspaceListState();var company=Guid.NewGuid();var user=Guid.NewGuid();state.Bind(company,user);
  var q=new SalesQuery{Search="customer",Status="confirmed",Page=3};state.Save("orders",q);q.Search="changed";
  Assert.Equal("customer",state.Open<SalesQuery>("orders").Search);Assert.Empty(state.Open<SalesQuery>("quotations").Search);
  state.Discard("orders");state.Save("orders",q);Assert.Empty(state.Open<SalesQuery>("orders").Search);
  state.Save("orders",q);state.Bind(company,Guid.NewGuid());Assert.Empty(state.Open<SalesQuery>("orders").Search);
 }
 [Fact]public void Display_precision_never_changes_financial_rules()
 {
  var p=new NumberDisplayPolicy(1,6);Assert.Equal("0.8",BusinessNumberFormatter.Parameter(0.754321m,p));Assert.Equal("12,800.123456",BusinessNumberFormatter.Price(12800.123456m,p));Assert.Equal("32,000.00",BusinessNumberFormatter.Amount(32000));Assert.Equal("3",BusinessNumberFormatter.Quantity(3));
  Assert.Throws<RuleViolation>(()=>new NumberDisplayPolicy(11,2).Validate());
 }
 [PostgreSqlFact]public Task Settings_permissions_conflicts_language_and_number_periods()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await Fixture.Create(cs);var service=new SystemDisplaySettingsService(f.User,f.Db);var original=await service.GetAsync();Assert.Equal(0,original.Branding.Revision);
  var brand=new BrandingPolicy("设备协同","业务办理","设","© {Year} Company",0);var key=Guid.NewGuid();await service.SaveBrandingAsync(brand,key);await service.SaveBrandingAsync(brand,key);var saved=await service.GetAsync();Assert.Equal(1,saved.Branding.Revision);Assert.Equal("设备协同",saved.Branding.Name);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveBrandingAsync(brand,Guid.NewGuid()));await service.SaveLanguageAsync(new("en-US"),Guid.NewGuid());var prefs=new InterfaceLanguageService(f.User,f.Db);Assert.Equal("en-US",(await prefs.GetAsync()).EffectiveLanguage);var preference=await prefs.SaveAsync("zh-CN",0);await service.SaveLanguageAsync(new("zh-CN",1),Guid.NewGuid());Assert.Equal("zh-CN",(await prefs.GetAsync()).EffectiveLanguage);await prefs.SaveAsync(null,preference.Revision);Assert.Equal("zh-CN",(await prefs.GetAsync()).EffectiveLanguage);
  var numbering=new DocumentNumberService(f.User,f.Db);var lastYear=BusinessDate.Today.Year-1;await numbering.SaveAsync(new(){Kind="QT",Year=lastYear,Prefix="QUOTE",Width=2},Guid.NewGuid());var input=f.Quote();input.Date=new(lastYear,12,31);input.ValidUntil=BusinessDate.Today.AddDays(1);await f.Sales.SaveQuoteAsync(input,Guid.NewGuid());var q=await f.Sales.QuoteAsync(input.Id);Assert.StartsWith("QUOTE-"+lastYear,q.Number);Assert.Equal(input.Date,q.NumberingDate);
  var rule=(await numbering.GetAsync()).Single(x=>x.Kind=="QT");Assert.Equal(1,rule.LastValue);await Assert.ThrowsAsync<RuleViolation>(()=>numbering.SaveAsync(new(){Kind="QT",Year=lastYear,Prefix="X",Revision=rule.Revision},Guid.NewGuid()));await numbering.SetYearAsync(new("QT",lastYear,rule.Revision,Guid.NewGuid(),false));var second=f.Quote();second.Date=input.Date;second.ValidUntil=input.ValidUntil;await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveQuoteAsync(second,Guid.NewGuid()));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));var audit=await f.Workspace.AuditPageAsync(new(){Search="denied.",PageSize=1},BusinessDate.Today,BusinessDate.Today);Assert.True(audit.Total>=3);Assert.Single(audit.Items);Assert.DoesNotContain("reader-password",audit.Items[0].Details);
  var role=new RoleInfo{Name="查看系统",Grants=[new("system.info",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);var reader=new UserEdit{Login="settingsreader",Name="reader",Password="reader-password-123",Roles=[role.Id]};await f.Workspace.SaveUserAsync(reader);var restricted=new SystemDisplaySettingsService(new FixedUser(reader.Id),f.Db);Assert.Equal("设备协同",(await restricted.GetAsync()).Branding.Name);await Assert.ThrowsAsync<RuleViolation>(()=>restricted.SaveNumbersAsync(new(),Guid.NewGuid()));
 });
 [PostgreSqlFact]public Task Outbox_replay_tasks_comments_and_revoked_access()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await Fixture.Create(cs);var draft=f.Quote();await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var q=await f.Sales.QuoteAsync(draft.Id);await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");
  var processor=new BusinessEventProcessor(f.Db);for(var i=0;i<20&&await processor.ProcessOneAsync();i++){}
  var inbox=new BusinessInboxService(f.User,f.Db);var notices=await inbox.PageAsync(new());Assert.Single(notices.Items);await inbox.MarkReadAsync(notices.Items[0].Id);Assert.Empty((await inbox.PageAsync(new())).Items);Assert.Single((await inbox.PageAsync(new(),history:true)).Items);Assert.False(await processor.ProcessOneAsync());
  var comments=new DocumentCommentService(f.User,f.Db);var target=new BusinessTarget("quotation",q.Id);var input=new CommentInput(target,Guid.NewGuid(),0,Guid.NewGuid(),"price notes");await comments.SaveAsync(input);await comments.SaveAsync(input);var c=Assert.Single(await comments.PageAsync(target));await comments.SaveAsync(input with{Version=c.Version,Key=Guid.NewGuid(),Body="revised"});Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_comment_revisions"));Assert.DoesNotContain("price notes",string.Join(" ",await f.Sql.QueryAsync<string>("SELECT safe_details FROM audit_log")));
  var od=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=100}]};await f.Sales.SaveOrderDraftAsync(od,Guid.NewGuid());var order=await f.Sales.OrderAsync(od.Id);await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));for(var i=0;i<20&&await processor.ProcessOneAsync();i++){}
  Assert.Contains((await inbox.PageAsync(new(),tasks:true)).Items,x=>x.Code=="delivery_details");order=await f.Sales.OrderAsync(order.Id);await f.Sales.SaveDeliveryPlanAsync(new(order.Id,order.Version,Guid.NewGuid(),"recipient","phone","address","","",order.Lines.ToDictionary(l=>l.Id,l=>(DateOnly?)BusinessDate.Today),"补齐"));for(var i=0;i<20&&await processor.ProcessOneAsync();i++){}
  Assert.DoesNotContain((await inbox.PageAsync(new(),tasks:true)).Items,x=>x.Code=="delivery_details");
 });
 [PostgreSqlFact]public Task Billing_ratio_and_exception_ledgers_preserve_frozen_facts()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await Fixture.Create(cs);var commands=new FulfillmentExceptionService(f.User,f.Db);var ships=new ShipmentService(f.User,f.Db);
  var input=new OrderDraft{CustomerId=f.Customer.Id,CustomerPoDate=BusinessDate.Today.AddDays(-1),Billing=new(){Name="旧开票抬头",TaxNo="OLD"},Lines=[new(){ProductId=f.Product.Id,Quantity=10,UnitPrice=100}]};await f.Sales.SaveOrderDraftAsync(input,Guid.NewGuid());var o=await f.Sales.OrderAsync(input.Id);await f.Sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));o=await f.Sales.OrderAsync(o.Id);var frozen=(await f.Sales.ConfirmationSnapshotAsync(o.Id))!.SnapshotJson;
  Assert.Equal("旧开票抬头",o.Billing?.Name);Assert.Equal(input.CustomerPoDate,o.CustomerPoDate);
  var contracts=new ContractService(f.User,f.Db);var contractDraft=new ContractDraft{OrderId=o.Id,Title="比例合同",Terms="约定",Payments=[new(){Label="首款",Percentage=33.333333m},new(){Label="尾款",Percentage=66.666667m}]};await contracts.SaveAsync(contractDraft,Guid.NewGuid());var contract=await contracts.GetAsync(contractDraft.Id);Assert.Equal(1000,contract.Payments.Sum(x=>x.Amount));Assert.Equal(333.33m,contract.Payments[0].Amount);Assert.Equal("旧开票抬头",contract.Billing?.Name);
  await contracts.CancelAsync(new(contract.Id,contract.Version,Guid.NewGuid(),"客户取消合同"));
  var sd=new ShipmentDraft{OrderId=o.Id,Recipient="王",Address="地址",AddressReason="本批地址",Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=4}]};await ships.SaveAsync(sd,Guid.NewGuid());var s=await ships.GetAsync(sd.Id);await ships.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await ships.GetAsync(s.Id);
  var ret=new ActualReturn(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"实际收到退回",new(){{s.Lines[0].Id,1}});await commands.ReturnAsync(ret);await commands.ReturnAsync(ret);Assert.Equal(3,(await commands.ReturnAvailableAsync(s.Id)).Values.Sum());
  // There are four shipped units, one returned: three remain returnable, shipping facts remain four.
  Assert.Equal(3,(await commands.ReturnAvailableAsync(s.Id))[s.Lines[0].Id]);Assert.Equal(4,(await f.Sales.OrderAsync(o.Id)).Lines[0].ShippedQuantity);
  s=await ships.GetAsync(s.Id);await Assert.ThrowsAsync<RuleViolation>(()=>commands.ReturnAsync(ret with{Version=s.Version,Key=Guid.NewGuid(),Quantities=new(){{s.Lines[0].Id,4}}}));
  await ships.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"收货人"),"receive");o=await f.Sales.OrderAsync(o.Id);var terminate=new QuantityTermination(o.Id,o.Version,Guid.NewGuid(),"客户终止剩余六台",new(){{o.Lines[0].Id,6}});await commands.TerminateAsync(terminate);await commands.TerminateAsync(terminate);o=await f.Sales.OrderAsync(o.Id);Assert.Equal("delivery_ended",o.DeliveryStatus);Assert.Equal(6,o.Lines[0].TerminatedQuantity);await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM order_quantity_terminations WHERE order_id=@Id",o));Assert.Equal(0,o.Lines[0].RemainingQuantity);Assert.Equal(10,o.Lines[0].Quantity);Assert.Equal(frozen,(await f.Sales.ConfirmationSnapshotAsync(o.Id))!.SnapshotJson);
  await f.Sales.EndOrderAsync(new(o.Id,o.Version,Guid.NewGuid(),"全部事项已结",true),"close");o=await f.Sales.OrderAsync(o.Id);await commands.ReopenAsync(new(o.Id,o.Version,Guid.NewGuid(),"补充记录需纠错",true));Assert.Equal("confirmed",(await f.Sales.OrderAsync(o.Id)).Status);Assert.Contains(await commands.HistoryAsync(o.Id),r=>r.Kind=="reopen");
  var replace=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=100}]};await f.Sales.SaveOrderDraftAsync(replace,Guid.NewGuid());var old=await f.Sales.OrderAsync(replace.Id);await f.Sales.ConfirmAsync(new(old.Id,old.Version,Guid.NewGuid()));old=await f.Sales.OrderAsync(old.Id);var rc=new OrderExceptionCommand(old.Id,old.Version,Guid.NewGuid(),"客户改型号",true);var fresh=await commands.ReplaceAsync(rc);Assert.Equal(fresh,await commands.ReplaceAsync(rc));Assert.Equal("cancelled",(await f.Sales.OrderAsync(old.Id)).Status);Assert.Equal("draft",(await f.Sales.OrderAsync(fresh)).Status);Assert.Equal(old.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT replaces_order_id FROM orders WHERE id=@fresh",new{fresh}));
 });
 internal sealed record Fixture(Database Db,NpgsqlConnection Sql,FixedUser User,WorkspaceService Workspace,SalesService Sales,Customer Customer,Product Product):IAsyncDisposable
 {
  public QuoteDraft Quote()=>new(){CustomerId=Customer.Id,Lines=[new(){ProductId=Product.Id,UnitPrice=100}]};
  public static async Task<Fixture> Create(string cs){var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var user=new FixedUser(id);var ws=new WorkspaceService(user,db);var role=new RoleInfo{Name="本轮全权",Grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(role);var u=Assert.Single(await ws.UsersAsync());await ws.SaveUserAsync(new(){Id=u.Id,Version=u.Version,Login=u.Login,Name=u.Name,Roles=u.Roles.Append(role.Id).ToArray()});var category=new Category{Name="设备"};await ws.SaveCategoryAsync(category);var customer=new Customer{Code="C",Name="客户"};await ws.SaveCustomerAsync(customer);var product=new Product{Code="P",Name="设备",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);return new(db,sql,user,ws,new(user,db),customer,product);}
  public async ValueTask DisposeAsync(){await Sql.DisposeAsync();await Db.DisposeAsync();}
 }
}
