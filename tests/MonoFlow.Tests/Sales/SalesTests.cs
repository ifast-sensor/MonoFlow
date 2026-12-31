using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class SalesTests
{
    [Fact]public void Pricing_preserves_tax_and_allocates_every_cent_deterministically()
    {
        var baseLine=new SalesLine{Quantity=2,UnitPrice=12000,DiscountPercent=10,TaxRate=13};
        var b=PricingCalculator.Calculate([baseLine],null);Assert.Equal(21600,b.Net);Assert.Equal(2808,b.Tax);Assert.Equal(24408,b.Gross);
        var lines=new List<SalesLine>{new(){Id=Guid.Parse("00000000-0000-0000-0000-000000000001"),Quantity=1,UnitPrice=100,DiscountPercent=0,TaxRate=13},new(){Id=Guid.Parse("00000000-0000-0000-0000-000000000002"),Quantity=1,UnitPrice=100,DiscountPercent=0,TaxRate=6},new(){Quantity=1,UnitPrice=0,DiscountPercent=0,TaxRate=0}};
        var total=PricingCalculator.Calculate(lines,200.01m);Assert.Equal(200.01m,total.Gross);Assert.Equal(total.Gross,total.Net+total.Tax);Assert.Equal(0,lines[2].Gross);Assert.Equal(18.99m,lines.Sum(l=>l.AllocatedDiscount));Assert.All(lines,l=>Assert.Equal(l.Gross,l.Net+l.Tax));
        var first=lines.Select(l=>l.Gross).ToArray();lines.Reverse();PricingCalculator.Calculate(lines,200.01m);Assert.Equal(Enumerable.Reverse(first),lines.Select(l=>l.Gross));
        var ties=new[]{new SalesLine{Id=Guid.Parse("00000000-0000-0000-0000-000000000001"),UnitPrice=1,DiscountPercent=0,TaxRate=0},new SalesLine{Id=Guid.Parse("00000000-0000-0000-0000-000000000002"),UnitPrice=1,DiscountPercent=0,TaxRate=0}};PricingCalculator.Calculate(ties,0.01m);Assert.Equal(.01m,ties[0].Gross);Assert.Equal(0,ties[1].Gross);
        Assert.Throws<RuleViolation>(()=>PricingCalculator.Calculate(lines,220));Assert.Throws<RuleViolation>(()=>PricingCalculator.Calculate(lines,1.001m));
        var large=new SalesLine{Quantity=9999999,UnitPrice=999999999,DiscountPercent=0,TaxRate=0};var largeTotal=PricingCalculator.Calculate([large],9999998980000000.01m);Assert.Equal(9999998980000000.01m,largeTotal.Gross);
        Assert.Equal("QT-2026-1000000",DocumentNumbers.Format("QT",2026,1000000));Assert.Equal("SO-2027-000001",DocumentNumbers.Format("SO",2027,1));
    }
    [PostgreSqlFact]public async Task Quotation_and_order_titles_save_list_search_copy_and_convert()
    {
        var adminCs=Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN")!;var name="monoflow_test_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(adminCs);await admin.OpenAsync();await admin.ExecuteAsync($"CREATE DATABASE {name}");var cs=new NpgsqlConnectionStringBuilder(adminCs){Database=name,Pooling=false}.ConnectionString;
        try
        {
            await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");
            await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");
            var ws=new WorkspaceService(new FixedUser(id),db);var sales=new SalesService(new FixedUser(id),db);
            var category=new Category{Name="标题测试"};await ws.SaveCategoryAsync(category);
            var customer=new Customer{Code="CT01",Name="标题客户"};await ws.SaveCustomerAsync(customer);
            var product=new Product{Code="PT01",Name="标题型号",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){Minimum=1,UnitPrice=100}]);
            var quote=new QuoteDraft{CustomerId=customer.Id,Title="整线检测设备",Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100,TaxRate=13}]};
            await sales.SaveQuoteAsync(quote,Guid.NewGuid());
            var saved=await sales.QuoteAsync(quote.Id);Assert.Equal("整线检测设备",saved.Title);
            Assert.Equal("整线检测设备",Assert.Single((await sales.PageAsync(new(),false)).Items).Title);
            Assert.Single((await sales.PageAsync(new(){Search="整线检测"},false)).Items);
            await sales.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid()),"issue");saved=await sales.QuoteAsync(saved.Id);
            await sales.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid(),"客户邮件确认整线方案"),"accept");saved=await sales.QuoteAsync(saved.Id);
            var orderId=await sales.ConvertAsync(new(saved.Id,saved.Version,Guid.NewGuid(),BusinessDate.Today,null));
            var order=await sales.OrderAsync(orderId);Assert.Equal("整线检测设备",order.Title);
            Assert.Equal("整线检测设备",Assert.Single((await sales.PageAsync(new(),true)).Items).Title);
            var copy=await sales.CopyAsync(new("order",order.Id,order.Version,Guid.NewGuid()));Assert.Equal("整线检测设备",(await sales.OrderAsync(copy)).Title);
            var direct=new OrderDraft{CustomerId=customer.Id,Title="备用机",Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100,TaxRate=13}]};
            await sales.SaveDirectOrderAsync(direct,Guid.NewGuid());
            var draft=await sales.OrderAsync(direct.Id);Assert.Equal("备用机",draft.Title);
            direct.Version=draft.Version;direct.Title="备用机 B";await sales.SaveOrderDraftAsync(direct,Guid.NewGuid());
            Assert.Equal("备用机 B",(await sales.OrderAsync(direct.Id)).Title);
            await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(new(){CustomerId=customer.Id,Title=new string('x',121),Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100,TaxRate=13}]},Guid.NewGuid()));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();if(!TestDatabaseRetention.Enabled)await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        }
    }
    [PostgreSqlFact]public async Task Quote_order_transactions_permissions_history_and_idempotency()
    {
        var adminCs=Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN")!;var name="monoflow_test_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(adminCs);await admin.OpenAsync();await admin.ExecuteAsync($"CREATE DATABASE {name}");var cs=new NpgsqlConnectionStringBuilder(adminCs){Database=name,Pooling=false}.ConnectionString;
        try
        {
            await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await db.MigrateAsync();
            await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var ws=new WorkspaceService(new FixedUser(id),db);var sales=new SalesService(new FixedUser(id),db);
            Assert.DoesNotContain("quotation.view",(await ws.RolesAsync()).Single(r=>r.Name=="系统管理员").Grants.Select(g=>g.Permission)); // 系统管理员角色本身仍不含任何业务权限。
            Assert.True((await ws.MeAsync()).Has("quotation.view")); // 业务权限来自初始账号兼任的业务数据管理员。
            var category=new Category{Name="业务测试"};await ws.SaveCategoryAsync(category);var customer=new Customer{Code="C01",Name="客户快照",Addresses=[new(){Label="默认",Line="上海路 1 号",Recipient="王工",Phone="123",DefaultShipping=true}]};await ws.SaveCustomerAsync(customer);
            var product=new Product{Code="P01",Name="测试型号",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){Minimum=1,UnitPrice=100},new(){Minimum=5,UnitPrice=90}]);
            Assert.Equal(90,(await sales.SuggestAsync(product.Id,5)).UnitPrice);
            QuoteDraft Draft()=>new(){CustomerId=customer.Id,Lines=[new(){ProductId=product.Id,Quantity=2,UnitPrice=100,TaxRate=13},new(){ProductId=product.Id,Quantity=1,UnitPrice=100,TaxRate=6}],NegotiatedGross=300,DiscountReason="整体优惠",Terms="金额敏感条款"};
            var input=Draft();var key=Guid.NewGuid();var saved=await Task.WhenAll(sales.SaveQuoteAsync(input,key),sales.SaveQuoteAsync(input,key));Assert.Equal(saved[0],saved[1]);
            Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal(1,await sql.ExecuteScalarAsync<long>("SELECT last_value FROM number_counters WHERE kind='QT'"));
            input.Terms="changed";await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveQuoteAsync(input,key));input.Terms="金额敏感条款";
            var q=await sales.QuoteAsync(input.Id);Assert.Equal(300,q.Gross);Assert.True(q.NeedsReview);Assert.StartsWith($"QT-{BusinessDate.Today.Year}-",q.Number);
            await Assert.ThrowsAsync<RuleViolation>(()=>sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue"));
            await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid(),"批准整体优惠"),"review");q=await sales.QuoteAsync(q.Id);await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");q=await sales.QuoteAsync(q.Id);
            input.Version=q.Version;await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveQuoteAsync(input,Guid.NewGuid()));
            await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid(),"客户邮件确认 300 元"),"accept");q=await sales.QuoteAsync(q.Id);
            var p=await ws.ProductAsync(product.Id);await ws.SetDefaultSkuPricesAsync(product.Id,p.Version,[new(){UnitPrice=1000}]);p=await ws.ProductAsync(product.Id);p.Name="后来更名";await ws.SaveProductAsync(p);
            var convert=new ConvertQuote(q.Id,q.Version,Guid.NewGuid(),BusinessDate.Today,BusinessDate.Today.AddDays(7));var orders=await Task.WhenAll(sales.ConvertAsync(convert),sales.ConvertAsync(convert));Assert.Equal(orders[0],orders[1]);
            var order=await sales.OrderAsync(orders[0]);Assert.Equal(300,order.Gross);Assert.Equal("测试型号",order.Lines[0].ProductName);Assert.Equal(100,order.Lines[0].UnitPrice);Assert.All(order.Lines,l=>Assert.NotNull(l.SourceLineId));
            await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(new(){Id=order.Id,Version=order.Version,CustomerId=order.CustomerId,Date=order.Date},Guid.NewGuid()));
            q=await sales.QuoteAsync(q.Id);await Assert.ThrowsAsync<RuleViolation>(()=>sales.ConvertAsync(convert with{Version=q.Version,Key=Guid.NewGuid()}));
            var prior=q.Revision;await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"revise");q=await sales.QuoteAsync(q.Id);Assert.Equal(prior+1,q.Revision);Assert.Equal("draft",q.Status);Assert.Equal("accepted",(await sales.QuoteAsync(q.Id,prior)).Status);Assert.Equal(300,(await sales.OrderAsync(order.Id)).Gross);
            Assert.Equal(2,(await sales.RevisionsAsync(q.Id)).Count);
            var restrictedRole=new RoleInfo{Name="交付资料维护",Grants=[new("order.view",DataScope.All),new("order.write",DataScope.All),new("quotation.view",DataScope.All),new("order.amount.read",DataScope.Owner)]};await ws.SaveRoleAsync(restrictedRole);
            var reader=new UserEdit{Login="delivery",Name="交付",Password="long-test-password",Roles=[restrictedRole.Id]};await ws.SaveUserAsync(reader);var restricted=new SalesService(new FixedUser(reader.Id),db);
            var hidden=await restricted.OrderAsync(order.Id);Assert.Null(hidden.Gross);Assert.Null(hidden.Terms);Assert.Null(hidden.DiscountReason);Assert.All(hidden.Lines,l=>{Assert.Null(l.UnitPrice);Assert.Null(l.Gross);Assert.Null(l.DiscountPercent);Assert.Null(l.PriceRevision);});
            Assert.Null((await restricted.PageAsync(new(),true)).Items.Single().Gross);var hiddenQuote=await restricted.QuoteAsync(q.Id);Assert.Null(hiddenQuote.AcceptanceNote);Assert.Null(hiddenQuote.Gross);
            await Assert.ThrowsAsync<RuleViolation>(()=>restricted.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid())));
            var dates=hidden.Lines.ToDictionary(l=>l.Id,l=>BusinessDate.Today.AddDays(10));await restricted.SaveDeliveryAsync(new(order.Id,hidden.Version,Guid.NewGuid(),"李工","456","上海路 2 号","PO01","工作日送达",dates));order=await sales.OrderAsync(order.Id);Assert.Equal(300,order.Gross);Assert.Equal("李工",order.Recipient);
            await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);Assert.Equal("confirmed",order.Status);await Assert.ThrowsAsync<RuleViolation>(()=>restricted.SaveDeliveryAsync(new(order.Id,order.Version,Guid.NewGuid(),"A","","B","","",dates)));
            // Owner-only quotation view does not inherit a customer's owner or collaborators.
            restrictedRole=(await ws.RolesAsync()).Single(r=>r.Id==restrictedRole.Id);restrictedRole.Grants=[new("quotation.view",DataScope.Owner)];await ws.SaveRoleAsync(restrictedRole);
            Assert.Empty((await restricted.PageAsync(new())).Items);await Assert.ThrowsAsync<RuleViolation>(()=>restricted.QuoteAsync(q.Id));
            await sql.ExecuteAsync("UPDATE number_counters SET last_value=999999 WHERE kind='QT'");var million=Draft();million.Lines.ForEach(l=>l.UnitPrice=1000);await sales.SaveQuoteAsync(million,Guid.NewGuid());Assert.EndsWith("1000000",(await sales.QuoteAsync(million.Id)).Number);
            var expired=Draft();expired.Date=BusinessDate.Today.AddDays(-2);expired.ValidUntil=BusinessDate.Today.AddDays(-1);expired.NegotiatedGross=null;expired.Lines.ForEach(l=>l.UnitPrice=1000);await sales.SaveQuoteAsync(expired,Guid.NewGuid());var e=await sales.QuoteAsync(expired.Id);await Assert.ThrowsAsync<RuleViolation>(()=>sales.ActAsync(new(e.Id,e.Version,Guid.NewGuid()),"issue"));
            Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
        }
        finally{NpgsqlConnection.ClearAllPools();if(!TestDatabaseRetention.Enabled)await admin.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
    }
}
