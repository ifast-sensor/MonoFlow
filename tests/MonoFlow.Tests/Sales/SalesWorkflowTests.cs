using System.Text.Json;
using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SalesWorkflowTests
{
    [PostgreSqlFact] public Task Combined_acceptance_is_atomic_idempotent_and_keeps_the_accepted_snapshot()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var q=await IssuedQuote(f);
        var cmd=new AcceptAndConvertQuote(q.Id,q.Version,Guid.NewGuid(),"客户邮件确认",BusinessDate.Today,null);
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.AcceptAndConvertAsync(cmd with{AcceptanceNote=""}));
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.AcceptAndConvertAsync(cmd with{DeliveryDate=BusinessDate.Today.AddDays(-1)}));
        // Conversion can fail after acceptance has been recorded. Both operations must roll back.
        await f.Sql.ExecuteAsync("INSERT INTO number_rules(company_id,kind,year,prefix,open) VALUES(@company,'SO',@year,'SO',false)",new{company=q.CompanyId,year=BusinessDate.Today.Year});
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.AcceptAndConvertAsync(cmd));
        var unchanged=await f.Sales.QuoteAsync(q.Id);Assert.Equal("issued",unchanged.Status);Assert.Equal(q.Version,unchanged.Version);Assert.Null(unchanged.AcceptanceNote);
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='quotation.accept'"));
        await f.Sql.ExecuteAsync("UPDATE number_rules SET open=true WHERE kind='SO'");
        var orders=await Task.WhenAll(f.Sales.AcceptAndConvertAsync(cmd),f.Sales.AcceptAndConvertAsync(cmd));Assert.Equal(orders[0],orders[1]);
        Assert.Equal(SalesTitles.Create(q.CustomerName,q.Lines),(await f.Sales.OrderAsync(orders[0])).Title);
        var order=await f.Sales.OrderAsync(orders[0]);var accepted=await f.Sales.QuoteAsync(q.Id);
        Assert.Equal("accepted",accepted.Status);Assert.Equal(cmd.AcceptanceNote,accepted.AcceptanceNote);Assert.Equal(q.Version+2,accepted.Version);Assert.Equal(order.Id,accepted.OrderId);
        Assert.Equal("draft",order.Status);Assert.Equal(q.VersionId,order.SourceVersionId);Assert.Equal(q.Gross,order.Gross);Assert.All(order.Lines,l=>{Assert.NotNull(l.SourceLineId);Assert.Null(l.DeliveryDate);});
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.AcceptAndConvertAsync(cmd with{Key=Guid.NewGuid(),Version=accepted.Version}));
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.AcceptAndConvertAsync(cmd with{AcceptanceNote="改变重复请求"}));
        Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='quotation.accept'"));
        Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='quotation.convert'"));
        await f.Sales.ActAsync(new(accepted.Id,accepted.Version,Guid.NewGuid()),"revise");var revised=await f.Sales.QuoteAsync(q.Id);Assert.Equal("draft",revised.Status);Assert.Equal(q.Gross,(await f.Sales.OrderAsync(order.Id)).Gross);
        var original=await f.Sales.QuoteAsync(q.Id,q.Revision);Assert.Equal("accepted",original.Status);Assert.Equal(q.Gross,original.Gross);
    });

    [PostgreSqlFact] public Task Draft_order_adjustments_keep_quote_provenance_and_confirmed_delivery_can_be_completed_later()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var q=await IssuedQuote(f);var id=await f.Sales.AcceptAndConvertAsync(new(q.Id,q.Version,Guid.NewGuid(),"客户按采购单确认",BusinessDate.Today,null));var order=await f.Sales.OrderAsync(id);
        var oldLine=order.Lines[0];var removedLine=order.Lines[1];
        var draft=new OrderDraft{Id=id,Version=order.Version,CustomerId=order.CustomerId,Date=order.Date,Terms="实际采购条款",DiscountReason="客户调整采购数量及单价",Lines=[new(){Id=oldLine.Id,ProductId=f.Product.Id,Quantity=3,UnitPrice=95,TaxRate=13},new(){ProductId=f.Product.Id,Quantity=1,UnitPrice=100,TaxRate=6}]};
        await f.Sales.SaveOrderDraftAsync(draft,Guid.NewGuid());order=await f.Sales.OrderAsync(id);
        Assert.Equal(q.Id,order.SourceQuotationId);Assert.Equal(q.VersionId,order.SourceVersionId);Assert.Equal(oldLine.SourceLineId,order.Lines[0].SourceLineId);Assert.Null(order.Lines[1].SourceLineId);Assert.DoesNotContain(order.Lines,l=>l.Id==removedLine.Id);Assert.Equal(428.05m,order.Gross);
        Assert.Equal(q.Gross,(await f.Sales.QuoteAsync(q.Id)).Gross);Assert.Equal(q.Lines.Select(l=>l.Quantity),(await f.Sales.QuoteAsync(q.Id)).Lines.Select(l=>l.Quantity));
        Assert.True(order.NeedsReview);await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.ConfirmAsync(new(id,order.Version,Guid.NewGuid())));
        await f.Sales.ReviewOrderAsync(new(id,order.Version,Guid.NewGuid(),"确认调整后价格"));order=await f.Sales.OrderAsync(id);
        Assert.Empty(order.ShippingAddress);Assert.All(order.Lines,l=>Assert.Null(l.DeliveryDate));await f.Sales.ConfirmAsync(new(id,order.Version,Guid.NewGuid()));order=await f.Sales.OrderAsync(id);
        var frozen=Assert.IsType<OrderConfirmationSnapshot>(await f.Sales.ConfirmationSnapshotAsync(id));Assert.Equal("confirmation",frozen.CaptureKind);Assert.Equal(order.Version,frozen.OrderVersion);Assert.Equal(428.05m,frozen.Document.Gross);Assert.Empty(frozen.Document.ShippingAddress);Assert.Equal("实际采购条款",frozen.Document.Terms);
        draft.Version=order.Version;await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveOrderDraftAsync(draft,Guid.NewGuid()));
        var contracts=new ContractService(new FixedUser(f.User),f.Db);var contractDraft=new ContractDraft{OrderId=id,Title="成交后先办合同",Terms="随后确定安装地址",Payments=[new(){Label="合同款",Amount=order.Gross!.Value}]};await contracts.SaveAsync(contractDraft,Guid.NewGuid());var contract=await contracts.GetAsync(contractDraft.Id);
        var ship=new ShipmentService(new FixedUser(f.User),f.Db);var shipmentDraft=new ShipmentDraft{OrderId=id,Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=1}]};await Assert.ThrowsAsync<RuleViolation>(()=>ship.SaveAsync(shipmentDraft,Guid.NewGuid()));
        var plan=new OrderDeliveryPlan(id,order.Version,Guid.NewGuid(),"李工","123","安装现场 A","PO-01","工作日送达",order.Lines.ToDictionary(l=>l.Id,l=>(DateOnly?)null));
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveDeliveryPlanAsync(plan));plan=plan with{ChangeReason="客户确认安装地点"};await f.Sales.SaveDeliveryPlanAsync(plan);await f.Sales.SaveDeliveryPlanAsync(plan);order=await f.Sales.OrderAsync(id);
        Assert.Equal(428.05m,order.Gross);Assert.Equal("confirmed",order.Status);Assert.Equal(contract.Lines.Select(l=>l.DeliveryDate),(await contracts.GetAsync(contract.Id)).Lines.Select(l=>l.DeliveryDate));
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveDeliveryPlanAsync(plan with{Key=Guid.NewGuid()}));
        var dated=plan with{Version=order.Version,Key=Guid.NewGuid(),Dates=order.Lines.ToDictionary(l=>l.Id,l=>(DateOnly?)BusinessDate.Today.AddDays(7)),ChangeReason="补充约定交期"};await f.Sales.SaveDeliveryPlanAsync(dated);order=await f.Sales.OrderAsync(id);
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveDeliveryPlanAsync(dated with{Version=order.Version,Key=Guid.NewGuid(),Dates=new()}));
        shipmentDraft.Recipient=order.Recipient;shipmentDraft.Phone=order.Phone;shipmentDraft.Address=order.ShippingAddress;await ship.SaveAsync(shipmentDraft,Guid.NewGuid());var shipment=await ship.GetAsync(shipmentDraft.Id);
        await f.Sales.SaveDeliveryPlanAsync(dated with{Version=order.Version,Key=Guid.NewGuid(),ShippingAddress="安装现场 B",ChangeReason="后续批次改址"});Assert.Equal("安装现场 A",(await ship.GetAsync(shipment.Id)).Address);
        var audit=await f.Sql.QuerySingleAsync<AuditEvidence>("SELECT details,safe_details FROM audit_log WHERE resource_id=@id AND action='order.delivery' ORDER BY id DESC LIMIT 1",new{id});using var evidence=JsonDocument.Parse(audit.Details);Assert.Equal("后续批次改址",evidence.RootElement.GetProperty("ChangeReason").GetString());Assert.Equal("安装现场 A",evidence.RootElement.GetProperty("before").GetProperty("ShippingAddress").GetString());Assert.DoesNotContain("安装现场",audit.SafeDetails);Assert.DoesNotContain("后续批次改址",audit.SafeDetails);
        await ship.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");Assert.Equal(1,(await ship.ProgressAsync(id)).Lines[0].ShippedQuantity);
        var stillFrozen=Assert.IsType<OrderConfirmationSnapshot>(await f.Sales.ConfirmationSnapshotAsync(id));Assert.Equal(frozen.SnapshotJson,stillFrozen.SnapshotJson);Assert.All(stillFrozen.Document.Lines,l=>Assert.Null(l.DeliveryDate));Assert.Empty(stillFrozen.Document.ShippingAddress);
    });

    [PostgreSqlFact] public Task Combined_action_and_confirmed_delivery_enforce_permissions_expiry_and_closed_state()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var q=await IssuedQuote(f);
        var role=new RoleInfo{Name="只能接受报价",Grants=[new("quotation.view",DataScope.All),new("quotation.amount.read",DataScope.All),new("quotation.accept",DataScope.All),new("quotation.convert",DataScope.All),new("order.view",DataScope.All),new("order.amount.read",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);
        var user=new UserEdit{Login="limited",Name="受限",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);var limited=new SalesService(new FixedUser(user.Id),f.Db);
        var cmd=new AcceptAndConvertQuote(q.Id,q.Version,Guid.NewGuid(),"客户确认",BusinessDate.Today,null);await Assert.ThrowsAsync<RuleViolation>(()=>limited.AcceptAndConvertAsync(cmd));Assert.Equal("issued",(await f.Sales.QuoteAsync(q.Id)).Status);
        role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.Add(new("order.write",DataScope.All));role.Grants.RemoveAll(g=>g.Permission=="quotation.accept");await f.Workspace.SaveRoleAsync(role);await Assert.ThrowsAsync<RuleViolation>(()=>limited.AcceptAndConvertAsync(cmd));
        await f.Sql.ExecuteAsync("UPDATE quotation_versions SET quote_date=@expired,valid_until=@expired WHERE id=@id",new{expired=BusinessDate.Today.AddDays(-1),id=q.VersionId});await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.AcceptAndConvertAsync(cmd));Assert.Equal("issued",(await f.Sales.QuoteAsync(q.Id)).Status);
        var draft=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=100}]};await f.Sales.SaveOrderDraftAsync(draft,Guid.NewGuid());var o=await f.Sales.OrderAsync(draft.Id);await f.Sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));o=await f.Sales.OrderAsync(o.Id);
        var delivery=new OrderDeliveryPlan(o.Id,o.Version,Guid.NewGuid(),"A","","B","","",o.Lines.ToDictionary(l=>l.Id,l=>(DateOnly?)null),"补充收货资料");
        role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.RemoveAll(g=>g.Permission=="order.write"||g.Permission=="order.amount.read");await f.Workspace.SaveRoleAsync(role);await Assert.ThrowsAsync<RuleViolation>(()=>limited.SaveDeliveryPlanAsync(delivery));await Assert.ThrowsAsync<RuleViolation>(()=>limited.ConfirmationSnapshotAsync(o.Id));Assert.Empty((await f.Sales.OrderAsync(o.Id)).ShippingAddress);
        await f.Sales.EndOrderAsync(new(o.Id,o.Version,Guid.NewGuid(),"客户取消"),"cancel");o=await f.Sales.OrderAsync(o.Id);await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveDeliveryPlanAsync(delivery with{Version=o.Version}));
    });

    [PostgreSqlFact] public Task Frozen_order_and_downstream_documents_ignore_master_changes_and_existing_archives_are_labelled()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var q=await IssuedQuote(f);var id=await f.Sales.AcceptAndConvertAsync(new(q.Id,q.Version,Guid.NewGuid(),"客户确认",BusinessDate.Today,BusinessDate.Today.AddDays(7)));var o=await f.Sales.OrderAsync(id);
        await f.Sales.ConfirmAsync(new(id,o.Version,Guid.NewGuid()));o=await f.Sales.OrderAsync(id);var frozen=Assert.IsType<OrderConfirmationSnapshot>(await f.Sales.ConfirmationSnapshotAsync(id));
        var contracts=new ContractService(new FixedUser(f.User),f.Db);var input=new ContractDraft{OrderId=id,Title="设备合同",Terms="历史条款",Payments=[new(){Label="合同款",Amount=o.Gross!.Value}]};await contracts.SaveAsync(input,Guid.NewGuid());var contract=await contracts.GetAsync(input.Id);await contracts.ActAsync(new(contract.Id,contract.Version,Guid.NewGuid()),"approve");
        var ships=new ShipmentService(new FixedUser(f.User),f.Db);var shipDraft=new ShipmentDraft{OrderId=id,Recipient="原收货人",Address="原安装地址",AddressReason="客户指定本批地址",Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=1}]};await ships.SaveAsync(shipDraft,Guid.NewGuid());var shipment=await ships.GetAsync(shipDraft.Id);await ships.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");
        var customer=await f.Workspace.CustomerAsync(f.Customer.Id);customer.Name="客户新名称";await f.Workspace.SaveCustomerAsync(customer);var product=await f.Workspace.ProductAsync(f.Product.Id);product.Name="设备新名称";await f.Workspace.SaveProductAsync(product);product=await f.Workspace.ProductAsync(product.Id);await f.Workspace.SetDefaultSkuPricesAsync(product.Id,product.Version,[new(){UnitPrice=999}]);
        Assert.Equal(q.CustomerName,(await f.Sales.QuoteAsync(q.Id)).CustomerName);Assert.Equal(q.Lines[0].ProductName,(await f.Sales.OrderAsync(id)).Lines[0].ProductName);Assert.Equal(frozen.SnapshotJson,(await f.Sales.ConfirmationSnapshotAsync(id))!.SnapshotJson);
        Assert.Equal(o.CustomerName,(await contracts.GetAsync(contract.Id)).CustomerName);Assert.Equal(q.Lines[0].ProductName,(await contracts.GetAsync(contract.Id)).Lines[0].ProductName);Assert.Equal("原安装地址",(await ships.GetAsync(shipment.Id)).Address);
        // Even administrative edits of a source header cannot change downstream document headers.
        await f.Sql.ExecuteAsync("UPDATE orders SET customer_name='changed source header',number='changed-source-number' WHERE id=@id",new{id});
        Assert.Equal(o.CustomerName,(await contracts.GetAsync(contract.Id)).CustomerName);Assert.Equal(o.Number,(await contracts.GetAsync(contract.Id)).OrderNumber);Assert.Equal(o.CustomerName,(await ships.GetAsync(shipment.Id)).CustomerName);Assert.Equal(o.Number,(await ships.GetAsync(shipment.Id)).OrderNumber);
        Assert.Equal(q.Lines[0].ProductName,(await ships.GetAsync(shipment.Id)).Lines[0].ProductName);Assert.Equal(100m,frozen.Document.Lines[0].UnitPrice);
        await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("UPDATE order_confirmation_snapshots SET snapshot='{}' WHERE order_id=@id",new{id}));await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM order_confirmation_snapshots WHERE order_id=@id",new{id}));
        var legacy=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=999}]};await f.Sales.SaveOrderDraftAsync(legacy,Guid.NewGuid());await f.Sql.ExecuteAsync("UPDATE orders SET status='confirmed',confirmed_at=now() WHERE id=@id",new{id=legacy.Id});
        var archive=Assert.IsType<OrderConfirmationSnapshot>(await f.Sales.ConfirmationSnapshotAsync(legacy.Id));Assert.Equal("existing",archive.CaptureKind);Assert.Equal(999m,archive.Document.Gross);Assert.Equal(archive.SnapshotJson,(await f.Sales.ConfirmationSnapshotAsync(legacy.Id))!.SnapshotJson);
    });

    private static async Task<Fixture> Setup(string cs)
    {
        var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var ws=new WorkspaceService(new FixedUser(user),db);
        var role=new RoleInfo{Name="流程测试",Grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(role);var u=Assert.Single(await ws.UsersAsync());await ws.SaveUserAsync(new(){Id=u.Id,Version=u.Version,Login=u.Login,Name=u.Name,Roles=u.Roles.Append(role.Id).ToArray()});
        var category=new Category{Name="设备"};await ws.SaveCategoryAsync(category);var customer=new Customer{Code="C",Name="尚未确定安装地址的客户"};await ws.SaveCustomerAsync(customer);var product=new Product{Code="P",Name="设备",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){Minimum=1,UnitPrice=100}]);return new(db,sql,user,ws,new(new FixedUser(user),db),customer,product);
    }
    private static async Task<SalesDocument> IssuedQuote(Fixture f)
    {
        var draft=new QuoteDraft{CustomerId=f.Customer.Id,Terms="报价条款",Lines=[new(){ProductId=f.Product.Id,Quantity=2,UnitPrice=100,TaxRate=13},new(){ProductId=f.Product.Id,Quantity=1,UnitPrice=100,TaxRate=6}]};await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var q=await f.Sales.QuoteAsync(draft.Id);await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");return await f.Sales.QuoteAsync(q.Id);
    }
    private sealed record Fixture(Database Db,NpgsqlConnection Sql,Guid User,WorkspaceService Workspace,SalesService Sales,Customer Customer,Product Product):IAsyncDisposable
    {public async ValueTask DisposeAsync(){await Sql.DisposeAsync();await Db.DisposeAsync();}}
    private sealed class AuditEvidence{public string Details{get;set;}="";public string SafeDetails{get;set;}="";}
}
