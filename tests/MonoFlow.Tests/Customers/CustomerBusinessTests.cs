using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Customer_summaries_use_active_contacts_and_only_latest_communication() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var customer = await f.Workspace.CustomerAsync(f.Customer);
        var primary = new Contact { Name = "主联系人", Phone = "0013800000000", Primary = true };
        customer.Contacts = [primary, new() { Name = "备用联系人", Phone = "021-12345678" }, new() { Name = "停用联系人", Active = false }];
        await f.Workspace.SaveCustomerAsync(customer);
        var activities = new CustomerActivityService(new FixedUser(f.User), f.Db);
        await activities.SaveAsync(new() { CustomerId = f.Customer, OccurredOn = BusinessDate.Today.AddDays(-5), Title = "早期沟通", Body = "约定下次联系", FollowUpOn = BusinessDate.Today.AddDays(-1) }, Guid.NewGuid());
        var summary = Assert.Single(await f.Workspace.CustomerListSummariesAsync([f.Customer]));
        Assert.Equal(primary.Name, summary.ContactName); Assert.Equal(primary.Phone, summary.ContactPhone);
        Assert.Equal(BusinessDate.Today.AddDays(-1), summary.FollowUpOn);
        await activities.SaveAsync(new() { CustomerId = f.Customer, Title = "最近沟通", Body = "没有新的联系约定" }, Guid.NewGuid());
        summary = Assert.Single(await f.Workspace.CustomerListSummariesAsync([f.Customer, f.Customer]));
        Assert.Equal(BusinessDate.Today, summary.LastContactOn); Assert.Null(summary.FollowUpOn);
        customer = await f.Workspace.CustomerAsync(f.Customer);
        await f.Workspace.RemoveCustomerContactAsync(customer.Id, customer.Version, primary.Id);
        summary = Assert.Single(await f.Workspace.CustomerListSummariesAsync([f.Customer]));
        Assert.Equal("备用联系人", summary.ContactName); Assert.Equal("021-12345678", summary.ContactPhone);
        Assert.Empty(await f.Workspace.CustomerListSummariesAsync([]));
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.CustomerListSummariesAsync([Guid.Empty]));
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.CustomerListSummariesAsync(Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray()));
    });

    [PostgreSqlFact]
    public Task Customer_business_overview_scopes_counts_records_amounts_and_customer_filtered_pages() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var user = new FixedUser(f.User); var sales = new SalesService(user, f.Db);
        var other = new Customer { Name = "另一个客户" }; await f.Workspace.SaveCustomerAsync(other);
        var orders = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var draft = new OrderDraft { CustomerId = f.Customer, Title = "检测设备采购 " + i, Lines = [new() { ProductId = f.Product, Quantity = 1, UnitPrice = 100 }] };
            await sales.SaveDirectOrderAsync(draft, Guid.NewGuid()); await sales.ConfirmAsync(new(draft.Id, 1, Guid.NewGuid())); orders.Add(draft.Id);
        }
        var otherOrder = new OrderDraft { CustomerId = other.Id, Lines = [new() { ProductId = f.Product, Quantity = 1, UnitPrice = 100 }] };
        await sales.SaveDirectOrderAsync(otherOrder, Guid.NewGuid());
        await sales.SaveQuoteAsync(new() { CustomerId = f.Customer, Lines = [new() { ProductId = f.Product, Quantity = 1, UnitPrice = 100 }] }, Guid.NewGuid());
        await sales.SaveQuoteAsync(new() { CustomerId = other.Id, Lines = [new() { ProductId = f.Product, Quantity = 1, UnitPrice = 100 }] }, Guid.NewGuid());
        var contractOrder = await sales.OrderAsync(orders[0]);
        await new ContractService(user, f.Db).SaveAsync(new() { OrderId = orders[0], Title = "设备合同", Payments = [new() { Label = "合同款", Amount = contractOrder.Gross!.Value }] }, Guid.NewGuid());
        var sku = Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
        await new ShipmentService(user, f.Db).SaveAsync(new() { SourceKind = "direct", Purpose = "gift", CustomerId = f.Customer, Recipient = "张工", Address = "现场", Lines = [new() { ProductId = f.Product, SpecificationId = sku.Id, Quantity = 1 }] }, Guid.NewGuid());
        var loans = new LoanService(user, f.Db);
        var visibleLoan = await loans.CreateAsync(new() { Reason = "现场试用", CustomerId = f.Customer, LoanDate = BusinessDate.Today.AddDays(-2), DueDate = BusinessDate.Today.AddDays(-1), Lines = [new() { ProductId = f.Product, Quantity = 2 }] }, Guid.NewGuid());
        await loans.CreateAsync(new() { Reason = "现场试用", CustomerId = f.Customer, Lines = [new() { ProductId = f.Product, Quantity = 1 }] }, Guid.NewGuid());
        await loans.CreateAsync(new() { Reason = "现场试用", CustomerId = other.Id, Lines = [new() { ProductId = f.Product, Quantity = 1 }] }, Guid.NewGuid());
        var all = await f.Workspace.CustomerBusinessOverviewAsync(f.Customer);
        Assert.Equal(6, all.Sections.Single(s => s.Kind == "order").Total);
        Assert.Equal(5, all.Sections.Single(s => s.Kind == "order").Items.Count);
        Assert.Equal(6, all.Summary.OpenOrderCount); Assert.Equal(2, all.Summary.OpenLoanCount); Assert.Equal(1, all.Summary.OverdueLoanCount);
        Assert.Equal(1, all.Sections.Single(s => s.Kind == "quotation").Total);
        Assert.Equal(1, all.Sections.Single(s => s.Kind == "contract").Total);
        Assert.Equal(1, all.Sections.Single(s => s.Kind == "shipment").Total);
        Assert.Equal(2, all.Sections.Single(s => s.Kind == "loan").Total);
        var page = await sales.PageAsync(new() { CustomerId = f.Customer, PageSize = 2, Page = 2 }, true);
        Assert.Equal(6, page.Total); Assert.Equal(2, page.Items.Count); Assert.All(page.Items, d => Assert.Equal(f.Customer, d.CustomerId));
        Assert.Equal(otherOrder.Id, Assert.Single((await sales.PageAsync(new() { CustomerId = other.Id }, true)).Items).Id);
        Assert.Equal(1, (await sales.PageAsync(new() { CustomerId = f.Customer })).Total);

        var peer = await GroupUser(f, "business-reader", [new("customer.view", DataScope.All), new("order.view", DataScope.Owner), new("quotation.view", DataScope.All), new("contract.view", DataScope.All), new("shipment.view", DataScope.Owner), new("loan.view", DataScope.Owner)]);
        await f.Sql.ExecuteAsync("UPDATE orders SET owner_id=@reader WHERE id=@order; UPDATE loans SET handler_user_id=@reader WHERE id=@loan", new { reader = peer.Id, order = orders[0], loan = visibleLoan });
        var workspace = new WorkspaceService(new FixedUser(peer.Id), f.Db);
        var scoped = await workspace.CustomerBusinessOverviewAsync(f.Customer);
        Assert.Equal(1, scoped.Summary.OrderCount); Assert.Equal(1, scoped.Summary.OpenOrderCount);
        Assert.Equal(1, scoped.Summary.LoanCount); Assert.Equal(1, scoped.Summary.OverdueLoanCount);
        Assert.Equal(orders[0], Assert.Single(scoped.Sections.Single(s => s.Kind == "order").Items).Id);
        Assert.Equal(visibleLoan, Assert.Single(scoped.Sections.Single(s => s.Kind == "loan").Items).Id);
        Assert.Equal(0, scoped.Sections.Single(s => s.Kind == "shipment").Total);
        Assert.All(scoped.Sections.SelectMany(s => s.Items), row => Assert.Null(row.Amount));
        var actor = await workspace.MeAsync();
        var hidden = actor with { Grants = [new("customer.view", DataScope.Owner)] };
        Assert.Empty(await f.Db.RunAsync(db => db.CustomerListSummariesAsync(hidden, [f.Customer])));
        Assert.Empty(await f.Db.RunAsync(db => db.CustomerListSummariesAsync(actor with { CompanyId = Guid.NewGuid() }, [f.Customer])));
        var customerOnly = await GroupUser(f, "customer-only-business-reader", [new("customer.view", DataScope.All)]);
        var minimal = await new WorkspaceService(new FixedUser(customerOnly.Id), f.Db).CustomerBusinessOverviewAsync(f.Customer);
        Assert.Empty(minimal.Sections); Assert.Null(minimal.Summary.OrderCount); Assert.Null(minimal.Summary.LoanCount);
        var outsider = await GroupUser(f, "hidden-customer-business-reader", [new("customer.view", DataScope.Owner)]);
        await Assert.ThrowsAsync<RuleViolation>(() => new WorkspaceService(new FixedUser(outsider.Id), f.Db).CustomerBusinessOverviewAsync(f.Customer));
    });

    [PostgreSqlFact]
    public Task Loan_product_summary_uses_ordered_snapshots_and_keeps_all_names_for_details() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var original = await f.Workspace.ProductAsync(f.Product);
        var second = new Product { Code = "SUMMARY-2", Name = "温度探头", CategoryId = original.CategoryId };
        var third = new Product { Code = "SUMMARY-3", Name = "连接线", CategoryId = original.CategoryId };
        await f.Workspace.SaveProductAsync(second); await f.Workspace.SaveProductAsync(third);
        var service = new LoanService(new FixedUser(f.User), f.Db);
        var id = await service.CreateAsync(new() { Reason = "现场试用", CustomerId = f.Customer, Lines = [new() { ProductId = second.Id, Quantity = 1 }, new() { ProductId = f.Product, Quantity = 2 }, new() { ProductId = third.Id, Quantity = 3 }] }, Guid.NewGuid());
        original.Name = "后来更名的产品"; await f.Workspace.SaveProductAsync(original);
        var row = Assert.Single((await service.PageAsync(new() { CustomerId = f.Customer })).Items);
        Assert.Equal(id, row.Id); Assert.Equal(3, row.LineCount);
        Assert.Equal(new[] { "温度探头", "小易测试型号", "连接线" }, row.ProductNames);
        Assert.Equal("温度探头、小易测试型号 等3项", row.ProductSummary);
        Assert.Equal("温度探头、小易测试型号、连接线", row.ProductDetails);
        Assert.Empty((await service.PageAsync(new() { CustomerId = Guid.NewGuid() })).Items);
    });
}
