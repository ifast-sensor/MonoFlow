using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Shipment_draft_created_by_agent_can_be_deleted_without_changing_posted_sibling() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var setup = await ShipmentSetup(f);
        var chat = await setup.Agent.CreateAsync();
        await setup.Agent.SendAsync(chat, Guid.NewGuid(), "准备发货草稿");
        var proposal = Assert.Single((await setup.Agent.GetAsync(chat)).Proposals);
        var id = await setup.Agent.ConfirmAsync(chat, proposal.Id, proposal.Hash);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var draft = await shipments.GetAsync(id);
        var sibling = new ShipmentDraft { OrderId = setup.Order.Id, Recipient = setup.Order.Recipient, Address = setup.Order.ShippingAddress, Phone = setup.Order.Phone,
            Lines = [new() { OrderItemId = setup.Order.Lines[0].Id, Quantity = 1 }] };
        await shipments.SaveAsync(sibling, Guid.NewGuid());
        var posted = await shipments.GetAsync(sibling.Id);
        await shipments.ActAsync(new(posted.Id, posted.Version, Guid.NewGuid(), BusinessDate.Today), "post");
        posted = await shipments.GetAsync(posted.Id);

        var preview = Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment", [new(id, draft.Version)]));
        Assert.True(preview.Allowed, preview.Reason);
        Assert.False(Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment", [new(posted.Id, posted.Version)])).Allowed);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("shipment", [new(id, draft.Version), new(posted.Id, posted.Version)]));
        Assert.Equal("draft", (await shipments.GetAsync(id)).Status);
        await f.Workspace.DeleteAsync("shipment", [new(id, draft.Version)]);

        Assert.Equal(posted.Number, (await shipments.GetAsync(posted.Id)).Number);
        Assert.Equal(1, (await shipments.ProgressAsync(setup.Order.Id)).Lines[0].ShippedQuantity);
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments WHERE order_id=@Id", setup.Order));
        Assert.Equal(draft.Number, await f.Sql.ExecuteScalarAsync<string>("SELECT number FROM document_number_allocations WHERE document_id=@id", new { id }));
        var history = await setup.Agent.GetAsync(chat);
        var receipt = Assert.Single(history.Proposals);
        Assert.Equal("confirmed", receipt.State);
        Assert.True(receipt.ResultUnavailable);
        Assert.Equal(id, receipt.ResultId);
    });

    [PostgreSqlFact]
    public Task Shipment_draft_cleanup_removes_owned_files_and_serials_and_rechecks_versions() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var user = new FixedUser(f.User);
        var shipments = new ShipmentService(user, f.Db);
        var sku = Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
        var input = new ShipmentDraft { SourceKind = "direct", Purpose = "sample", CustomerId = f.Customer, Recipient = "张工", Address = "现场",
            Lines = [new() { ProductId = f.Product, SpecificationId = sku.Id, Quantity = 1, Serials = ["DRAFT-SERIAL"] }] };
        await shipments.SaveAsync(input, Guid.NewGuid());
        var shipment = await shipments.GetAsync(input.Id);
        var originalVersion = shipment.Version;
        var attachments = new AttachmentService(user, f.Db);
        var file = await attachments.UploadAsync(new(new("shipment", shipment.Id), shipment.Version, Guid.NewGuid(), "其他", "备货说明", false, true),
            "draft.pdf", new MemoryStream("%PDF-1.7\n%%EOF"u8.ToArray()));
        shipment = await shipments.GetAsync(shipment.Id);
        await new SigningPartyService(user, f.Db).SaveAsync(new() { Label = "测试主体", Default = true, Profile = new() { Name = "测试公司" } }, Guid.NewGuid());
        var renderer = new ControlledOfficeRenderer();
        var templates = new TemplateService(user, f.Db, new OfficeTemplateInspector(), new ShipmentTemplateAnalyzer());
        var template = await DocumentPrintTests.Publish(templates, new TemplateTrialService(user, f.Db, renderer), "shipment", "xlsx");
        var print = new DocumentPrintService(user, f.Db, renderer);
        renderer.During = async () =>
        {
            var running = Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment", [new(shipment.Id, shipment.Version)]));
            Assert.Contains("文件仍在生成", running.Reason);
            await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("shipment", [new(shipment.Id, shipment.Version)]));
        };
        var output = await print.GenerateAsync(new(new("shipment", shipment.Id), shipment.Version, template.PublishedId!.Value, Guid.NewGuid()));
        renderer.During = null;
        var preview = Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment", [new(shipment.Id, shipment.Version)]));
        Assert.True(preview.Allowed, preview.Reason);
        Assert.Contains("附件 1 项", preview.Explanation);
        Assert.Contains("生成文件 1 项", preview.Explanation);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("shipment", [new(shipment.Id, originalVersion)]));

        var carrier = await f.Sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM document_attachments WHERE id=@file", new { file });
        await f.Workspace.DeleteAsync("shipment", [new(shipment.Id, shipment.Version)]);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipment_item_serials"));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipment_items WHERE shipment_id=@Id", shipment));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_outputs WHERE id=@output", new { output }));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE id=@file", new { file }));
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM stored_files WHERE id=@carrier", new { carrier }));
        await Assert.ThrowsAsync<RuleViolation>(() => print.DownloadAsync(output, false));
        await Assert.ThrowsAsync<RuleViolation>(() => attachments.DownloadAsync(file, false));
        var actor = await f.Workspace.MeAsync();
        var source = await f.Db.RunAsync(db => db.DeletedDocumentSourceAsync(actor.CompanyId, "output", output));
        Assert.NotNull(source);
        Assert.Equal("direct", source.SourceKind);
        source.RequireRead(actor, "shipment.print");
        Assert.Null(await f.Db.RunAsync(db => db.DeletedDocumentSourceAsync(Guid.NewGuid(), "output", output)));
        Assert.Throws<RuleViolation>(() => source.RequireRead(actor with { Grants = actor.Grants.Where(g => g.Permission != "shipment.view").ToArray() }));
    });

    [PostgreSqlFact]
    public Task Shipment_draft_deletion_keeps_receipts_and_actual_delivery_evidence_even_if_status_is_draft() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var user = new FixedUser(f.User);
        var shipments = new ShipmentService(user, f.Db);
        var sku = Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
        async Task<Shipment> SaveDraft()
        {
            var input = new ShipmentDraft { SourceKind = "direct", Purpose = "sample", CustomerId = f.Customer, Recipient = "张工", Address = "现场",
                Lines = [new() { ProductId = f.Product, SpecificationId = sku.Id, Quantity = 1 }] };
            await shipments.SaveAsync(input, Guid.NewGuid());
            return await shipments.GetAsync(input.Id);
        }
        var shipment = await SaveDraft();
        Assert.True(Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment", [new(shipment.Id, shipment.Version)])).Allowed);
        var attachments = new AttachmentService(user, f.Db);
        await attachments.UploadAsync(new(new("shipment", shipment.Id), shipment.Version, Guid.NewGuid(), "签字回单", "客户回单", false, true),
            "receipt.pdf", new MemoryStream("%PDF-1.7\n%%EOF"u8.ToArray()));
        shipment = await shipments.GetAsync(shipment.Id);
        var blocked = Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment", [new(shipment.Id, shipment.Version)]));
        Assert.False(blocked.Allowed);
        Assert.Contains("凭证", blocked.Reason);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("shipment", [new(shipment.Id, shipment.Version)]));
        Assert.Single(await attachments.ListAsync(new("shipment", shipment.Id)));
        // 历史数据状态异常时，也不能删除已经发生的履约记录。
        shipment = await SaveDraft();
        await shipments.ActAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today), "post");
        await f.Sql.ExecuteAsync("UPDATE shipments SET status='draft' WHERE id=@Id", shipment);
        shipment = await shipments.GetAsync(shipment.Id);
        Assert.Contains("实际发货", Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment", [new(shipment.Id, shipment.Version)])).Reason);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("shipment", [new(shipment.Id, shipment.Version)]));
        shipment = await SaveDraft();
        await shipments.ActAsync(new(shipment.Id, shipment.Version, Guid.NewGuid(), BusinessDate.Today, "不再发货"), "cancel");
        shipment = await shipments.GetAsync(shipment.Id);
        Assert.True(Assert.Single(await f.Workspace.PreviewDeleteAsync("shipment", [new(shipment.Id, shipment.Version)])).Allowed);
        await f.Workspace.DeleteAsync("shipment", [new(shipment.Id, shipment.Version)]);
    });

    [PostgreSqlFact]
    public Task Shipment_draft_agent_deletion_retains_receipt_and_rechecks_current_access() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var setup = await ShipmentSetup(f);
        var chat = await setup.Agent.CreateAsync();
        await setup.Agent.SendAsync(chat, Guid.NewGuid(), "准备发货草稿");
        var creation = Assert.Single((await setup.Agent.GetAsync(chat)).Proposals);
        var id = await setup.Agent.ConfirmAsync(chat, creation.Id, creation.Hash);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var shipment = await shipments.GetAsync(id);
        var deletion = await PrepareSequence(f, ("search_shipments", new { search = shipment.Number, page = 1 }),
            ("prepare_record_deletion", new { kind = "shipment", items = new[] { new { id, version = shipment.Version } } }));
        await deletion.Agent.ConfirmAsync(deletion.Chat, deletion.Proposal.Id, deletion.Proposal.Hash);
        Assert.Equal(id, await deletion.Agent.ConfirmAsync(deletion.Chat, deletion.Proposal.Id, deletion.Proposal.Hash));
        var history = await deletion.Agent.GetAsync(deletion.Chat);
        Assert.True(Assert.Single(history.Proposals).ResultUnavailable);
        Assert.All(history.Turns, t => Assert.False(t.ContentRestricted));
        await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='shipment.view'");
        Assert.Empty((await deletion.Agent.GetAsync(deletion.Chat)).Proposals);
        await Assert.ThrowsAsync<RuleViolation>(() => deletion.Agent.ConfirmAsync(deletion.Chat, deletion.Proposal.Id, deletion.Proposal.Hash));
    });
}
