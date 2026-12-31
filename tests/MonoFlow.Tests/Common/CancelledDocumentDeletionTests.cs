using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class CancelledDocumentDeletionTests
{
    [PostgreSqlFact]
    public Task Confirmed_order_deletion_names_cancel_first_and_allows_after_cancel() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var order = await f.Order(confirm: true);
        var blocked = await f.Preview("order", order.Id, order.Version);
        Assert.False(blocked.Allowed);
        Assert.Contains("先取消订单", blocked.Reason);
        Assert.DoesNotContain("详情页", blocked.Reason);
        var cancelled = await f.Cancel(order);
        var allowed = await f.Preview("order", cancelled.Id, cancelled.Version);
        Assert.True(allowed.Allowed, allowed.Reason);
    });

    [PostgreSqlFact]
    public Task Cancelled_contract_then_order_can_be_deleted_with_audit_and_numbers_retained() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var order = await f.Order(confirm: true);
        var contract = await f.Contract(order);
        await f.Contracts.ActAsync(new(contract.Id, contract.Version, Guid.NewGuid()), "approve");
        contract = await f.Contracts.GetAsync(contract.Id);
        await f.Contracts.CancelAsync(new(contract.Id, contract.Version, Guid.NewGuid(), "采购取消"));
        contract = await f.Contracts.GetAsync(contract.Id);
        order = await f.Cancel(order);

        await Assert.ThrowsAsync<PostgresException>(() => f.Sql.ExecuteAsync("DELETE FROM order_confirmation_snapshots WHERE order_id=@Id", order));
        await Assert.ThrowsAsync<PostgresException>(() => f.Sql.ExecuteAsync("UPDATE order_confirmation_snapshots SET order_id=order_id WHERE order_id=@Id", order));

        var blocked = await f.Preview("order", order.Id, order.Version);
        Assert.False(blocked.Allowed);
        Assert.Contains("先单独删除", blocked.Reason);
        Assert.Equal($"/contracts/{contract.Id}", blocked.RelatedUrl);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("order", [new(order.Id, order.Version)]));
        Assert.False((await f.Preview("contract", contract.Id, contract.Version - 1)).Allowed);

        // 看不到合同的用户仍能获得阻止原因，但不能获得合同入口。
        var role = new RoleInfo { Name = "仅清理订单", Grants = [new("order.view", DataScope.All), new("order.delete", DataScope.All)] };
        await f.Workspace.SaveRoleAsync(role);
        var user = new UserEdit { Login = "cleanup", Name = "清理人员", Password = "long-test-password", Roles = [role.Id] };
        await f.Workspace.SaveUserAsync(user);
        var limited = new WorkspaceService(new FixedUser(user.Id), f.Db);
        Assert.Null(Assert.Single(await limited.PreviewDeleteAsync("order", [new(order.Id, order.Version)])).RelatedUrl);

        await f.Delete("contract", contract.Id, contract.Version);
        await f.Delete("order", order.Id, order.Version);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contract_versions WHERE contract_id=@Id", contract));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM order_confirmation_snapshots WHERE order_id=@Id", order));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_flow_instances WHERE document_id=ANY(@ids)", new { ids = new[] { order.Id, contract.Id } }));
        Assert.Equal(2, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_number_allocations WHERE document_id=ANY(@ids)", new { ids = new[] { order.Id, contract.Id } }));
        Assert.Equal(2, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action IN ('order.delete','contract.delete') AND details::jsonb->>'status'='cancelled'"));
        Assert.Equal(2, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action IN ('order.cancel','contract.cancel')"));

        var draft = await f.Cancel(await f.Order());
        await f.Delete("order", draft.Id, draft.Version);
    });

    [PostgreSqlFact]
    public Task Cancelled_order_keeps_delivery_history_and_rechecks_collaboration_before_atomic_delete() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var order = await f.Order(confirm: true);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var draft = new ShipmentDraft { OrderId = order.Id, Recipient = order.Recipient, Address = order.ShippingAddress, Lines = [new() { OrderItemId = order.Lines[0].Id, Quantity = 1 }] };
        await shipments.SaveAsync(draft, Guid.NewGuid());
        var shipment = await shipments.GetAsync(draft.Id);
        await shipments.ActAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today, "未发货，取消"), "cancel");
        order = await f.Cancel(order);
        Assert.False((await f.Preview("order", order.Id, order.Version)).Allowed);

        var disposable = await f.Cancel(await f.Order());
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("order", [new(disposable.Id, disposable.Version), new(order.Id, order.Version)]));
        Assert.Equal("cancelled", (await f.Sales.OrderAsync(disposable.Id)).Status);
        Assert.True((await f.Preview("order", disposable.Id, disposable.Version)).Allowed);
        await f.Sql.ExecuteAsync("INSERT INTO work_items(id,company_id,order_id,assignee_id,created_by,title) VALUES(@work,@CompanyId,@Id,@actor,@actor,'待核对事项')", new { work = Guid.NewGuid(), disposable.CompanyId, disposable.Id, actor = f.User });
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("order", [new(disposable.Id, disposable.Version)]));
        Assert.Contains("未结束", (await f.Preview("order", disposable.Id, disposable.Version)).Reason);
    });

    [PostgreSqlFact]
    public Task Cancelled_contract_keeps_signature_history_and_signed_attachments() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var order = await f.Order(confirm: true);
        var contract = await f.Contract(order);
        await f.Contracts.CancelAsync(new(contract.Id, contract.Version, Guid.NewGuid(), "取消"));
        contract = await f.Contracts.GetAsync(contract.Id);
        // 模拟历史数据中已取消但曾签署的合同，不能仅凭当前状态放行。
        await f.Sql.ExecuteAsync("UPDATE contract_versions SET signed_date=@date WHERE contract_id=@Id", new { contract.Id, date = BusinessDate.Today });
        Assert.Contains("签署", (await f.Preview("contract", contract.Id, contract.Version)).Reason);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("contract", [new(contract.Id, contract.Version)]));
        await f.Sql.ExecuteAsync("UPDATE contract_versions SET signed_date=NULL WHERE contract_id=@Id", contract);
        Assert.True((await f.Preview("contract", contract.Id, contract.Version)).Allowed);
        await f.Sql.ExecuteAsync("INSERT INTO document_comments(id,company_id,contract_id,author_id,body) VALUES(@comment,@CompanyId,@Id,@actor,'合同核对记录')", new { comment = Guid.NewGuid(), contract.CompanyId, contract.Id, actor = f.User });
        await f.Delete("contract", contract.Id, contract.Version);

        var another = await f.Contract(await f.Order(confirm: true));
        var attachments = new AttachmentService(new FixedUser(f.User), f.Db);
        await attachments.UploadAsync(new(new("contract", another.Id, another.VersionId), another.Version, Guid.NewGuid(), "签署件", "已签原件", true, true), "signed.pdf", new MemoryStream("%PDF-1.7\n%%EOF"u8.ToArray()));
        another = await f.Contracts.GetAsync(another.Id);
        await f.Contracts.CancelAsync(new(another.Id, another.Version, Guid.NewGuid(), "取消"));
        another = await f.Contracts.GetAsync(another.Id);
        Assert.Contains("签署件", (await f.Preview("contract", another.Id, another.Version)).Reason);
    });

    [PostgreSqlFact]
    public Task Cancelled_documents_cleanup_owned_files_outputs_and_finished_collaboration() => VerifyOwnedCleanup(cancelled: true);

    [PostgreSqlFact]
    public Task Draft_contract_cleans_owned_files_outputs_and_finished_collaboration() => VerifyOwnedCleanup(cancelled: false);

    private static Task VerifyOwnedCleanup(bool cancelled) => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var user = new FixedUser(f.User);
        await new SigningPartyService(user, f.Db).SaveAsync(new() { Label="测试主体", Default=true, Profile=new() { Name="测试公司", Signer="负责人" } }, Guid.NewGuid());
        var order = await f.Order(confirm: true);
        var contract = await f.Contract(order);
        var renderer = new OfficeTemplateRenderer();
        var templates = new TemplateService(user, f.Db, new OfficeTemplateInspector(), new UnusedAnalyzer());
        var template = await DocumentPrintTests.Publish(templates, new TemplateTrialService(user, f.Db, renderer), "contract", "docx");
        var print = new DocumentPrintService(user, f.Db, renderer);
        var output = await print.GenerateAsync(new(new("contract", contract.Id, contract.Revision), contract.Version, template.PublishedId!.Value, Guid.NewGuid()));
        await f.Contracts.UseOutputAsync(new(contract.Id, contract.Version, output, Guid.NewGuid()));
        contract = await f.Contracts.GetAsync(contract.Id);
        var attachments = new AttachmentService(user, f.Db);
        var file = await attachments.UploadAsync(new(new("contract", contract.Id, contract.VersionId), contract.Version, Guid.NewGuid(), "合同正文", "草稿正文", true, true), "body.pdf", new MemoryStream("%PDF-1.7\n%%EOF"u8.ToArray()));
        contract = await f.Contracts.GetAsync(contract.Id);
        // Removed attachments are physically unlinked and audited separately; only remaining attachments belong in deletion preview.
        var removedFile=file;var removedCarrier=await f.Sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM document_attachments WHERE id=@file",new{file});
        await attachments.RemoveAsync(new(file, contract.Version, Guid.NewGuid(), "使用生成正文"));
        contract = await f.Contracts.GetAsync(contract.Id);
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE id=@file",new{file}));
        Assert.Contains(removedFile.ToString(),await f.Sql.ExecuteScalarAsync<string>("SELECT details FROM audit_log WHERE action='contract.attachment.remove' AND resource_id=@Id",new{contract.Id}));
        file=await attachments.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"其他","仍随单据保留",true,true),"remaining.pdf",new MemoryStream("%PDF-1.7\nremaining\n%%EOF"u8.ToArray()));
        contract=await f.Contracts.GetAsync(contract.Id);
        if (cancelled) await f.Contracts.CancelAsync(new(contract.Id, contract.Version, Guid.NewGuid(), "取消"));
        contract = await f.Contracts.GetAsync(contract.Id);

        var comment = Guid.NewGuid(); var work = Guid.NewGuid();
        await f.Sql.ExecuteAsync("""
            INSERT INTO document_comments(id,company_id,contract_id,author_id,body) VALUES(@comment,@CompanyId,@Id,@actor,'已结束的备注');
            INSERT INTO document_comment_revisions(company_id,comment_id,version,body) VALUES(@CompanyId,@comment,1,'原备注');
            INSERT INTO work_items(id,company_id,contract_id,assignee_id,created_by,title,status,result,ended_at,ended_by)
                VALUES(@work,@CompanyId,@Id,@actor,@actor,'合同核对','completed','已核对',now(),@actor);
            """, new { comment, work, contract.CompanyId, contract.Id, actor=f.User });
        await Assert.ThrowsAsync<PostgresException>(() => f.Sql.ExecuteAsync("DELETE FROM document_comment_revisions WHERE comment_id=@comment", new { comment }));
        var carrier = await f.Sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM document_attachments WHERE id=@file", new { file });
        var preview = await f.Preview("contract", contract.Id, contract.Version);
        Assert.True(preview.Allowed, preview.Reason);
        Assert.Contains("附件 1 项", preview.Explanation);
        Assert.DoesNotContain("附件 2 项",preview.Explanation);
        Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM stored_files WHERE id=@removedCarrier",new{removedCarrier}));
        Assert.Contains("生成文件 1 项", preview.Explanation);
        Assert.Contains("已结束待办 1 项", preview.Explanation);
        await f.Delete("contract", contract.Id, contract.Version);
        order = await f.Cancel(order);
        await f.Delete("order", order.Id, order.Version);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_comment_revisions WHERE comment_id=@comment", new { comment }));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_outputs WHERE id=@output", new { output }));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE id=@file", new { file }));
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM stored_files WHERE id=@carrier", new { carrier }));
        await Assert.ThrowsAsync<RuleViolation>(() => print.DownloadAsync(output, false));
        await Assert.ThrowsAsync<RuleViolation>(() => attachments.DownloadAsync(file, false));
        Assert.Contains(file.ToString(), await f.Sql.ExecuteScalarAsync<string>("SELECT details FROM audit_log WHERE action='contract.delete' AND resource_id=@Id", contract));
        var actor = await f.Workspace.MeAsync();
        Assert.False(await f.Db.RunAsync(db => AttachmentService.HistoryAvailableWithinAsync(db, actor, file)));
        var historicalOutput = await f.Db.RunAsync(db => db.DeletedDocumentSourceAsync(actor.CompanyId, "output", output));
        Assert.NotNull(historicalOutput);
        Assert.Equal(contract.Id, historicalOutput.Id);
        historicalOutput.RequireRead(actor, "contract.print");
        Assert.Null(await f.Db.RunAsync(db => db.DeletedDocumentSourceAsync(Guid.NewGuid(), "output", output)));
        await Assert.ThrowsAsync<RuleViolation>(() => f.Db.RunAsync(db => AttachmentService.HistoryAvailableWithinAsync(db, actor with { Grants=actor.Grants.Where(g=>g.Permission!="contract.attachment.read").ToArray() }, file)));
    });

    [PostgreSqlFact]
    public Task Draft_quotation_cleanup_rechecks_running_outputs_and_retains_history_access() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var user = new FixedUser(f.User);
        await new SigningPartyService(user, f.Db).SaveAsync(new() { Label="测试主体", Default=true, Profile=new() { Name="测试公司", Signer="负责人" } }, Guid.NewGuid());
        var draft = new QuoteDraft { CustomerId=f.Customer, Lines=[new() { ProductId=f.Product, Quantity=1, UnitPrice=100 }] };
        await f.Sales.SaveQuoteAsync(draft, Guid.NewGuid());
        var quote = await f.Sales.QuoteAsync(draft.Id);
        var renderer = new OfficeTemplateRenderer();
        var templates = new TemplateService(user, f.Db, new OfficeTemplateInspector(), new UnusedAnalyzer());
        var template = await DocumentPrintTests.Publish(templates, new TemplateTrialService(user, f.Db, renderer), "quotation", "docx");
        var print = new DocumentPrintService(user, f.Db, renderer);
        var output = await print.GenerateAsync(new(new("quotation", quote.Id, quote.Revision), quote.Version, template.PublishedId!.Value, Guid.NewGuid()));
        Assert.True((await f.Preview("quotation", quote.Id, quote.Version)).Allowed);
        // A new in-flight output after preview must stop the commit, without deleting any files.
        await f.Sql.ExecuteAsync("UPDATE document_outputs SET state='running',office_file_id=NULL,pdf_file_id=NULL,deadline=now()+interval '5 minutes' WHERE id=@output", new { output });
        Assert.Contains("仍在生成", (await f.Preview("quotation", quote.Id, quote.Version)).Reason);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("quotation", [new(quote.Id, quote.Version)]));
        await f.Sql.ExecuteAsync("UPDATE document_outputs SET state='failed' WHERE id=@output", new { output });
        await f.Delete("quotation", quote.Id, quote.Version);
        var actor = await f.Workspace.MeAsync();
        var historical = await f.Db.RunAsync(db => db.DeletedDocumentSourceAsync(actor.CompanyId, "output", output));
        Assert.NotNull(historical);
        Assert.Equal("quotation", historical.Kind);
        historical.RequireRead(actor, "quotation.print");
        Assert.Throws<RuleViolation>(() => historical.RequireRead(actor with { Grants=actor.Grants.Where(g=>g.Permission!="quotation.view").ToArray() }));
        await Assert.ThrowsAsync<RuleViolation>(() => print.DownloadAsync(output, false));
        // An edit prepared against the deleted version must not recreate the quotation.
        draft.Version=quote.Version;
        await Assert.ThrowsAsync<RuleViolation>(() => f.Sales.SaveQuoteAsync(draft, Guid.NewGuid()));
    });

    sealed class UnusedAnalyzer : ITemplateAnalyzer
    {
        public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot snapshot, CancellationToken token) => Task.FromResult(new TemplateAnalysisResult(null));
    }

    [PostgreSqlFact]
    public Task Deleted_converted_order_keeps_quote_conversion_history_and_upgrade_is_repeatable() => DbUpMigrationTests.InPreviousDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        // 部署升级补列；新基线已有此列时再次执行也安全。
        await f.Sql.ExecuteAsync("ALTER TABLE quotations DROP COLUMN deleted_order_id; DELETE FROM schemaversions WHERE scriptname LIKE '%20261028_002_cancelled_document_deletion.sql'");
        await f.Db.MigrateAsync();
        await f.Db.MigrateAsync();
        var draft = new QuoteDraft { CustomerId = f.Customer, Lines = [new() { ProductId = f.Product, Quantity = 1, UnitPrice = 100 }] };
        await f.Sales.SaveQuoteAsync(draft, Guid.NewGuid());
        var quote = await f.Sales.QuoteAsync(draft.Id);
        await f.Sales.ActAsync(new(quote.Id, quote.Version, Guid.NewGuid()), "issue");
        quote = await f.Sales.QuoteAsync(quote.Id);
        var id = await f.Sales.AcceptAndConvertAsync(new(quote.Id, quote.Version, Guid.NewGuid(), "客户确认", BusinessDate.Today, null));
        var order = await f.Cancel(await f.Sales.OrderAsync(id));
        var before = await f.Sales.QuoteAsync(quote.Id);
        await f.Delete("order", order.Id, order.Version);
        quote = await f.Sales.QuoteAsync(quote.Id);
        Assert.Equal(order.Id, quote.OrderId);
        Assert.True(quote.OrderDeleted);
        Assert.Equal(before.Version + 1, quote.Version);
        var failure = await Assert.ThrowsAsync<RuleViolation>(() => f.Sales.ConvertAsync(new(quote.Id, quote.Version, Guid.NewGuid(), BusinessDate.Today, null)));
        Assert.Contains("复制为新报价", failure.Message);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
    });

    static async Task<Fixture> Setup(string cs)
    {
        var db = new Database(cs);
        await db.MigrateAsync();
        await db.BootstrapAsync("admin", "管理员", "long-test-password");
        var sql = new NpgsqlConnection(cs);
        await sql.OpenAsync();
        var user = await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");
        var current = new FixedUser(user);
        var workspace = new WorkspaceService(current, db);
        await DocumentPrintTests.GrantAll(workspace, user);
        var category = new Category { Name = "仪器" };
        await workspace.SaveCategoryAsync(category);
        var product = new Product { Code = "DELETE-P", Name = "检测仪", CategoryId = category.Id };
        await workspace.SaveProductAsync(product);
        await workspace.SetDefaultSkuPricesAsync(product.Id, 1, [new() { UnitPrice = 100 }]);
        var customer = new Customer { Code = "DELETE-C", Name = "测试客户", Addresses = [new() { Label = "工厂", Line = "上海路1号", Recipient = "王工", DefaultShipping = true }] };
        await workspace.SaveCustomerAsync(customer);
        return new(db, sql, workspace, new(current, db), new(current, db), user, customer.Id, product.Id);
    }

    sealed record Fixture(Database Db, NpgsqlConnection Sql, WorkspaceService Workspace, SalesService Sales, ContractService Contracts, Guid User, Guid Customer, Guid Product) : IAsyncDisposable
    {
        public async Task<SalesDocument> Order(bool confirm = false)
        {
            var draft = new OrderDraft { CustomerId = Customer, Lines = [new() { ProductId = Product, Quantity = 1, UnitPrice = 100, DeliveryDate = BusinessDate.Today }] };
            await Sales.SaveDirectOrderAsync(draft, Guid.NewGuid());
            var order = await Sales.OrderAsync(draft.Id);
            if (confirm) await Sales.ConfirmAsync(new(order.Id, order.Version, Guid.NewGuid()));
            return await Sales.OrderAsync(order.Id);
        }
        public async Task<Contract> Contract(SalesDocument order)
        {
            var draft = new ContractDraft { OrderId = order.Id, Title = "测试合同", Terms = "标准条款", Payments = [new() { Label = "全款", Amount = order.Gross!.Value }] };
            await Contracts.SaveAsync(draft, Guid.NewGuid());
            return await Contracts.GetAsync(draft.Id);
        }
        public async Task<SalesDocument> Cancel(SalesDocument order)
        {
            await Sales.EndOrderAsync(new(order.Id, order.Version, Guid.NewGuid(), "采购取消"), "cancel");
            return await Sales.OrderAsync(order.Id);
        }
        public async Task<DeletePreview> Preview(string kind, Guid id, long version) => Assert.Single(await Workspace.PreviewDeleteAsync(kind, [new(id, version)]));
        public async Task Delete(string kind, Guid id, long version)
        {
            Assert.True((await Preview(kind, id, version)).Allowed);
            Assert.Equal(1, await Workspace.DeleteAsync(kind, [new(id, version)]));
        }
        public async ValueTask DisposeAsync() { await Sql.DisposeAsync(); await Db.DisposeAsync(); }
    }
}
