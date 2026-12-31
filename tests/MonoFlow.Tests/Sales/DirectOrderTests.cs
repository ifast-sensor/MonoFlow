using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class DirectOrderTests
{
    [Fact]public void Shared_draft_keeps_existing_quotation_command_hash_compatible()
    {
        // Published quotation command hashes used this wire property order before common draft extraction.
        var draft=new QuoteDraft{Id=Guid.Empty,CustomerId=Guid.Empty,Date=new(2026,9,28),ValidUntil=new(2026,10,28)};
        const string original="""{"Id":"00000000-0000-0000-0000-000000000000","Version":0,"CustomerId":"00000000-0000-0000-0000-000000000000","Date":"2026-09-28","ValidUntil":"2026-10-28","Terms":"","NegotiatedGross":null,"DiscountReason":"","Lines":[],"Title":""}""";
        Assert.Equal(original,System.Text.Json.JsonSerializer.Serialize(draft));
    }

    [PostgreSqlFact]public async Task Direct_orders_review_freeze_and_fulfill_without_quotation_or_price_leakage()
    {
        var name="monoflow_test_"+Guid.NewGuid().ToString("N");await using var admin=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));await admin.OpenAsync();await admin.ExecuteAsync($"CREATE DATABASE {name}");
        var cs=new NpgsqlConnectionStringBuilder(admin.ConnectionString){Database=name,Pooling=false}.ConnectionString;
        try
        {
            await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
            var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var ws=new WorkspaceService(new FixedUser(id),db);var sales=new SalesService(new FixedUser(id),db);
            await DocumentPrintTests.Strip(ws,"order.price.override");await DocumentPrintTests.Strip(ws,"order.discount.approve"); // 复核与改价必须由后文显式授权，不能来自预置角色。
            var role=new RoleInfo{Name="直接订单基础权限",Grants=PermissionCatalog.All.Where(p=>p.Code.StartsWith("order.")&&p.Code!="order.price.override"&&p.Code!="order.discount.approve"||p.Code.StartsWith("contract.")||p.Code.StartsWith("shipment.")).Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(role);
            var u=(await ws.UsersAsync()).Single();await ws.SaveUserAsync(new(){Id=id,Login=u.Login,Name=u.Name,Version=u.Version,Roles=u.Roles.Append(role.Id).ToArray()});
            var category=new Category{Name="仪器"};await ws.SaveCategoryAsync(category);var customer=new Customer{Code="C01",Name="直接订单客户",Addresses=[new(){Label="工厂",Line="上海路 1 号",Recipient="王工",DefaultShipping=true}]};await ws.SaveCustomerAsync(customer);
            var product=new Product{Code="P01",Name="原型号名称",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){Minimum=1,UnitPrice=100},new(){Minimum=5,UnitPrice=90}]);
            OrderDraft Draft()=>new(){CustomerId=customer.Id,Terms="商业条款",Lines=[new(){ProductId=product.Id,Quantity=5,UnitPrice=90,TaxRate=13,DeliveryDate=BusinessDate.Today.AddDays(7)},new(){ProductId=product.Id,Quantity=1,UnitPrice=100,TaxRate=6,DeliveryDate=BusinessDate.Today.AddDays(7)}]};
            var input=Draft();input.NegotiatedGross=600;input.DiscountReason="整单优惠";await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(input,Guid.NewGuid()));
            input.NegotiatedGross=null;var key=Guid.NewGuid();var results=await Task.WhenAll(sales.SaveDirectOrderAsync(input,key),sales.SaveDirectOrderAsync(input,key));Assert.Equal(results[0],results[1]);
            var o=await sales.OrderAsync(input.Id);Assert.Null(o.SourceQuotationId);Assert.Null(o.SourceVersionId);Assert.All(o.Lines,l=>Assert.Null(l.SourceLineId));Assert.Equal(614.50m,o.Gross);Assert.False(o.NeedsReview);Assert.Equal(input.Date,o.NumberingDate);
            Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT last_value FROM number_counters WHERE kind='SO'"));
            input.Terms="摘要变化";await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(input,key));input.Terms="商业条款";
            input.Version=o.Version;input.Date=input.Date.AddDays(-1);await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(input,Guid.NewGuid()));input.Date=o.Date;
            role=(await ws.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.Add(new("order.price.override",DataScope.All));await ws.SaveRoleAsync(role);
            input.NegotiatedGross=600;await sales.SaveDirectOrderAsync(input,Guid.NewGuid());o=await sales.OrderAsync(o.Id);Assert.True(o.NeedsReview);Assert.Equal(600,o.Gross);Assert.Equal(input.Lines.Select(l=>l.Id),o.Lines.Select(l=>l.Id));
            await Assert.ThrowsAsync<RuleViolation>(()=>sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid())));await Assert.ThrowsAsync<RuleViolation>(()=>sales.ReviewOrderAsync(new(o.Id,o.Version,Guid.NewGuid(),"无复核授权")));
            role=(await ws.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.Add(new("order.discount.approve",DataScope.All));await ws.SaveRoleAsync(role);
            await Assert.ThrowsAsync<RuleViolation>(()=>sales.ReviewOrderAsync(new(o.Id,o.Version,Guid.NewGuid())));
            var review=new SalesAction(o.Id,o.Version,Guid.NewGuid(),"同意整单优惠");await sales.ReviewOrderAsync(review);await sales.ReviewOrderAsync(review);o=await sales.OrderAsync(o.Id);Assert.Equal(id,o.ReviewedBy);
            input.Version=o.Version-1;await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(input,Guid.NewGuid()));
            // Changes to today's product and tier price must not silently reprice unchanged draft lines.
            var p=await ws.ProductAsync(product.Id);await ws.SetDefaultSkuPricesAsync(p.Id,p.Version,[new(){UnitPrice=1000}]);p=await ws.ProductAsync(p.Id);p.Name="新型号名称";await ws.SaveProductAsync(p);
            input.Version=o.Version;await sales.SaveDirectOrderAsync(input,Guid.NewGuid());o=await sales.OrderAsync(o.Id);Assert.Null(o.ReviewedBy);Assert.Equal(600,o.Gross);Assert.Equal("原型号名称",o.Lines[0].ProductName);Assert.Equal(90,o.Lines[0].UnitPrice);
            var limitedRole=new RoleInfo{Name="订单非价格维护",Grants=[new("order.view",DataScope.All),new("order.write",DataScope.All),new("order.discount.approve",DataScope.All),new("order.confirm",DataScope.All)]};await ws.SaveRoleAsync(limitedRole);var reader=new UserEdit{Login="delivery",Name="交付",Password="long-test-password",Roles=[limitedRole.Id]};await ws.SaveUserAsync(reader);var restricted=new SalesService(new FixedUser(reader.Id),db);
            var hidden=await restricted.OrderAsync(o.Id);Assert.Null(hidden.Gross);Assert.Null(hidden.ReviewNote);Assert.Null(hidden.ReviewedBy);Assert.False(hidden.NeedsReview);Assert.All(hidden.Lines,l=>Assert.Null(l.UnitPrice));Assert.Null((await restricted.PageAsync(new(),true)).Items.Single().Gross);
            input.Version=o.Version;await Assert.ThrowsAsync<RuleViolation>(()=>restricted.SaveDirectOrderAsync(input,Guid.NewGuid()));await Assert.ThrowsAsync<RuleViolation>(()=>restricted.ReviewOrderAsync(new(o.Id,o.Version,Guid.NewGuid(),"没有金额读取")));await Assert.ThrowsAsync<RuleViolation>(()=>restricted.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid())));
            await sales.ReviewOrderAsync(new(o.Id,o.Version,Guid.NewGuid(),"再次复核"));o=await sales.OrderAsync(o.Id);var reviewed=o.ReviewedBy;
            await restricted.SaveDeliveryAsync(new(o.Id,o.Version,Guid.NewGuid(),"李工","123","上海路 2 号","PO-1","工作日送达",o.Lines.ToDictionary(l=>l.Id,l=>BusinessDate.Today.AddDays(9))));o=await sales.OrderAsync(o.Id);Assert.Equal(reviewed,o.ReviewedBy);Assert.Equal(600,o.Gross);
            customer=await ws.CustomerAsync(customer.Id);customer.Active=false;await ws.SaveCustomerAsync(customer);await Assert.ThrowsAsync<RuleViolation>(()=>sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid())));customer=await ws.CustomerAsync(customer.Id);customer.Active=true;await ws.SaveCustomerAsync(customer);
            p=await ws.ProductAsync(p.Id);p.FulfillmentBlocked=true;await ws.SaveProductAsync(p);await Assert.ThrowsAsync<RuleViolation>(()=>sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid())));p=await ws.ProductAsync(p.Id);p.FulfillmentBlocked=false;await ws.SaveProductAsync(p);
            var confirm=new SalesAction(o.Id,o.Version,Guid.NewGuid());await sales.ConfirmAsync(confirm);await sales.ConfirmAsync(confirm);o=await sales.OrderAsync(o.Id);Assert.Equal("confirmed",o.Status);input.Version=o.Version;await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(input,Guid.NewGuid()));
            var contracts=new ContractService(new FixedUser(id),db);var contract=new ContractDraft{OrderId=o.Id,Title="直接订单合同",Terms="按订单成交",Payments=[new(){Label="全款",Amount=600}]};await contracts.SaveAsync(contract,Guid.NewGuid());Assert.Equal(600,(await contracts.GetAsync(contract.Id)).Amount);
            var ship=new ShipmentService(new FixedUser(id),db);var shipment=new ShipmentDraft{OrderId=o.Id,Recipient=o.Recipient,Address=o.ShippingAddress,Phone=o.Phone,Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=2}]};await ship.SaveAsync(shipment,Guid.NewGuid());var sh=await ship.GetAsync(shipment.Id);await ship.ActAsync(new(sh.Id,sh.Version,Guid.NewGuid(),BusinessDate.Today),"post");var progress=await ship.ProgressAsync(o.Id);Assert.Equal(2,progress.Lines[0].ShippedQuantity);Assert.Equal(3,progress.Lines[0].RemainingQuantity);Assert.Equal(0,progress.Lines[1].ShippedQuantity);
            var duplicate=Draft();duplicate.Lines[1].Id=duplicate.Lines[0].Id;await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(duplicate,Guid.NewGuid()));var future=Draft();future.Date=BusinessDate.Today.AddDays(1);await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveDirectOrderAsync(future,Guid.NewGuid()));
            var grants=await sql.ExecuteScalarAsync<string>("SELECT md5(string_agg(row_to_json(g)::text,',' ORDER BY role_id,permission)) FROM role_grants g");await db.MigrateAsync();Assert.Equal(grants,await sql.ExecuteScalarAsync<string>("SELECT md5(string_agg(row_to_json(g)::text,',' ORDER BY role_id,permission)) FROM role_grants g"));
        }
        finally{NpgsqlConnection.ClearAllPools();if(!TestDatabaseRetention.Enabled)await admin.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
    }
}
