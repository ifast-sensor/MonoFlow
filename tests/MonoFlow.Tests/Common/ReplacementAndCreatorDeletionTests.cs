using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Npgsql;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Shipment_delivery_cleanup_scope_includes_owner_and_creator_without_granting_strangers_access() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f=await Setup(cs);var setup=await ShipmentSetup(f);
        var ships=new ShipmentService(new FixedUser(setup.User),f.Db);
        var draft=new ShipmentDraft{OrderId=setup.Order.Id,Recipient=setup.Order.Recipient,Phone=setup.Order.Phone,Address=setup.Order.ShippingAddress,
            Lines=[new(){OrderItemId=setup.Order.Lines[0].Id,Quantity=1}]};
        await ships.SaveAsync(draft,Guid.NewGuid());var shipment=await ships.GetAsync(draft.Id);
        var role=(await f.Workspace.RolesAsync()).Single(x=>x.Name=="ship-agent");
        role.Grants=[new("order.view",DataScope.All),new("shipment.view",DataScope.All),new("shipment.delete",DataScope.Delivery)];
        await f.Workspace.SaveRoleAsync(role);
        await f.Sql.ExecuteAsync("DELETE FROM order_delivery_users WHERE order_id=@Id",setup.Order);
        var creator=new WorkspaceService(new FixedUser(setup.User),f.Db);
        var items=new[]{new DeleteItem(shipment.Id,shipment.Version)};
        Assert.True(Assert.Single(await creator.PreviewDeleteAsync("shipment",items)).Allowed);
        var outsider=await GroupUser(f,"unrelated-cleaner",role.Grants.ToList());
        Assert.False(Assert.Single(await new WorkspaceService(new FixedUser(outsider.Id),f.Db).PreviewDeleteAsync("shipment",items)).Allowed);
        // 来源查看权限撤销后，创建人身份不能绕过限制。
        role=(await f.Workspace.RolesAsync()).Single(x=>x.Id==role.Id);
        role.Grants.RemoveAll(x=>x.Permission=="order.view");await f.Workspace.SaveRoleAsync(role);
        Assert.False(Assert.Single(await creator.PreviewDeleteAsync("shipment",items)).Allowed);
        await Assert.ThrowsAsync<RuleViolation>(()=>creator.DeleteAsync("shipment",items));
        role=(await f.Workspace.RolesAsync()).Single(x=>x.Id==role.Id);
        role.Grants.Add(new("order.view",DataScope.All));await f.Workspace.SaveRoleAsync(role);
        await creator.DeleteAsync("shipment",items);
        // 来源负责人不在交付指派名单时，同样可以清理自己的未发货单。
        draft.Id=Guid.NewGuid();draft.Version=0;
        await new ShipmentService(new FixedUser(f.User),f.Db).SaveAsync(draft,Guid.NewGuid());
        var owner=await GroupUser(f,"shipment-owner-cleaner",[new("order.view",DataScope.Owner),new("shipment.view",DataScope.Owner),new("shipment.delete",DataScope.Delivery)]);
        await f.Sql.ExecuteAsync("UPDATE orders SET owner_id=@owner WHERE id=@Id",new{setup.Order.Id,owner=owner.Id});
        var ownerWorkspace=new WorkspaceService(new FixedUser(owner.Id),f.Db);
        shipment=await new ShipmentService(new FixedUser(owner.Id),f.Db).GetAsync(draft.Id);
        await ownerWorkspace.DeleteAsync("shipment",[new(shipment.Id,shipment.Version)]);
    });

    [PostgreSqlFact]
    public Task Shipment_creator_with_own_delete_scope_can_remove_visible_draft_but_not_others_or_posted_shipments() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f=await Setup(cs);
        var setup=await ShipmentSetup(f);
        var role=(await f.Workspace.RolesAsync()).Single(x=>x.Name=="ship-agent");
        role.Grants.Add(new("shipment.delete",DataScope.Owner));await f.Workspace.SaveRoleAsync(role);
        var ships=new ShipmentService(new FixedUser(setup.User),f.Db);
        async Task<Shipment> Save()
        {
            var draft=new ShipmentDraft{OrderId=setup.Order.Id,Recipient=setup.Order.Recipient,Phone=setup.Order.Phone,Address=setup.Order.ShippingAddress,
                Lines=[new(){OrderItemId=setup.Order.Lines[0].Id,Quantity=1}]};
            await ships.SaveAsync(draft,Guid.NewGuid());return await ships.GetAsync(draft.Id);
        }
        var shipment=await Save();Assert.Equal(setup.User,shipment.CreatedBy);Assert.NotEqual(shipment.OwnerId,shipment.CreatedBy);
        var creator=new WorkspaceService(new FixedUser(setup.User),f.Db);
        Assert.True(Assert.Single(await creator.PreviewDeleteAsync("shipment",[new(shipment.Id,shipment.Version)])).Allowed);
        var other=await GroupUser(f,"other-cleaner",[new("order.view",DataScope.All),new("shipment.view",DataScope.All),new("shipment.delete",DataScope.Owner)]);
        var stranger=new WorkspaceService(new FixedUser(other.Id),f.Db);
        Assert.False(Assert.Single(await stranger.PreviewDeleteAsync("shipment",[new(shipment.Id,shipment.Version)])).Allowed);
        await creator.DeleteAsync("shipment",[new(shipment.Id,shipment.Version)]);
        shipment=await Save();var adminShips=new ShipmentService(new FixedUser(f.User),f.Db);
        await adminShips.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");shipment=await ships.GetAsync(shipment.Id);
        Assert.False(Assert.Single(await creator.PreviewDeleteAsync("shipment",[new(shipment.Id,shipment.Version)])).Allowed);
        shipment=await Save();
        role=(await f.Workspace.RolesAsync()).Single(x=>x.Id==role.Id);
        role.Grants.RemoveAll(x=>x.Permission=="shipment.delete");await f.Workspace.SaveRoleAsync(role);
        await Assert.ThrowsAsync<RuleViolation>(()=>creator.DeleteAsync("shipment",[new(shipment.Id,shipment.Version)]));
    });

    [PostgreSqlFact]
    public Task Cancelled_replaced_order_can_be_deleted_with_history_retained_on_live_replacement() => DbUpMigrationTests.InPreviousDatabase(async cs =>
    {
        await using var f=await Setup(cs);var user=new FixedUser(f.User);
        // 从旧外键和凭证触发器升级，不能只覆盖新建数据库。
        await f.Sql.ExecuteAsync("""
            ALTER TABLE fulfillment_records DROP CONSTRAINT fulfillment_records_company_id_order_id_fkey;
            ALTER TABLE fulfillment_records ADD CONSTRAINT fulfillment_records_company_id_order_id_fkey FOREIGN KEY(company_id,order_id) REFERENCES orders(company_id,id);
            DROP TRIGGER immutable_fulfillment_record ON fulfillment_records;
            CREATE TRIGGER immutable_fulfillment_record BEFORE DELETE OR UPDATE ON fulfillment_records FOR EACH ROW EXECUTE FUNCTION protect_business_evidence();
            DELETE FROM schemaversions WHERE scriptname LIKE '%20261029_004_replaced_order_cleanup.sql';
            """);
        await f.Db.MigrateAsync();await f.Db.MigrateAsync();
        var sales=new SalesService(user,f.Db);var exceptions=new FulfillmentExceptionService(user,f.Db);
        var input=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=2,UnitPrice=100}]};
        await sales.SaveDirectOrderAsync(input,Guid.NewGuid());var old=await sales.OrderAsync(input.Id);
        await sales.ConfirmAsync(new(old.Id,old.Version,Guid.NewGuid()));old=await sales.OrderAsync(old.Id);
        var id=await exceptions.ReplaceAsync(new(old.Id,old.Version,Guid.NewGuid(),"重新核对价格"));
        old=await sales.OrderAsync(old.Id);var replacement=await sales.OrderAsync(id);
        await sales.ConfirmAsync(new(id,replacement.Version,Guid.NewGuid()));replacement=await sales.OrderAsync(id);
        await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM fulfillment_records WHERE order_id=@Id",old));
        var preview=Assert.Single(await f.Workspace.PreviewDeleteAsync("order",[new(old.Id,old.Version)]));
        Assert.True(preview.Allowed,preview.Reason);Assert.Contains("换单记录",preview.Explanation);
        await f.Workspace.DeleteAsync("order",[new(old.Id,old.Version)]);
        var after=await sales.OrderAsync(id);Assert.Equal(replacement.Status,after.Status);Assert.Equal(replacement.Gross,after.Gross);
        Assert.Equal(replacement.Lines.Select(x=>x.Id),after.Lines.Select(x=>x.Id));
        Assert.Null(await f.Sql.ExecuteScalarAsync<Guid?>("SELECT replaces_order_id FROM orders WHERE id=@id",new{id}));
        var history=Assert.Single(await exceptions.HistoryAsync(id));Assert.Equal("replacement",history.Kind);Assert.Contains(old.Number,history.Reason);Assert.Contains("已删除",history.Reason);
        Assert.Equal(old.Number,await f.Sql.ExecuteScalarAsync<string>("SELECT number FROM document_number_allocations WHERE document_id=@Id",old));
        Assert.Equal("重新核对价格",await f.Sql.ExecuteScalarAsync<string>("SELECT details::jsonb->'replacementHistory'->0->>'reason' FROM audit_log WHERE action='order.delete' AND resource_id=@Id",old));
        await f.Db.MigrateAsync();
    });

    [PostgreSqlFact]
    public Task Replacement_does_not_bypass_other_evidence_or_atomic_deletion_checks() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f=await Setup(cs);var user=new FixedUser(f.User);var sales=new SalesService(user,f.Db);
        async Task<SalesDocument> Save(){var input=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};await sales.SaveDirectOrderAsync(input,Guid.NewGuid());return await sales.OrderAsync(input.Id);}
        var old=await Save();await sales.ConfirmAsync(new(old.Id,old.Version,Guid.NewGuid()));old=await sales.OrderAsync(old.Id);
        await new FulfillmentExceptionService(user,f.Db).ReplaceAsync(new(old.Id,old.Version,Guid.NewGuid(),"换单"));old=await sales.OrderAsync(old.Id);
        Assert.True(Assert.Single(await f.Workspace.PreviewDeleteAsync("order",[new(old.Id,old.Version)])).Allowed);
        await f.Sql.ExecuteAsync("INSERT INTO fulfillment_records(id,company_id,order_id,kind,resource_id,reason,details,created_by) VALUES(@record,@CompanyId,@Id,'reopen',@Id,'历史履约变更','{}',@actor)",new{record=Guid.NewGuid(),old.CompanyId,old.Id,actor=f.User});
        Assert.Contains("履约",Assert.Single(await f.Workspace.PreviewDeleteAsync("order",[new(old.Id,old.Version)])).Reason);
        var other=await Save();
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.DeleteAsync("order",[new(other.Id,other.Version),new(old.Id,old.Version)]));
        Assert.NotNull(await sales.OrderAsync(other.Id));Assert.NotNull(await sales.OrderAsync(old.Id));
        await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM fulfillment_records WHERE order_id=@Id",old));
    });
}
