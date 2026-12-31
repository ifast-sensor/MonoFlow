using Dapper;
using MonoFlow.Application;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Agent_created_initial_drafts_can_be_deleted_with_receipts_and_current_permissions_retained() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        foreach (var kind in new[] { "quotation", "order" })
        {
            f.Model.Kind = kind;
            var chat = await f.Agent.CreateAsync();
            await f.Agent.SendAsync(chat, Guid.NewGuid(), "准备单据草稿");
            var creation = Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
            var id = await f.Agent.ConfirmAsync(chat, creation.Id, creation.Hash);
            var sales = new SalesService(new FixedUser(f.User), f.Db);
            var document = kind == "order" ? await sales.OrderAsync(id) : await sales.QuoteAsync(id);
            var workspace = new WorkspaceService(new FixedUser(f.User), f.Db);
            Assert.True(Assert.Single(await workspace.PreviewDeleteAsync(kind, [new(id, document.Version)])).Allowed);
            var deletion = await PrepareSequence(f, (kind == "order" ? "search_orders" : "search_quotations", new { search = document.Number, page = 1 }),
                ("prepare_record_deletion", new { kind, items = new[] { new { id, version = document.Version } } }));
            await deletion.Agent.ConfirmAsync(deletion.Chat, deletion.Proposal.Id, deletion.Proposal.Hash);
            Assert.Equal(id, await deletion.Agent.ConfirmAsync(deletion.Chat, deletion.Proposal.Id, deletion.Proposal.Hash));
            Assert.Equal("confirmed", await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_proposals WHERE id=@Id", creation));
            var history = await f.Agent.GetAsync(chat);
            Assert.True(Assert.Single(history.Proposals).ResultUnavailable);
            Assert.All(history.Turns, t => Assert.False(t.ContentRestricted));
            Assert.True(Assert.Single((await deletion.Agent.GetAsync(deletion.Chat)).Proposals).ResultUnavailable);
            Assert.Equal(document.Number, await f.Sql.ExecuteScalarAsync<string>("SELECT number FROM document_number_allocations WHERE document_id=@id", new { id }));
            await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission=@permission", new { permission=kind+".view" });
            Assert.Empty((await f.Agent.GetAsync(chat)).Proposals);
            await Assert.ThrowsAsync<MonoFlow.Domain.RuleViolation>(() => deletion.Agent.ConfirmAsync(deletion.Chat, deletion.Proposal.Id, deletion.Proposal.Hash));
        }
    });

    [PostgreSqlFact]
    public Task Agent_deletes_cancelled_linked_contract_before_order_and_keeps_both_receipts() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var user = new FixedUser(f.User);
        var sales = new SalesService(user, f.Db);
        var contracts = new ContractService(user, f.Db);
        var draft = new OrderDraft { CustomerId = f.Customer, Lines = [new() { ProductId = f.Product, Quantity = 1, UnitPrice = 100 }] };
        await sales.SaveDirectOrderAsync(draft, Guid.NewGuid());
        var order = await sales.OrderAsync(draft.Id);
        await sales.ConfirmAsync(new(order.Id, order.Version, Guid.NewGuid()));
        order = await sales.OrderAsync(order.Id);
        var contractDraft = new ContractDraft { OrderId = order.Id, Title = "测试合同", Payments = [new() { Label = "全款", Amount = 100 }] };
        await contracts.SaveAsync(contractDraft, Guid.NewGuid());
        var contract = await contracts.GetAsync(contractDraft.Id);
        var attachment = await new AttachmentService(user, f.Db).UploadAsync(new(new("contract", contract.Id, contract.VersionId), contract.Version, Guid.NewGuid(), "合同正文", "草稿正文", true, true), "body.pdf", new MemoryStream("%PDF-1.7\n%%EOF"u8.ToArray()));
        contract = await contracts.GetAsync(contract.Id);
        await contracts.CancelAsync(new(contract.Id, contract.Version, Guid.NewGuid(), "取消采购"));
        contract = await contracts.GetAsync(contract.Id);
        await sales.EndOrderAsync(new(order.Id, order.Version, Guid.NewGuid(), "取消采购"), "cancel");
        order = await sales.OrderAsync(order.Id);
        var deletion = await PrepareSequence(f, ("search_contracts", new { search = contract.Number, page = 1 }),
            ("prepare_record_deletion", new { kind = "contract", items = new[] { new { id = contract.Id, version = contract.Version } } }));
        // 旧回合可能已经读取附件；删除后仍可按当前权限查看历史，但不能再下载文件。
        await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=jsonb_set(guard_json::jsonb,'{AttachmentReads}',@files::jsonb)::text WHERE id=@TurnId", new { deletion.Proposal.TurnId, files=System.Text.Json.JsonSerializer.Serialize(new[] { attachment }) });
        await deletion.Agent.ConfirmAsync(deletion.Chat, deletion.Proposal.Id, deletion.Proposal.Hash);
        var orderDeletion = await PrepareSequence(f, ("search_orders", new { search = order.Number, page = 1 }),
            ("prepare_record_deletion", new { kind = "order", items = new[] { new { id = order.Id, version = order.Version } } }));
        await orderDeletion.Agent.ConfirmAsync(orderDeletion.Chat, orderDeletion.Proposal.Id, orderDeletion.Proposal.Hash);
        Assert.True(Assert.Single((await deletion.Agent.GetAsync(deletion.Chat)).Proposals).ResultUnavailable);
        Assert.True(Assert.Single((await orderDeletion.Agent.GetAsync(orderDeletion.Chat)).Proposals).ResultUnavailable);
        var history = await deletion.Agent.GetAsync(deletion.Chat);
        Assert.All(history.Turns, t => Assert.False(t.ContentRestricted));
        Assert.Contains(history.Turns, t => t.UnavailableSources.Contains("attachment-read/" + attachment));
        await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='contract.attachment.read'");
        Assert.Contains((await deletion.Agent.GetAsync(deletion.Chat)).Turns, t => t.ContentRestricted);
    });

    [PostgreSqlFact]
    public Task Agent_deletes_cancelled_order_through_shared_preview_and_retains_original_receipt() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        f.Model.Kind = "order";
        var chat = await f.Agent.CreateAsync();
        await f.Agent.SendAsync(chat, Guid.NewGuid(), "准备订单");
        var creation = Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
        var id = await f.Agent.ConfirmAsync(chat, creation.Id, creation.Hash);
        var sales = new SalesService(new FixedUser(f.User), f.Db);
        var order = await sales.OrderAsync(id);
        await sales.EndOrderAsync(new(order.Id, order.Version, Guid.NewGuid(), "取消采购"), "cancel");
        order = await sales.OrderAsync(id);
        var brain = new OperationSequenceBrain(("search_orders", new { search = order.Number, page = 1 }), ("get_order", new { id }),
            ("prepare_record_deletion", new { kind = "order", items = new[] { new { id, version = order.Version } } }));
        var agent = new AgentService(new FixedUser(f.User), f.Db, new ProposalRequestModel(brain));
        var deletionChat = await agent.CreateAsync();
        await agent.SendAsync(deletionChat, Guid.NewGuid(), "删除已取消的订单");
        var view = await agent.GetAsync(deletionChat);
        Assert.True(view.Proposals.Count == 1, brain.Feedback + " " + string.Join(";", view.Turns.Select(t => t.Error)));
        var prepared = (Agent: agent, Chat: deletionChat, Proposal: Assert.Single(view.Proposals));
        Assert.Equal("pending", prepared.Proposal.State);
        Assert.Equal("cancelled", (await sales.OrderAsync(id)).Status);
        Assert.Equal(id, await prepared.Agent.ConfirmAsync(prepared.Chat, prepared.Proposal.Id, prepared.Proposal.Hash));
        Assert.Equal(id, await prepared.Agent.ConfirmAsync(prepared.Chat, prepared.Proposal.Id, prepared.Proposal.Hash));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders WHERE id=@id", new { id }));
        Assert.Equal("confirmed", await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_proposals WHERE id=@Id", creation));
        Assert.True(Assert.Single((await f.Agent.GetAsync(chat)).Proposals).ResultUnavailable);
        Assert.True(Assert.Single((await agent.GetAsync(deletionChat)).Proposals).ResultUnavailable);
        await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.view'");
        Assert.Empty((await f.Agent.GetAsync(chat)).Proposals);
        await Assert.ThrowsAsync<MonoFlow.Domain.RuleViolation>(() => agent.ConfirmAsync(deletionChat, prepared.Proposal.Id, prepared.Proposal.Hash));
    });
}
