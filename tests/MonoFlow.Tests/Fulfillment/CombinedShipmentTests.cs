using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class CancelledDocumentDeletionTests
{
    private static async Task<SalesDocument> ConfirmOrder(Fixture f, Guid customer, int quantity)
    {
        var draft = new OrderDraft { CustomerId = customer, Lines = [new() { ProductId = f.Product, Quantity = quantity, UnitPrice = 100, DeliveryDate = BusinessDate.Today }] };
        await f.Sales.SaveDirectOrderAsync(draft, Guid.NewGuid());
        var order = await f.Sales.OrderAsync(draft.Id);
        await f.Sales.ConfirmAsync(new(order.Id, order.Version, Guid.NewGuid()));
        return await f.Sales.OrderAsync(draft.Id);
    }

    private static ShipmentDraft Combined(SalesDocument first, SalesDocument second) => new()
    {
        OrderId = first.Id, Recipient = first.Recipient, Address = first.ShippingAddress, Phone = first.Phone,
        Lines = [new() { OrderItemId = first.Lines[0].Id, Quantity = 3 },
                 new() { OrderId = second.Id, OrderItemId = second.Lines[0].Id, Quantity = 2 }]
    };

    [PostgreSqlFact]
    public Task Combined_shipment_keeps_frozen_order_numbers_in_details_lists_search_and_print() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var first = await ConfirmOrder(f, f.Customer, 3);
        var second = await ConfirmOrder(f, f.Customer, 2);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var draft = Combined(first, second);
        await shipments.SaveAsync(draft, Guid.NewGuid());
        var shipment = await shipments.GetAsync(draft.Id);
        await shipments.ActAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today, ""), "post");
        await f.Sql.ExecuteAsync("UPDATE orders SET number='changed-'||number WHERE id IN (@first,@second)",new{first=first.Id,second=second.Id});
        var expected = new[]{first.Number,second.Number};
        var saved = await shipments.GetAsync(draft.Id);
        Assert.Equal(string.Join("、",expected),saved.OrderNumber);
        Assert.Equal(expected,saved.Lines.Select(l=>l.OrderNumber));
        foreach(var number in expected){
            var listed = Assert.Single((await shipments.PageAsync(new(){Search=number})).Items);
            Assert.Equal(expected,listed.SourceOrders.Select(o=>o.Number));
        }
        Assert.Empty((await shipments.PageAsync(new(){Search="changed-"})).Items);
        var actor = await f.Workspace.MeAsync();
        var print = await f.Db.RunAsync(db => DocumentPrintService.Source(db,actor,new("shipment",saved.Id)));
        Assert.Equal(expected,print.Data.Items.Select(l=>l["item.order_number"]));
    });

    [PostgreSqlFact]
    public Task Combined_shipment_preserves_each_order_through_print_post_correction_receipt_and_return() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var first = await ConfirmOrder(f, f.Customer, 3);
        var second = await ConfirmOrder(f, f.Customer, 2);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var draft = Combined(first, second);
        await shipments.SaveAsync(draft, Guid.NewGuid());
        var shipment = await shipments.GetAsync(draft.Id);
        Assert.Equal(new Guid?[] { first.Id, second.Id }, shipment.Lines.Select(l => l.OrderId));
        Assert.Equal(shipment.Lines[0].SpecificationId, shipment.Lines[1].SpecificationId);
        foreach (var order in new[] { first, second })
        {
            var listed = Assert.Single((await shipments.PageAsync(new() { OrderId = order.Id })).Items);
            Assert.Equal(shipment.Id, listed.Id);
            Assert.Equal(new[] { first.Id, second.Id }, listed.SourceOrders.Select(o => o.OrderId));
            Assert.Equal(0m, (await f.Sales.OrderAsync(order.Id)).Lines[0].ShippedQuantity);
        }
        var actor = await f.Workspace.MeAsync();
        var print = await f.Db.RunAsync(db => DocumentPrintService.Source(db, actor, new("shipment", shipment.Id)));
        Assert.Contains(second.Number, print.Data.Fields["shipment.order_number"]);
        Assert.Equal(new[] { first.Number, second.Number }, print.Data.Items.Select(l => l["item.order_number"]));
        var edit = ShipmentService.Draft(shipment);
        await shipments.SaveAsync(edit, Guid.NewGuid());
        shipment = await shipments.GetAsync(shipment.Id);
        await shipments.ActAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today, ""), "post");
        shipment = await shipments.GetAsync(shipment.Id);
        Assert.Equal(3m, (await f.Sales.OrderAsync(first.Id)).Lines[0].ShippedQuantity);
        Assert.Equal(2m, (await f.Sales.OrderAsync(second.Id)).Lines[0].ShippedQuantity);
        var secondLine = shipment.Lines.Single(l => l.OrderId == second.Id).Id;
        await shipments.CorrectAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), "一件未发出", true, new() { [secondLine] = 1 }));
        shipment = await shipments.GetAsync(shipment.Id);
        Assert.Equal(1m, (await f.Sales.OrderAsync(second.Id)).Lines[0].ShippedQuantity);
        Assert.Equal(3m, (await f.Sales.OrderAsync(first.Id)).Lines[0].ShippedQuantity);
        await shipments.ActAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today, "王工"), "receive");
        shipment = await shipments.GetAsync(shipment.Id);
        await new FulfillmentExceptionService(new FixedUser(f.User), f.Db).ReturnAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today, "客户退回一件", new() { [secondLine] = 1 }));
        Assert.Equal(second.Id, await f.Sql.QuerySingleAsync<Guid>("SELECT order_id FROM fulfillment_records WHERE resource_id=@Id AND kind='actual_return'", shipment));
    });

    [PostgreSqlFact]
    public Task Combined_shipment_and_single_order_shipment_cannot_dispatch_the_same_remaining_quantity() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var first = await ConfirmOrder(f, f.Customer, 3);
        var second = await ConfirmOrder(f, f.Customer, 2);
        var combined = Combined(first, second);
        var single = new ShipmentDraft { OrderId = second.Id, Recipient = second.Recipient, Address = second.ShippingAddress, Phone = second.Phone,
            Lines = [new() { OrderItemId = second.Lines[0].Id, Quantity = 2 }] };
        await shipments.SaveAsync(combined, Guid.NewGuid());
        await shipments.SaveAsync(single, Guid.NewGuid());
        async Task<Exception?> Dispatch(Guid id)
        {
            var s = await shipments.GetAsync(id);
            return await Record.ExceptionAsync(() => shipments.ActAsync(new(s.Id, s.Version, Guid.NewGuid(), BusinessDate.Today), "post"));
        }
        var results = await Task.WhenAll(Dispatch(single.Id), Dispatch(combined.Id));
        Assert.Single(results, error => error is null);
        Assert.Single(results, error => error is RuleViolation);
        Assert.Equal(2m, (await f.Sales.OrderAsync(second.Id)).Lines[0].ShippedQuantity);
        var combinedPosted = (await shipments.GetAsync(combined.Id)).Status == "posted";
        Assert.Equal(combinedPosted ? 3m : 0m, (await f.Sales.OrderAsync(first.Id)).Lines[0].ShippedQuantity);
    });

    [PostgreSqlFact]
    public Task Combined_shipment_requires_each_order_to_meet_the_contract_policy() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var policy = await shipments.PolicyAsync();
        policy.RequireSignedContract = true;
        await shipments.SavePolicyAsync(policy, Guid.NewGuid());
        var first = await ConfirmOrder(f, f.Customer, 3);
        var second = await ConfirmOrder(f, f.Customer, 2);
        async Task Sign(SalesDocument order)
        {
            var c = await f.Contract(order);
            await f.Contracts.ActAsync(new(c.Id, c.Version, Guid.NewGuid()), "approve");
            c = await f.Contracts.GetAsync(c.Id);
            var attachments = new AttachmentService(new FixedUser(f.User), f.Db);
            using var pdf = new MemoryStream("%PDF-1.7 synthetic signed"u8.ToArray());
            var file = await attachments.UploadAsync(new(new("contract", c.Id, c.VersionId), c.Version, Guid.NewGuid(), "签署件", "", true, true), "signed.pdf", pdf);
            c = await f.Contracts.GetAsync(c.Id);
            await f.Contracts.ActAsync(new(c.Id, c.Version, Guid.NewGuid(), BusinessDate.Today, file), "sign");
        }
        await Sign(first);
        var draft = Combined(first, second);
        await shipments.SaveAsync(draft, Guid.NewGuid());
        var s = await shipments.GetAsync(draft.Id);
        Assert.Contains("签署", (await Assert.ThrowsAsync<RuleViolation>(() => shipments.ActAsync(new(s.Id, s.Version, Guid.NewGuid(), BusinessDate.Today), "post"))).Message);
        Assert.Equal("draft", (await shipments.GetAsync(s.Id)).Status);
        await Sign(second);
        await shipments.ActAsync(new(s.Id, s.Version, Guid.NewGuid(), BusinessDate.Today), "post");
        Assert.Equal("posted", (await shipments.GetAsync(s.Id)).Status);
    });

    [PostgreSqlFact]
    public Task Combined_shipment_rejects_wrong_customer_excess_quantity_and_partial_access() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var first = await ConfirmOrder(f, f.Customer, 3);
        var customer = new Customer { Code = "SECOND", Name = "其他客户", Addresses = [new() { Label = "工厂", Line = "上海路1号", Recipient = "王工", DefaultShipping = true }] };
        await f.Workspace.SaveCustomerAsync(customer);
        var other = await ConfirmOrder(f, customer.Id, 2);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        Assert.Contains("同一客户", (await Assert.ThrowsAsync<RuleViolation>(() => shipments.SaveAsync(Combined(first, other), Guid.NewGuid()))).Message);
        var second = await ConfirmOrder(f, f.Customer, 2);
        var draft = Combined(first, second);
        draft.Lines[1].Quantity = 3;
        await Assert.ThrowsAsync<RuleViolation>(() => shipments.SaveAsync(draft, Guid.NewGuid()));
        draft.Lines[1].Quantity = 2;
        await shipments.SaveAsync(draft, Guid.NewGuid());
        var role = new RoleInfo { Name = "订单交付", Grants = [new("order.view", DataScope.Delivery), new("shipment.view", DataScope.Delivery), new("shipment.write", DataScope.Delivery)] };
        await f.Workspace.SaveRoleAsync(role);
        var user = new UserEdit { Login = "combined-delivery", Name = "交付", Password = "long-test-password", Roles = [role.Id] };
        await f.Workspace.SaveUserAsync(user);
        var limited = new ShipmentService(new FixedUser(user.Id), f.Db);
        async Task Assign(Guid order) => await f.Sql.ExecuteAsync("INSERT INTO order_delivery_users(company_id,order_id,user_id) VALUES(@company,@order,@user)", new { company = first.CompanyId, order, user = user.Id });
        await Assign(first.Id);
        await Assert.ThrowsAsync<RuleViolation>(() => limited.GetAsync(draft.Id));
        await Assert.ThrowsAsync<RuleViolation>(() => limited.SaveAsync(Combined(first, second), Guid.NewGuid()));
        Assert.Empty((await limited.PageAsync(new() { OrderId = first.Id })).Items);
        await Assign(second.Id);
        Assert.Equal(draft.Id, (await limited.GetAsync(draft.Id)).Id);
        Assert.Single((await limited.PageAsync(new() { OrderId = second.Id })).Items);
    });
}
