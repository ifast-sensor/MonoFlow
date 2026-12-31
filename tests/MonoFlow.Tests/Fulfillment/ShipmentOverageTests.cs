using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class CancelledDocumentDeletionTests
{
    [PostgreSqlFact]
    public Task Shipment_overage_requires_reviewed_quantities_even_when_another_batch_posts() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f=await Setup(cs);
        var shipments=new ShipmentService(new FixedUser(f.User),f.Db);
        var order=await ConfirmOrder(f,f.Customer,10);
        ShipmentDraft Draft(int quantity)=>new(){OrderId=order.Id,Recipient=order.Recipient,Address=order.ShippingAddress,
            Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=quantity}]};
        var draft=Draft(11);
        await Assert.ThrowsAsync<RuleViolation>(()=>shipments.SaveAsync(draft,Guid.NewGuid()));
        draft.OverageReason="客户要求随货多发一只作备件";
        await shipments.SaveAsync(draft,Guid.NewGuid());
        var s=await shipments.GetAsync(draft.Id);
        Task Post(Shipment doc)=>shipments.ActAsync(new(doc.Id,doc.Version,Guid.NewGuid(),BusinessDate.Today),"post");
        await Assert.ThrowsAsync<RuleViolation>(()=>Post(s));
        var expected=ShipmentService.OverageLines(s,new Dictionary<Guid,SalesDocument>{{order.Id,order}});
        Assert.Equal(1,Assert.Single(expected).Excess);
        var limitedRole=new RoleInfo{Name="只可确认发货",Grants=[new("order.view",DataScope.All),new("shipment.view",DataScope.All),new("shipment.confirm",DataScope.All),new("shipment.release",DataScope.All)]};
        await f.Workspace.SaveRoleAsync(limitedRole);
        var user=new UserEdit{Login="dispatch",Name="仓库",Password="long-test-password",Roles=[limitedRole.Id]};
        await f.Workspace.SaveUserAsync(user);
        var release=new ShipmentOverageRelease(s.Id,s.Version,Guid.NewGuid(),expected);
        var denied=await Assert.ThrowsAsync<RuleViolation>(()=>new ShipmentService(new FixedUser(user.Id),f.Db).ReleaseOverageAsync(release));
        Assert.Equal("access_denied",denied.Code);
        await shipments.ReleaseOverageAsync(release);
        await shipments.ReleaseOverageAsync(release);
        var other=Draft(2);await shipments.SaveAsync(other,Guid.NewGuid());await Post(await shipments.GetAsync(other.Id));
        s=await shipments.GetAsync(s.Id);
        await Assert.ThrowsAsync<RuleViolation>(()=>Post(s));
        await Assert.ThrowsAsync<RuleViolation>(()=>shipments.ReleaseOverageAsync(new(s.Id,s.Version,Guid.NewGuid(),expected)));
        order=await f.Sales.OrderAsync(order.Id);
        var current=ShipmentService.OverageLines(s,new Dictionary<Guid,SalesDocument>{{order.Id,order}});
        Assert.Equal(3,Assert.Single(current).Excess);
        await shipments.ReleaseOverageAsync(new(s.Id,s.Version,Guid.NewGuid(),current));
        s=await shipments.GetAsync(s.Id);
        var edit=ShipmentService.Draft(s);edit.Carrier="同城配送";
        await shipments.SaveAsync(edit,Guid.NewGuid());
        s=await shipments.GetAsync(s.Id);await Assert.ThrowsAsync<RuleViolation>(()=>Post(s));
        await shipments.ReleaseOverageAsync(new(s.Id,s.Version,Guid.NewGuid(),current));
        await Post(await shipments.GetAsync(s.Id));
        var saved=await f.Sales.OrderAsync(order.Id);
        var line=Assert.Single(saved.Lines);
        Assert.Equal(order.Gross,saved.Gross);Assert.Equal(10,line.Quantity);Assert.Equal(13,line.ShippedQuantity);Assert.Equal(3,line.OverShippedQuantity);Assert.Equal(0,line.RemainingQuantity);
        Assert.Equal(0,await f.Sql.QuerySingleAsync<decimal>("SELECT remaining_quantity FROM order_delivery_progress WHERE order_id=@Id",order));
        Assert.Equal(3,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE resource_id=@Id AND action='shipment.overage.release'",s));
        var releaseSafe=await f.Sql.QueryFirstAsync<string>("SELECT safe_details FROM audit_log WHERE resource_id=@Id AND action='shipment.overage.release'",s);
        Assert.Contains("批准订单超发",releaseSafe);Assert.DoesNotContain(draft.OverageReason,releaseSafe);
        var audit=await f.Sql.QuerySingleAsync<string>("SELECT details FROM audit_log WHERE resource_id=@Id AND action='shipment.overage.post'",s);
        var postSafe=await f.Sql.QuerySingleAsync<string>("SELECT safe_details FROM audit_log WHERE resource_id=@Id AND action='shipment.overage.post'",s);
        Assert.Contains(order.Number,audit);Assert.Contains("\"Excess\":3",audit);
        Assert.Contains("确认超发出库",postSafe);Assert.DoesNotContain(draft.OverageReason,postSafe);
    });

    [PostgreSqlFact]
    public Task Shipment_correction_respects_returned_and_corrected_quantity_lower_bound() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f=await Setup(cs);
        var first=await ConfirmOrder(f,f.Customer,3);var second=await ConfirmOrder(f,f.Customer,2);
        var admin=new FixedUser(f.User);
        var ships=new ShipmentService(admin,f.Db);
        var exceptions=new FulfillmentExceptionService(admin,f.Db);
        var corrections=new DocumentCorrectionService(admin,f.Db);
        var draft=Combined(first,second);
        draft.Lines[1].Quantity=5;draft.OverageReason="第二单客户要求多发 3 件作备品";
        await ships.SaveAsync(draft,Guid.NewGuid());
        var s=await ships.GetAsync(draft.Id);
        var overages=ShipmentService.OverageLines(s,new Dictionary<Guid,SalesDocument>{{first.Id,first},{second.Id,second}});
        await ships.ReleaseOverageAsync(new(s.Id,s.Version,Guid.NewGuid(),overages));
        s=await ships.GetAsync(s.Id);
        await ships.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");
        s=await ships.GetAsync(s.Id);
        var line=s.Lines.Single(l=>l.OrderId==second.Id);
        await ships.CorrectAsync(new(s.Id,s.Version,Guid.NewGuid(),"误确认 1 件",true,new(){[line.Id]=1}));
        s=await ships.GetAsync(s.Id);
        var staleInput=new DocumentCorrectionInput{Kind="shipment",Id=s.Id,Version=s.Version,Reason="退货前预览改为 2 件",Lines=[new(){LineId=line.Id,Quantity=2}]};
        var stalePreview=await corrections.PreviewAsync(staleInput);
        await exceptions.ReturnAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"实际退回 3 件",new(){[line.Id]=3}));
        s=await ships.GetAsync(s.Id);
        // Lower bound is Corrected (1) + Returned (3) = 4. Both preview and save below 4 must be rejected.
        var below=new DocumentCorrectionInput{Kind="shipment",Id=s.Id,Version=s.Version,Reason="尝试改为低于冲正加退货下限",Lines=[new(){LineId=line.Id,Quantity=3}]};
        Assert.Contains("不能小于",(await Assert.ThrowsAsync<RuleViolation>(()=>corrections.PreviewAsync(below))).Message);
        staleInput.Version=s.Version;
        Assert.Contains("不能小于",(await Assert.ThrowsAsync<RuleViolation>(()=>corrections.SaveAsync(staleInput,stalePreview,Guid.NewGuid()))).Message);
        Assert.Equal(5,(await ships.GetAsync(s.Id)).Lines.Single(l=>l.Id==line.Id).Quantity);
        // Exact lower bound (4) is allowed and leaves returnable quantity at 0.
        var exact=new DocumentCorrectionInput{Kind="shipment",Id=s.Id,Version=s.Version,Reason="核对实发为 4 件",Lines=[new(){LineId=line.Id,Quantity=4}]};
        var exactPreview=await corrections.PreviewAsync(exact);
        await corrections.SaveAsync(exact,exactPreview,Guid.NewGuid());
        Assert.Equal(4,(await ships.GetAsync(s.Id)).Lines.Single(l=>l.Id==line.Id).Quantity);
        Assert.Equal(0,(await exceptions.ReturnAvailableAsync(s.Id))[line.Id]);
    });

    [PostgreSqlFact]
    public Task Shipment_supplement_belongs_to_its_order_and_can_be_returned_independently() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f=await Setup(cs);
        var first=await ConfirmOrder(f,f.Customer,3);var second=await ConfirmOrder(f,f.Customer,4);
        var ships=new ShipmentService(new FixedUser(f.User),f.Db);
        var extra=new Product{CategoryId=(await f.Workspace.ProductAsync(f.Product)).CategoryId,Code="GIFT",Name="随货配件"};
        await f.Workspace.SaveProductAsync(extra);
        var draft=Combined(first,second);
        draft.Lines[1]=new(){OrderId=second.Id,ProductId=extra.Id,SpecificationId=(await f.Workspace.SpecificationsAsync(extra.Id)).Single().Id,Quantity=2};
        draft.OverageReason="配件随第二张订单赠送";await ships.SaveAsync(draft,Guid.NewGuid());
        var s=await ships.GetAsync(draft.Id);
        var rows=ShipmentService.OverageLines(s,new Dictionary<Guid,SalesDocument>{{first.Id,first},{second.Id,second}});
        var row=Assert.Single(rows);Assert.Equal(second.Id,row.OrderId);Assert.Null(row.OrderItemId);Assert.Equal(2,row.Excess);
        await ships.ReleaseOverageAsync(new(s.Id,s.Version,Guid.NewGuid(),rows));s=await ships.GetAsync(s.Id);
        await ships.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");
        Assert.Equal(3,(await f.Sales.OrderAsync(first.Id)).Lines.Single().ShippedQuantity);
        Assert.Equal(0,(await f.Sales.OrderAsync(second.Id)).Lines.Single().ShippedQuantity);
        Assert.NotEmpty(await f.Sales.OrderEndBlockersAsync(second.Id,"cancel"));
        s=await ships.GetAsync(s.Id);
        await new FulfillmentExceptionService(new FixedUser(f.User),f.Db).ReturnAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"退回附送配件",new(){[row.LineId]=1}));
        Assert.Equal(second.Id,await f.Sql.QuerySingleAsync<Guid>("SELECT order_id FROM fulfillment_records WHERE resource_id=@Id AND kind='actual_return'",s));
    });
}
