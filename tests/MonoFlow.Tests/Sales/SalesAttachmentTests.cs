using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SalesAttachmentTests
{
    [PostgreSqlFact]
    public Task Quotation_versions_order_files_and_permissions_preserve_business_state() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var db = new Database(cs); await db.MigrateAsync(); await db.BootstrapAsync("admin", "管理员", "long-test-password");
        await using var sql = new NpgsqlConnection(cs); await sql.OpenAsync();
        var id = await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");
        var current = new FixedUser(id); var ws = new WorkspaceService(current, db); var sales = new SalesService(current, db); var files = new AttachmentService(current, db);
        var role = new RoleInfo { Name = "销售附件测试", Grants = PermissionCatalog.All.Where(p => p.Code.StartsWith("quotation.") || p.Code.StartsWith("order.")).Select(p => new Grant(p.Code, DataScope.All)).ToList() }; await ws.SaveRoleAsync(role);
        var user = (await ws.UsersAsync()).Single(); await ws.SaveUserAsync(new() { Id = id, Login = user.Login, Name = user.Name, Version = user.Version, Roles = user.Roles.Append(role.Id).ToArray() });
        var category = new Category { Name = "附件测试" }; await ws.SaveCategoryAsync(category);
        var customer = new Customer { Code = "C-ATT", Name = "附件客户", Addresses = [new() { Label = "工厂", Line = "测试地址", Recipient = "张工", DefaultShipping = true }] }; await ws.SaveCustomerAsync(customer);
        var product = new Product { Code = "P-ATT", Name = "型号", CategoryId = category.Id }; await ws.SaveProductAsync(product); await ws.SetDefaultSkuPricesAsync(product.Id, 1, [new() { Minimum = 1, UnitPrice = 100 }]);
        var draft = new QuoteDraft { CustomerId = customer.Id, Lines = [new() { ProductId = product.Id, Quantity = 2, UnitPrice = 100, DeliveryDate = BusinessDate.Today.AddDays(7) }] };
        await sales.SaveQuoteAsync(draft, Guid.NewGuid()); var q = await sales.QuoteAsync(draft.Id); var firstVersion = q.VersionId; var number = q.Number;
        var bytes = AttachmentTests.Office("docx"); const string sensitive = "PRIVATE_ATTACHMENT_PRICE_98765";
        Task<Guid> Upload(AttachmentUpload command) => files.UploadAsync(command, sensitive + ".docx", new MemoryStream(bytes));
        var upload = new AttachmentUpload(new("quotation", q.Id, q.VersionId), q.Version, Guid.NewGuid(), "询价资料", sensitive, false, false);
        var file = await Upload(upload); Assert.Equal(file, await Upload(upload));
        var loaded = await files.DownloadAsync(file); Assert.Equal(bytes, loaded.Data); Assert.True(loaded.ContainsPrices); Assert.Equal(firstVersion, loaded.QuotationVersionId);
        q = await sales.QuoteAsync(q.Id); Assert.Equal(200, q.Gross); Assert.Equal("draft", q.Status); Assert.Equal(number, q.Number);
        await Assert.ThrowsAsync<RuleViolation>(() => Upload(upload with { Key = Guid.NewGuid() }));
        Assert.Single(await files.ListAsync(new("quotation", q.Id)));
        // Draft save keeps version ID and its attached files, even though the snapshot row is replaced.
        draft.Version = q.Version; draft.Terms = "更新报价条款"; await sales.SaveQuoteAsync(draft, Guid.NewGuid()); q = await sales.QuoteAsync(q.Id);
        Assert.Equal(firstVersion, q.VersionId); Assert.Equal(bytes, (await files.DownloadAsync(file)).Data);
        await sales.ActAsync(new(q.Id, q.Version, Guid.NewGuid()), "issue"); q = await sales.QuoteAsync(q.Id);
        await sales.ActAsync(new(q.Id, q.Version, Guid.NewGuid(), "客户接受"), "accept"); q = await sales.QuoteAsync(q.Id);
        var confirmedFile = await Upload(new(new("quotation", q.Id, q.VersionId), q.Version, Guid.NewGuid(), "报价确认", sensitive, false, false)); q = await sales.QuoteAsync(q.Id);
        await Assert.ThrowsAsync<RuleViolation>(() => files.RemoveAsync(new(confirmedFile, q.Version, Guid.NewGuid(), "不允许移除已接受报价原件")));
        var orderId = await sales.ConvertAsync(new(q.Id, q.Version, Guid.NewGuid(), BusinessDate.Today, BusinessDate.Today.AddDays(7))); q = await sales.QuoteAsync(q.Id);
        Assert.Empty(await files.ListAsync(new("order", orderId))); // No implicit sharing/copy across documents.
        await sales.ActAsync(new(q.Id, q.Version, Guid.NewGuid()), "revise"); q = await sales.QuoteAsync(q.Id);
        Assert.Empty(await files.ListAsync(new("quotation", q.Id))); Assert.Equal(2, (await files.ListAsync(new("quotation", q.Id, firstVersion))).Count);
        await Assert.ThrowsAsync<RuleViolation>(() => Upload(new(new("quotation", q.Id, firstVersion), q.Version, Guid.NewGuid(), "询价资料", "", false, false)));
        await Assert.ThrowsAsync<RuleViolation>(() => files.RemoveAsync(new(file, q.Version, Guid.NewGuid(), "历史不可移除")));
        await Assert.ThrowsAsync<RuleViolation>(() => files.ListAsync(new("quotation", q.Id, Guid.NewGuid())));
        var order = await sales.OrderAsync(orderId);
        var orderFile = await Upload(new(new("order", orderId), order.Version, Guid.NewGuid(), "客户采购单", sensitive, false, false)); order = await sales.OrderAsync(orderId);
        Assert.Equal("draft", order.Status); Assert.Equal(200, order.Gross); Assert.Equal(bytes, (await files.DownloadAsync(orderFile)).Data);
        await sales.ConfirmAsync(new(orderId, order.Version, Guid.NewGuid())); order = await sales.OrderAsync(orderId);
        await Upload(new(new("order", orderId), order.Version, Guid.NewGuid(), "订单确认函", "确认件", true, false)); order = await sales.OrderAsync(orderId);
        Assert.Equal("confirmed", order.Status); Assert.Equal(200, order.Gross);
        await Assert.ThrowsAsync<RuleViolation>(() => files.ListAsync(new("order", orderId, firstVersion)));
        var readerRole = new RoleInfo { Name = "无金额附件读者", Grants = [new("order.view", DataScope.All), new("order.attachment.read", DataScope.All), new("quotation.view", DataScope.All), new("quotation.attachment.read", DataScope.All)] }; await ws.SaveRoleAsync(readerRole);
        var reader = new UserEdit { Login = "attachments", Name = "附件读者", Password = "long-test-password", Roles = [readerRole.Id] }; await ws.SaveUserAsync(reader);
        var restricted = new AttachmentService(new FixedUser(reader.Id), db);
        await Assert.ThrowsAsync<RuleViolation>(() => restricted.ListAsync(new("order", orderId)));
        await Assert.ThrowsAsync<RuleViolation>(() => restricted.DownloadAsync(orderFile));
        await Assert.ThrowsAsync<RuleViolation>(() => restricted.DownloadAsync(file));
        readerRole = (await ws.RolesAsync()).Single(r => r.Id == readerRole.Id); readerRole.Grants.Add(new("order.amount.read", DataScope.All)); await ws.SaveRoleAsync(readerRole);
        Assert.Equal(bytes, (await restricted.DownloadAsync(orderFile)).Data);
        await Assert.ThrowsAsync<RuleViolation>(() => restricted.UploadAsync(new(new("order", orderId), order.Version, Guid.NewGuid(), "其他", "", true, false), "a.docx", new MemoryStream(bytes)));
        // Price permission and attachment permission cannot widen the document's data scope.
        readerRole = (await ws.RolesAsync()).Single(r => r.Id == readerRole.Id); readerRole.Grants.RemoveAll(g => g.Permission == "order.view"); readerRole.Grants.Add(new("order.view", DataScope.Owner)); await ws.SaveRoleAsync(readerRole);
        await Assert.ThrowsAsync<RuleViolation>(() => restricted.DownloadAsync(orderFile));
        var remove = new AttachmentRemoval(orderFile, order.Version, Guid.NewGuid(), sensitive); await files.RemoveAsync(remove); await files.RemoveAsync(remove);
        await Assert.ThrowsAsync<RuleViolation>(() => files.DownloadAsync(orderFile));
        Assert.DoesNotContain(await files.ListAsync(new("order",orderId)), f=>f.Id==orderFile);
        Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE id=@orderFile",new{orderFile}));
        await Assert.ThrowsAsync<RuleViolation>(()=>restricted.RemoveAsync(remove));
        await Assert.ThrowsAsync<RuleViolation>(()=>files.RemoveAsync(remove with{Key=Guid.NewGuid()}));
        Assert.All(await ws.AuditAsync(), e => Assert.DoesNotContain(sensitive, e.Details));
        var cancelled = new OrderDraft { CustomerId = customer.Id, Lines = [new() { ProductId = product.Id, Quantity = 1, UnitPrice = 100, DeliveryDate = BusinessDate.Today.AddDays(7) }] };
        await sales.SaveDirectOrderAsync(cancelled, Guid.NewGuid());
        await sales.EndOrderAsync(new(cancelled.Id,1,Guid.NewGuid(),"取消采购"),"cancel");
        await Assert.ThrowsAsync<RuleViolation>(() => Upload(new(new("order", cancelled.Id), 1, Guid.NewGuid(), "客户采购单", "", true, false)));
    });
}
