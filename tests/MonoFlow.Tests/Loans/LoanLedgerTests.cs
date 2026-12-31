using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
    [PostgreSqlFact] public Task Loan_ledger_records_partial_returns_idempotently_without_touching_documents() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var service = new LoanService(new FixedUser(f.User), f.Db);
        var draft = new LoanDraft
        {
            CustomerId = f.Customer, LoanDate = BusinessDate.Today.AddDays(-2), DueDate = BusinessDate.Today.AddDays(5),
            Borrower = "张工", Phone = "13800000000", Reason = "客户现场调试临时借用",
            Lines = [new() { ProductId = f.Product, Quantity = 2, Serials = ["SN-A", "SN-B"] }]
        };
        var key = Guid.NewGuid();
        var id = await service.CreateAsync(draft, key);
        Assert.Equal(id, await service.CreateAsync(draft, key));
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM loans"));
        var loan = await service.GetAsync(id);
        Assert.Equal(LoanStatuses.Open, loan.Status);
        Assert.Equal(2, loan.Lines.Single().Outstanding);
        Assert.Equal(new[] { "SN-A", "SN-B" }, loan.Lines.Single().Serials.Select(x => x.Serial));
        Assert.StartsWith("LO-", loan.Number);
        Assert.Empty(loan.Returns);

        await service.ReturnAsync(new(id, loan.Version, Guid.NewGuid(), BusinessDate.Today, "先还一台", new() { { loan.Lines[0].Id, 1 } }));
        loan = await service.GetAsync(id);
        Assert.Equal(LoanStatuses.Open, loan.Status);
        Assert.Equal(1, loan.Lines.Single().Outstanding);
        Assert.Single(loan.Returns);
        Assert.Equal("先还一台", loan.Returns[0].Note);

        var edit = new LoanDraft
        {
            Id = id, Version = loan.Version, CustomerId = f.Customer, HandlerId = f.User, LoanDate = loan.LoanDate,
            DueDate = loan.DueDate, Reason = loan.Reason,
            Lines = [new() { Id = loan.Lines[0].Id, ProductId = f.Product, Quantity = 5 }]
        };
        await Assert.ThrowsAsync<RuleViolation>(() => service.UpdateAsync(edit, Guid.NewGuid()));
        await Assert.ThrowsAsync<RuleViolation>(() => service.ReturnAsync(new(id, loan.Version, Guid.NewGuid(), BusinessDate.Today, "", new() { { loan.Lines[0].Id, 2 } })));

        await service.ReturnAsync(new(id, loan.Version, Guid.NewGuid(), BusinessDate.Today, "", new() { { loan.Lines[0].Id, 1 } }));
        loan = await service.GetAsync(id);
        Assert.Equal(LoanStatuses.Returned, loan.Status);
        Assert.Equal(0, loan.Lines.Single().Outstanding);
        Assert.Equal(2, loan.Returns.Count);
        await Assert.ThrowsAsync<RuleViolation>(() => service.CloseAsync(new(id, loan.Version, Guid.NewGuid(), BusinessDate.Today, "已全部归还")));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM orders)+(SELECT count(*) FROM shipments)+(SELECT count(*) FROM quotations)"));
    });

    [PostgreSqlFact] public Task Loan_close_keeps_outstanding_and_owner_scope_controls_visibility() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var owner = await GroupUser(f, "loan-owner", [new("loan.view", DataScope.Owner), new("loan.write", DataScope.Owner), new("loan.return", DataScope.Owner), new("customer.view", DataScope.Owner)]);
        var service = new LoanService(new FixedUser(f.User), f.Db);
        var draft = new LoanDraft { CustomerId = f.Customer, Reason = "临时借用", Borrower = "李工", Lines = [new() { ProductId = f.Product, Quantity = 1 }] };
        var id = await service.CreateAsync(draft, Guid.NewGuid());
        var loan = await service.GetAsync(id);
        var ownerService = new LoanService(new FixedUser(owner.Id), f.Db);
        await Assert.ThrowsAsync<RuleViolation>(() => ownerService.GetAsync(id));
        Assert.Empty((await ownerService.PageAsync(new())).Items);

        loan.HandlerId = owner.Id;
        await service.UpdateAsync(new LoanDraft
        {
            Id = id, Version = loan.Version, CustomerId = f.Customer, HandlerId = owner.Id, LoanDate = loan.LoanDate,
            DueDate = loan.DueDate, Reason = loan.Reason, Borrower = loan.Borrower,
            Lines = [new() { Id = loan.Lines[0].Id, ProductId = f.Product, Quantity = 1 }]
        }, Guid.NewGuid());
        loan = await ownerService.GetAsync(id);
        Assert.Single((await ownerService.PageAsync(new())).Items);
        await ownerService.CloseAsync(new(id, loan.Version, Guid.NewGuid(), BusinessDate.Today, "客户留购，台账结束"));
        loan = await ownerService.GetAsync(id);
        Assert.Equal(LoanStatuses.Closed, loan.Status);
        Assert.Equal("客户留购，台账结束", loan.ClosedReason);
        Assert.Equal(1, loan.Lines.Single().Outstanding);
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='loan.assign'"));
    });

    [PostgreSqlFact] public Task Loan_agent_reads_prepares_returns_and_closes_with_guard_and_confirmation() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var prepare = await PrepareSequence(f,
            ("search_customers", new { search = "AGENT-C" }),
            ("search_products", new { search = "AGENT-P" }),
            ("prepare_loan", new { customerId = f.Customer, loanDate = BusinessDate.Today, dueDate = BusinessDate.Today.AddDays(7), borrower = "张工", phone = "13800000000", reason = "客户现场调试临时借用", lines = new[] { new { productId = f.Product, quantity = 2, serials = new[] { "SN-A", "SN-B" } } } }));
        Assert.Equal("loan", prepare.Proposal.Kind);
        Assert.Equal("create", prepare.Proposal.Operation);
        var preview = JsonSerializer.Deserialize<AgentLoanPreview>(prepare.Proposal.PreviewJson)!;
        Assert.Equal(f.Customer, preview.CustomerId);
        Assert.Equal(2, preview.Lines.Single().Quantity);
        Assert.Equal(new[] { "SN-A", "SN-B" }, preview.Lines.Single().Serials);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM loans"));
        var id = await prepare.Agent.ConfirmAsync(prepare.Chat, prepare.Proposal.Id, prepare.Proposal.Hash);
        Assert.Equal(id, await prepare.Agent.ConfirmAsync(prepare.Chat, prepare.Proposal.Id, prepare.Proposal.Hash));
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM loans"));
        var service = new LoanService(new FixedUser(f.User), f.Db);
        var loan = await service.GetAsync(id);
        Assert.Equal("张工", loan.Borrower);
        Assert.Equal(2, loan.Lines.Single().Outstanding);

        var returned = await PrepareSequence(f,
            ("get_loan", new { id }),
            ("prepare_loan_return", new { loanId = id, returnedOn = BusinessDate.Today, note = "客户先还一台", quantities = new[] { new { lineId = loan.Lines[0].Id, quantity = 1m } } }));
        Assert.Equal("return", returned.Proposal.Operation);
        var returnPreview = JsonSerializer.Deserialize<AgentLoanPreview>(returned.Proposal.PreviewJson)!;
        Assert.Equal(1, returnPreview.Lines.Single().ThisReturn);
        Assert.Equal(1, returnPreview.Lines.Single().Outstanding);
        await returned.Agent.ConfirmAsync(returned.Chat, returned.Proposal.Id, returned.Proposal.Hash);
        loan = await service.GetAsync(id);
        Assert.Equal(LoanStatuses.Open, loan.Status);
        Assert.Equal(1, loan.Lines.Single().Outstanding);
        Assert.Single(loan.Returns);

        var closed = await PrepareSequence(f,
            ("get_loan", new { id }),
            ("prepare_loan_close", new { loanId = id, date = BusinessDate.Today, reason = "剩余一台客户留购" }));
        Assert.Equal("close", closed.Proposal.Operation);
        await closed.Agent.ConfirmAsync(closed.Chat, closed.Proposal.Id, closed.Proposal.Hash);
        loan = await service.GetAsync(id);
        Assert.Equal(LoanStatuses.Closed, loan.Status);
        Assert.Equal("剩余一台客户留购", loan.ClosedReason);
        Assert.Equal(1, loan.Lines.Single().Outstanding);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM orders)+(SELECT count(*) FROM shipments)+(SELECT count(*) FROM quotations)"));
    });

    [PostgreSqlFact] public Task Loan_ledger_batch_delete_keeps_records_with_evidence_and_never_recycles_the_number() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var service = new LoanService(new FixedUser(f.User), f.Db);
        var open = await service.CreateAsync(new LoanDraft { CustomerId = f.Customer, Reason = "现场调试", Lines = [new() { ProductId = f.Product, Quantity = 2, Serials = ["SN-A", "SN-B"] }] }, Guid.NewGuid());
        var partly = await service.CreateAsync(new LoanDraft { CustomerId = f.Customer, Reason = "已还一台", Lines = [new() { ProductId = f.Product, Quantity = 2 }] }, Guid.NewGuid());
        var closed = await service.CreateAsync(new LoanDraft { CustomerId = f.Customer, Reason = "客户留购", Lines = [new() { ProductId = f.Product, Quantity = 1 }] }, Guid.NewGuid());
        var loan = await service.GetAsync(partly);
        await service.ReturnAsync(new(partly, loan.Version, Guid.NewGuid(), BusinessDate.Today, "", new() { { loan.Lines[0].Id, 1 } }));
        loan = await service.GetAsync(closed);
        await service.CloseAsync(new(closed, loan.Version, Guid.NewGuid(), BusinessDate.Today, "留购结束"));
        var number = (await service.GetAsync(open)).Number;
        var (partlyVersion, closedVersion) = ((await service.GetAsync(partly)).Version, (await service.GetAsync(closed)).Version);

        var preview = await f.Workspace.PreviewDeleteAsync("loan", [new(open, 1), new(partly, partlyVersion), new(closed, closedVersion)]);
        Assert.True(preview.Single(p => p.Id == open).Allowed);
        Assert.Contains("归还记录", preview.Single(p => p.Id == partly).Reason);
        Assert.Contains("须保留", preview.Single(p => p.Id == closed).Reason);
        Assert.Contains("记录已变化", (await f.Workspace.PreviewDeleteAsync("loan", [new(open, 2)])).Single().Reason);
        await Assert.ThrowsAsync<RuleViolation>(() => f.Workspace.DeleteAsync("loan", [new(open, 1), new(partly, partlyVersion)], new Dictionary<Guid, string> { [open] = "delete", [partly] = "delete" }));
        Assert.Equal(3, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM loans"));

        Assert.Equal(1, await f.Workspace.DeleteAsync("loan", [new(open, 1)], new Dictionary<Guid, string> { [open] = "delete" }));
        await Assert.ThrowsAsync<RuleViolation>(() => service.GetAsync(open));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM loan_items WHERE loan_id=@id)+(SELECT count(*) FROM loan_item_serials WHERE loan_id=@id)", new { id = open }));
        Assert.Equal(number, await f.Sql.ExecuteScalarAsync<string>("SELECT number FROM document_number_allocations WHERE document_id=@id", new { id = open }));
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='loan.delete' AND resource_id=@id", new { id = open }));
        Assert.Equal(2, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM loans"));

        var reader = await GroupUser(f, "loan-reader", [new("loan.view", DataScope.All)]);
        await Assert.ThrowsAsync<RuleViolation>(() => new WorkspaceService(new FixedUser(reader.Id), f.Db).PreviewDeleteAsync("loan", [new(partly, partlyVersion)]));
        var scoped = await GroupUser(f, "loan-deleter", [new("loan.view", DataScope.All), new("loan.delete", DataScope.Owner)]);
        Assert.Contains("没有删除权限", (await new WorkspaceService(new FixedUser(scoped.Id), f.Db).PreviewDeleteAsync("loan", [new(partly, partlyVersion)])).Single().Reason);
    });

    [PostgreSqlFact] public Task Loan_agent_rejects_unobserved_customer_product_and_loan() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var brain = new OperationSequenceBrain(
            ("prepare_loan", new { customerId = f.Customer, loanDate = BusinessDate.Today, dueDate = BusinessDate.Today.AddDays(7), reason = "未查询客户和产品", lines = new[] { new { productId = f.Product, quantity = 1 } } }));
        var agent = new AgentService(new FixedUser(f.User), f.Db, new ProposalRequestModel(brain));
        var chat = await agent.CreateAsync();
        await agent.SendAsync(chat, Guid.NewGuid(), "直接登记");
        Assert.Empty((await agent.GetAsync(chat)).Proposals);
        Assert.Contains("blocked", brain.Feedback);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM loans"));
    });
}
