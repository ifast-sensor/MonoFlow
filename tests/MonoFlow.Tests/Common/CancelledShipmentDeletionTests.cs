using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class CancelledDocumentDeletionTests
{
    [PostgreSqlFact]
    public Task Cancelled_contract_shipment_then_order_delete_with_explicit_dependencies() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var order = await f.Order(confirm: true);
        var contract = await f.Contract(order);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var draft = new ShipmentDraft { OrderId = order.Id, Recipient = order.Recipient, Address = order.ShippingAddress,
            Lines = [new() { OrderItemId = order.Lines[0].Id, Quantity = 1 }] };
        await shipments.SaveAsync(draft, Guid.NewGuid());
        var shipment = await shipments.GetAsync(draft.Id);
        var attachments = new AttachmentService(new FixedUser(f.User), f.Db);
        var file = await attachments.UploadAsync(new(new("shipment", shipment.Id), shipment.Version, Guid.NewGuid(), "其他", "备货说明", true, true),
            "draft.pdf", new MemoryStream("%PDF-1.7\n%%EOF"u8.ToArray()));
        shipment = await shipments.GetAsync(shipment.Id);
        await shipments.ActAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today, "未发货取消"), "cancel");
        shipment = await shipments.GetAsync(shipment.Id);
        await f.Contracts.CancelAsync(new(contract.Id, contract.Version, Guid.NewGuid(), "采购取消"));
        contract = await f.Contracts.GetAsync(contract.Id);
        order = await f.Cancel(order);
        await f.Delete("contract", contract.Id, contract.Version);

        var blocked = await f.Preview("order", order.Id, order.Version);
        Assert.Contains("发货单", blocked.Reason);
        Assert.Equal($"/shipments/{shipment.Id}", blocked.RelatedUrl);
        var role = new RoleInfo { Name = "仅订单清理", Grants = [new("order.view", DataScope.All), new("order.delete", DataScope.All)] };
        await f.Workspace.SaveRoleAsync(role);
        var user = new UserEdit { Login = "order-cleanup", Name = "订单清理", Password = "long-test-password", Roles = [role.Id] };
        await f.Workspace.SaveUserAsync(user);
        var limited = new WorkspaceService(new FixedUser(user.Id), f.Db);
        Assert.Null(Assert.Single(await limited.PreviewDeleteAsync("order", [new(order.Id, order.Version)])).RelatedUrl);

        Assert.Contains("附件 1 项", (await f.Preview("shipment", shipment.Id, shipment.Version)).Explanation);
        await f.Delete("shipment", shipment.Id, shipment.Version);
        await f.Delete("order", order.Id, order.Version);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments WHERE id=@Id", shipment));
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_number_allocations WHERE document_id=@Id", shipment));
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='shipment.delete' AND resource_id=@Id", shipment));
        var actor = await f.Workspace.MeAsync();
        var source = await f.Db.RunAsync(db => db.DeletedDocumentSourceAsync(actor.CompanyId, "attachment", file));
        Assert.NotNull(source);
        Assert.Equal("order", source.SourceKind);
        Assert.True(source.ContainsPrices);
        source.RequireRead(actor, "shipment.attachment.read");
        Assert.Throws<RuleViolation>(() => source.RequireRead(actor with { Grants = actor.Grants.Where(g => g.Permission != "order.amount.read").ToArray() }));
        Assert.Throws<RuleViolation>(() => source.RequireRead(actor with { Grants = actor.Grants.Where(g => g.Permission != "order.view").ToArray() }));
        await Assert.ThrowsAsync<RuleViolation>(() => attachments.DownloadAsync(file, false));
    });

    [PostgreSqlFact]
    public Task Cancelled_shipment_preserves_scope_boundary_and_rechecks_permissions_at_delete() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var order = await f.Order(confirm: true);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var draft = new ShipmentDraft { OrderId = order.Id, Recipient = order.Recipient, Address = order.ShippingAddress,
            Lines = [new() { OrderItemId = order.Lines[0].Id, Quantity = 1 }] };
        await shipments.SaveAsync(draft, Guid.NewGuid());
        var shipment = await shipments.GetAsync(draft.Id);
        await shipments.ActAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today, "取消"), "cancel");
        shipment = await shipments.GetAsync(shipment.Id);
        var role = new RoleInfo { Name = "发货清理", Grants = [new("order.view", DataScope.All), new("shipment.view", DataScope.All), new("shipment.delete", DataScope.Owner)] };
        await f.Workspace.SaveRoleAsync(role);
        var user = new UserEdit { Login = "shipment-cleanup", Name = "发货清理", Password = "long-test-password", Roles = [role.Id] };
        await f.Workspace.SaveUserAsync(user);
        var limited = new WorkspaceService(new FixedUser(user.Id), f.Db);
        var items = new[] { new DeleteItem(shipment.Id, shipment.Version) };
        Assert.Contains("授权范围不包含", Assert.Single(await limited.PreviewDeleteAsync("shipment", items)).Reason);
        await Assert.ThrowsAsync<RuleViolation>(() => limited.DeleteAsync("shipment", items));
        role = (await f.Workspace.RolesAsync()).Single(r => r.Id == role.Id);
        role.Grants.RemoveAll(g => g.Permission == "shipment.delete");
        role.Grants.Add(new("shipment.delete", DataScope.Delivery));
        await f.Workspace.SaveRoleAsync(role);
        await f.Sql.ExecuteAsync("INSERT INTO order_delivery_users(company_id,order_id,user_id) VALUES(@CompanyId,@Id,@user)", new { order.CompanyId, order.Id, user = user.Id });
        Assert.True(Assert.Single(await limited.PreviewDeleteAsync("shipment", items)).Allowed);
        await f.Sql.ExecuteAsync("DELETE FROM order_delivery_users WHERE order_id=@Id AND user_id=@user", new { order.Id, user = user.Id });
        await Assert.ThrowsAsync<RuleViolation>(() => limited.DeleteAsync("shipment", items));
        await f.Delete("shipment", shipment.Id, shipment.Version);
    });
}
