using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Npgsql;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class CancelledDocumentDeletionTests
{
    static Task<int> ConfirmSpecial(Fixture f,string kind,DeleteItem item,string reason) =>
        f.Workspace.DeleteAsync(kind,[item],new Dictionary<Guid,string>{{item.Id,"admin_delete"}},reason,true);

    [PostgreSqlFact]
    public Task Failure_to_write_the_audit_rolls_back_the_entire_batch_and_evidence() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var first=await f.Order(true);
        var second=await f.Order(true);
        DeleteItem[] batch=[new(first.Id,first.Version),new(second.Id,second.Version)];
        await f.Sql.ExecuteAsync($"ALTER TABLE audit_log ADD CONSTRAINT test_audit_failure CHECK (action<>'order.delete' OR resource_id<>'{second.Id}')");
        Task<int> DeleteBatch()=>f.Workspace.DeleteAsync("order",batch,batch.ToDictionary(x=>x.Id,_=>"admin_delete"),"重复订单",true);
        await Assert.ThrowsAsync<RuleViolation>(DeleteBatch);
        Assert.Equal(2,(await f.Sales.PageAsync(new(),true)).Items.Count);
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_deletion_evidence"));
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='order.delete'"));
        await f.Sql.ExecuteAsync("ALTER TABLE audit_log DROP CONSTRAINT test_audit_failure");
        Assert.Equal(2,await DeleteBatch());
        Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='order.delete' AND actor_id=@User AND details::jsonb->>'reason'='重复订单'",new{f.User}));
    });

    [PostgreSqlFact]
    public Task Batch_removes_original_and_replacement_without_invalidating_the_confirmed_versions() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var old=await f.Order(true);
        var id=await new FulfillmentExceptionService(new FixedUser(f.User),f.Db).ReplaceAsync(new(old.Id,old.Version,Guid.NewGuid(),"换单"));
        old=await f.Sales.OrderAsync(old.Id);
        var next=await f.Sales.OrderAsync(id);
        await f.Sales.ConfirmAsync(new(id,next.Version,Guid.NewGuid()));next=await f.Sales.OrderAsync(id);
        DeleteItem[] batch=[new(old.Id,old.Version),new(next.Id,next.Version)];
        var actions=(await f.Workspace.PreviewDeleteAsync("order",batch,true)).ToDictionary(x=>x.Id,x=>x.Action);
        Assert.Equal("admin_delete",actions[next.Id]);
        Assert.Equal(2,await f.Workspace.DeleteAsync("order",batch,actions,"原单和换单均重复",true));
        Assert.Empty((await f.Sales.PageAsync(new(),true)).Items);
        Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='order.delete'"));
    });

    [PostgreSqlFact]
    public Task Converted_quote_can_be_removed_before_its_order() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var draft=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
        await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());
        var q=await f.Sales.QuoteAsync(draft.Id);
        await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");q=await f.Sales.QuoteAsync(q.Id);
        var orderId=await f.Sales.AcceptAndConvertAsync(new(q.Id,q.Version,Guid.NewGuid(),"客户确认",BusinessDate.Today,null));
        q=await f.Sales.QuoteAsync(q.Id);
        await ConfirmSpecial(f,"quotation",new(q.Id,q.Version),"删除报价，保留订单");
        Assert.Empty((await f.Sales.PageAsync(new())).Items);
        Assert.Equal(q.Id,(await f.Sales.OrderAsync(orderId)).SourceQuotationId);
    });

    [PostgreSqlFact]
    public Task Loan_can_be_removed_before_its_posted_shipment() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var user=new FixedUser(f.User);
        var loans=new LoanService(user,f.Db);
        var loan=await loans.GetAsync(await loans.CreateAsync(new(){CustomerId=f.Customer,Reason="调试",Lines=[new(){ProductId=f.Product,Quantity=2}]},Guid.NewGuid()));
        var ship=new ShipmentService(user,f.Db);
        var s=await ship.GetAsync(await ship.SaveAsync(new(){SourceKind="loan",LoanId=loan.Id,Recipient="张工",Address="现场",
            Lines=[new(){LoanItemId=loan.Lines[0].Id,Quantity=1}]},Guid.NewGuid()));
        await ship.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");
        await ConfirmSpecial(f,"loan",new(loan.Id,loan.Version),"重复租借");
        await Assert.ThrowsAsync<RuleViolation>(()=>loans.GetAsync(loan.Id));
        s=await ship.GetAsync(s.Id);
        Assert.Equal("posted",s.Status);
        await ConfirmSpecial(f,"shipment",new(s.Id,s.Version),"重复发货");
        await Assert.ThrowsAsync<RuleViolation>(()=>ship.GetAsync(s.Id));
    });

    [PostgreSqlFact]
    public Task Special_delete_rechecks_every_source_until_combined_shipment_is_received() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var first=await ConfirmOrder(f,f.Customer,3);
        var second=await ConfirmOrder(f,f.Customer,2);
        var ship=new ShipmentService(new FixedUser(f.User),f.Db);
        async Task<DeletePreview> Preview(Guid id)
        {
            var order=await f.Sales.OrderAsync(id);
            return Assert.Single(await f.Workspace.PreviewDeleteAsync("order",[new(id,order.Version)],true));
        }
        async Task CheckBlocked()
        {
            foreach(var id in new[]{first.Id,second.Id})
            {
                var preview=await Preview(id);
                Assert.False(preview.Allowed);
                Assert.Contains("发货单",preview.Reason);
                var order=await f.Sales.OrderAsync(id);
                await Assert.ThrowsAsync<RuleViolation>(()=>ConfirmSpecial(f,"order",new(id,order.Version),"误录"));
            }
        }
        Assert.True((await Preview(second.Id)).AdminDelete);
        var s=await ship.GetAsync(await ship.SaveAsync(Combined(first,second),Guid.NewGuid()));
        await CheckBlocked();
        await ship.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");
        await CheckBlocked();
        s=await ship.GetAsync(s.Id);
        // 第二单全部冲正后，第一单仍须能独立完成签收。
        var line=s.Lines.Single(l=>l.OrderId==second.Id);
        await ship.CorrectAsync(new(s.Id,s.Version,Guid.NewGuid(),"第二单未发出",true,new(){[line.Id]=line.Quantity}));
        second=await f.Sales.OrderAsync(second.Id);
        await ConfirmSpecial(f,"order",new(second.Id,second.Version),"重复订单");
        Assert.False((await Preview(first.Id)).Allowed);
        s=await ship.GetAsync(s.Id);
        await ship.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"王工"),"receive");
        Assert.True((await Preview(first.Id)).AdminDelete);
    });

    [PostgreSqlFact]
    public Task Deleting_a_posted_combined_shipment_reconciles_every_source_and_preserves_other_shipments() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var first=await ConfirmOrder(f,f.Customer,4);
        var second=await ConfirmOrder(f,f.Customer,2);
        var ship=new ShipmentService(new FixedUser(f.User),f.Db);
        async Task<Shipment> Post(ShipmentDraft draft)
        {
            var s=await ship.GetAsync(await ship.SaveAsync(draft,Guid.NewGuid()));
            await ship.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");
            return await ship.GetAsync(s.Id);
        }
        var other=await Post(new(){OrderId=first.Id,Recipient=first.Recipient,Address=first.ShippingAddress,
            Lines=[new(){OrderItemId=first.Lines[0].Id,Quantity=1}]});
        var combined=await Post(Combined(first,second));
        const string events="SELECT count(*) FROM business_outbox WHERE event_type='order.reconcile' AND resource_id=ANY(@ids)";
        var args=new{ids=new[]{first.Id,second.Id}};
        var before=await f.Sql.ExecuteScalarAsync<int>(events,args);
        await ConfirmSpecial(f,"shipment",new(combined.Id,combined.Version),"重复录入合并发货单");
        Assert.Equal(before+2,await f.Sql.ExecuteScalarAsync<int>(events,args));
        Assert.Equal("posted",(await ship.GetAsync(other.Id)).Status);
        Assert.Equal(1,(await f.Sales.OrderAsync(first.Id)).Lines[0].ShippedQuantity);
        Assert.Equal(0,(await f.Sales.OrderAsync(second.Id)).Lines[0].ShippedQuantity);
    });

    [PostgreSqlFact]
    public Task Terminated_contract_keeps_termination_evidence_after_deletion() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var user=new FixedUser(f.User);
        var files=new AttachmentService(user,f.Db);
        var c=await f.Contract(await f.Order(true));
        async Task<Guid> Upload(string category)
        {
            var id=await files.UploadAsync(new(new("contract",c.Id,c.VersionId),c.Version,Guid.NewGuid(),category,"",true,true),
                "contract.pdf",new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 "+category)));
            c=await f.Contracts.GetAsync(c.Id);
            return id;
        }
        await f.Contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"approve");c=await f.Contracts.GetAsync(c.Id);
        var signed=await Upload("签署件");
        await f.Contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid(),BusinessDate.Today,signed),"sign");c=await f.Contracts.GetAsync(c.Id);
        var evidence=await Upload("补充协议");
        await new FulfillmentExceptionService(user,f.Db).TerminateContractAsync(new(c.Id,c.Version,Guid.NewGuid(),"双方解除",true,evidence));
        c=await f.Contracts.GetAsync(c.Id);
        await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM contract_termination_evidence WHERE contract_id=@Id",new{c.Id}));
        await ConfirmSpecial(f,"contract",new(c.Id,c.Version),"归档重复");
        Assert.Equal(evidence,await f.Sql.ExecuteScalarAsync<Guid>("SELECT (records->'contract_termination_evidence'->0->>'file_id')::uuid FROM document_deletion_evidence WHERE document_id=@Id",new{c.Id}));
    });

    [PostgreSqlFact]
    public Task Deleting_a_contract_with_receipts_preserves_the_loan_until_separately_deleted() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var user=new FixedUser(f.User);
        var id=await f.Contracts.ArchiveAsync(new(){CustomerId=f.Customer,Title="归档合同",Amount=100},
            Guid.NewGuid(),"archive.pdf",new MemoryStream("%PDF-1.7 test"u8.ToArray()));
        var c=await f.Contracts.GetAsync(id);
        await new ContractReceiptService(user,f.Db).SaveAsync(new(){ContractId=id,Version=c.Version,Amount=40,Operation="opening"},Guid.NewGuid());
        var loans=new LoanService(user,f.Db);
        var loanId=await loans.CreateAsync(new(){CustomerId=f.Customer,ContractId=id,Reason="借用",Lines=[new(){ProductId=f.Product,Quantity=2}]},Guid.NewGuid());
        var loan=await loans.GetAsync(loanId);
        await loans.ReturnAsync(new(loanId,loan.Version,Guid.NewGuid(),BusinessDate.Today,"归还一件",new(){{loan.Lines[0].Id,1}}));
        c=await f.Contracts.GetAsync(id);
        await ConfirmSpecial(f,"contract",new(id,c.Version),"重复合同");
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Contracts.GetAsync(id));
        Assert.Equal(40,await f.Sql.ExecuteScalarAsync<decimal>("SELECT (records->'receipts'->0->>'amount')::numeric FROM document_deletion_evidence WHERE document_id=@id",new{id}));
        loan=await loans.GetAsync(loanId);
        Assert.Null(loan.ContractId);Assert.Single(loan.Returns);
        Assert.False((await f.Preview("loan",loanId,loan.Version)).Allowed);
        await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM loan_returns WHERE loan_id=@loanId",new{loanId}));
        await ConfirmSpecial(f,"loan",new(loanId,loan.Version),"重复借用记录");
        await Assert.ThrowsAsync<RuleViolation>(()=>loans.GetAsync(loanId));
        Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT jsonb_array_length(records->'loan_returns') FROM document_deletion_evidence WHERE document_id=@loanId",new{loanId}));
    });

    [PostgreSqlFact]
    public Task Deleting_an_order_with_a_contract_hides_the_order_but_keeps_the_contract() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var order=await f.Order(true);
        var contract=await f.Contract(order);
        await ConfirmSpecial(f,"order",new(order.Id,order.Version),"重复订单");
        Assert.Empty((await f.Sales.PageAsync(new(){Search=order.Number},true)).Items);
        Assert.Null(await f.Contracts.SourceOrderLinkAsync(order.Id));
        Assert.Equal(contract.Number,(await f.Contracts.GetAsync(contract.Id)).Number);
        Assert.False(Assert.Single(await f.Workspace.PreviewDeleteAsync("order",[new(order.Id,order.Version+1)],true)).Allowed);
        await f.Delete("contract",contract.Id,contract.Version);
    });

    [PostgreSqlFact]
    public Task Draft_with_signed_attachment_requires_reason_searchable_by_authorized_auditor() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var contract=await f.Contract(await f.Order(true));
        var files=new AttachmentService(new FixedUser(f.User),f.Db);
        await files.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"签署件","",true,true),
            "signed.pdf",new MemoryStream("%PDF-1.7 test"u8.ToArray()));
        contract=await f.Contracts.GetAsync(contract.Id);
        var item=new DeleteItem(contract.Id,contract.Version);
        Assert.False((await f.Preview("contract",item.Id,item.Version)).Allowed);
        var preview=Assert.Single(await f.Workspace.PreviewDeleteAsync("contract",[item],true));
        Assert.True(preview.Allowed);
        Assert.True(preview.AdminDelete);
        await Assert.ThrowsAsync<RuleViolation>(()=>ConfirmSpecial(f,"contract",item,"  "));
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.DeleteAsync("contract",[item],new Dictionary<Guid,string>{{item.Id,"delete"}},"已核对",true));
        const string reason="重复录入，请保留另一份合同";
        await ConfirmSpecial(f,"contract",item,reason);
        var query=new ListQuery{Search=contract.Number};
        async Task<AuditEntry> Read()=>Assert.Single((await f.Workspace.AuditPageAsync(query)).Items,r=>r.Action=="contract.delete");
        var row=await Read();
        Assert.True(row.SpecialDelete);Assert.Equal(contract.Number,row.DocumentNumber);Assert.Equal("draft",row.PreviousStatus);
        Assert.Equal(reason,row.DeletionReason);
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(row).TryGetProperty("DeletionReason",out _));
        await DocumentPrintTests.Strip(f.Workspace,DeleteKinds.SpecialDeletePermission);
        Assert.Null((await Read()).DeletionReason);
    });

    [PostgreSqlFact]
    public Task Deleting_a_copied_quotation_keeps_its_copy_and_source_history() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var draft=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
        await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var quote=await f.Sales.QuoteAsync(draft.Id);
        await f.Sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid()),"issue");quote=await f.Sales.QuoteAsync(draft.Id);
        var item=new DeleteItem(quote.Id,quote.Version);
        var copy=await f.Sales.QuoteAsync(await f.Sales.CopyAsync(new("quotation",quote.Id,quote.Version,Guid.NewGuid())));
        Assert.False((await f.Preview("quotation",quote.Id,quote.Version)).Allowed);
        Assert.True(Assert.Single(await f.Workspace.PreviewDeleteAsync("quotation",[item],true)).AdminDelete);
        await ConfirmSpecial(f,"quotation",item,"重复报价");
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.QuoteAsync(quote.Id));
        Assert.Equal(copy.Id,(await f.Sales.QuoteAsync(copy.Id)).Id);
        await f.Delete("quotation",copy.Id,copy.Version);
        Assert.Equal(quote.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT (records->'commercial_copy_sources'->0->>'source_id')::uuid FROM document_deletion_evidence WHERE document_id=@Id",new{copy.Id}));
    });

    [PostgreSqlFact]
    public Task Partially_corrected_shipment_can_be_deleted_and_all_lines_reopen() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=2,UnitPrice=100},new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
        await f.Sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
        var order=await f.Sales.OrderAsync(draft.Id);
        await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await f.Sales.OrderAsync(order.Id);
        var ship=new ShipmentService(new FixedUser(f.User),f.Db);
        var shipment=new ShipmentDraft{OrderId=order.Id,Recipient=order.Recipient,Phone=order.Phone,Address=order.ShippingAddress,
            Lines=order.Lines.Select(l=>new ShipmentLineDraft{OrderItemId=l.Id,Quantity=l.Quantity}).ToList()};
        await ship.SaveAsync(shipment,Guid.NewGuid());var s=await ship.GetAsync(shipment.Id);
        await ship.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await ship.GetAsync(s.Id);
        await ship.CorrectAsync(new(s.Id,s.Version,Guid.NewGuid(),"第一项未发货",true,new(){{s.Lines[0].Id,2}}));s=await ship.GetAsync(s.Id);
        Assert.True(Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment",[new(s.Id,s.Version)],true)).AdminDelete);
        Assert.False((await f.Preview("shipment",s.Id,s.Version)).Allowed);
        await ConfirmSpecial(f,"shipment",new(s.Id,s.Version),"部分冲正后核实整单误录");
        Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT jsonb_array_length(records->'correctionItems') FROM document_deletion_evidence WHERE document_id=@Id",new{s.Id}));
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments WHERE id=@Id",new{s.Id}));
        Assert.All((await ship.ProgressAsync(order.Id)).Lines,line=>Assert.Equal(0,line.ShippedQuantity));
    });

    [PostgreSqlFact]
    public Task Order_deletion_archives_active_and_reversed_service_completions() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var device=await f.Workspace.ProductAsync(f.Product);
        var product=new Product{CategoryId=device.CategoryId,Code="LAB",Name="校准",Kind=ProductKinds.Service,Unit="人天"};
        await f.Workspace.SaveProductAsync(product);await f.Workspace.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);
        var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=product.Id,Quantity=2,UnitPrice=100}]};
        await f.Sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await f.Sales.OrderAsync(draft.Id);
        await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await f.Sales.OrderAsync(order.Id);
        var service=new ServiceCompletionService(new FixedUser(f.User),f.Db);
        await service.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid(),order.Lines[0].Id,1,BusinessDate.Today,"误登记"));
        order=await f.Sales.OrderAsync(order.Id);
        var preview=Assert.Single(await f.Workspace.PreviewDeleteAsync("order",[new(order.Id,order.Version)],true));
        Assert.True(preview.AdminDelete);
        var completion=Assert.Single(await service.HistoryAsync(order.Id));
        await service.ReverseAsync(new(order.Id,order.Version,Guid.NewGuid(),completion.Id,"撤销误登记"));order=await f.Sales.OrderAsync(order.Id);
        await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM service_completion_reversals WHERE completion_id=@Id",new{completion.Id}));
        await service.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid(),order.Lines[0].Id,1,BusinessDate.Today,"另一次登记"));
        order=await f.Sales.OrderAsync(order.Id);
        await ConfirmSpecial(f,"order",new(order.Id,order.Version),"重复服务单");
        Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT jsonb_array_length(records->'service_completions') FROM document_deletion_evidence WHERE document_id=@Id AND evidence_kind='service'",new{order.Id}));
        Assert.Equal(completion.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT (records->'service_completion_reversals'->0->>'completion_id')::uuid FROM document_deletion_evidence WHERE document_id=@Id AND evidence_kind='service'",new{order.Id}));
        await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM document_deletion_evidence WHERE document_id=@Id",new{order.Id}));
    });

    [PostgreSqlFact]
    public Task Received_and_returned_shipment_is_audited_and_removed_only_after_confirmation() => DbUpMigrationTests.InDatabase(async cs=>{
        await using var f=await Setup(cs);
        var order=await f.Order(true);
        var user=new FixedUser(f.User);
        var ship=new ShipmentService(user,f.Db);
        var draft=new ShipmentDraft{OrderId=order.Id,Recipient=order.Recipient,Phone=order.Phone,Address=order.ShippingAddress,
            Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=1}]};
        await ship.SaveAsync(draft,Guid.NewGuid());var s=await ship.GetAsync(draft.Id);
        await ship.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await ship.GetAsync(s.Id);
        var file=await new AttachmentService(user,f.Db).UploadAsync(new(new("shipment",s.Id),s.Version,Guid.NewGuid(),"签字回单","",false,true),
            "signed.pdf",new MemoryStream("%PDF-1.7 shipment receipt"u8.ToArray()));
        s=await ship.GetAsync(s.Id);
        await ship.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"张工",file),"receive");s=await ship.GetAsync(s.Id);
        await new FulfillmentExceptionService(user,f.Db).ReturnAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"现场退回",new(){{s.Lines[0].Id,1}}));
        s=await ship.GetAsync(s.Id);
        await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("DELETE FROM shipment_returns WHERE shipment_id=@Id",new{s.Id}));
        var item=new DeleteItem(s.Id,s.Version);
        Assert.False((await f.Preview("shipment",s.Id,s.Version)).Allowed);
        Assert.True(Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment",[item],true)).AdminDelete);
        await Assert.ThrowsAsync<RuleViolation>(()=>ConfirmSpecial(f,"shipment",item," "));
        await Assert.ThrowsAsync<RuleViolation>(()=>ConfirmSpecial(f,"shipment",new(s.Id,s.Version-1),"过时的请求"));
        await ConfirmSpecial(f,"shipment",item,"重复发货记录");
        await Assert.ThrowsAsync<RuleViolation>(()=>ship.GetAsync(s.Id));
        Assert.Equal(0,Assert.Single((await ship.ProgressAsync(order.Id)).Lines).ShippedQuantity);
        var row=Assert.Single((await f.Workspace.AuditPageAsync(new(){Search=s.Number})).Items,r=>r.Action=="shipment.delete");
        Assert.True(row.SpecialDelete);Assert.Equal("received",row.PreviousStatus);Assert.Equal("重复发货记录",row.DeletionReason);
        Assert.True(await f.Sql.ExecuteScalarAsync<bool>("""
            SELECT jsonb_array_length(records->'shipment_returns')=1 AND jsonb_array_length(records->'receipts')=1
                AND jsonb_array_length(records->'attachments')=1 AND records->'shipment'->>'number'=@Number
            FROM document_deletion_evidence WHERE document_id=@Id AND evidence_kind='shipment'
            """,new{s.Id,s.Number}));
    });
}
