using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class CustomerActivityToolTests
{
    [Fact] public void Communication_tools_are_internal_and_do_not_require_sales_or_task_grants()
    {
        var actor = new Actor(Guid.NewGuid(), Guid.NewGuid(), "记录人", true, [new("customer.view", DataScope.All), new("customer.write", DataScope.All)]);
        var tools = AgentService.AvailableTools(actor);
        foreach (var name in new[] { "list_customer_activities", "check_customer_follow_up", "prepare_customer_activity" }) Assert.Contains(tools, t => t.Name == name);
        Assert.DoesNotContain(AgentService.AvailableTools(actor with { CustomerId = Guid.NewGuid() }), t => t.Name.Contains("customer_activit") || t.Name == "check_customer_follow_up");
        Assert.DoesNotContain(AgentService.AvailableTools(actor with { Grants = [new("customer.view", DataScope.All)] }), t => t.Name == "prepare_customer_activity");
        Assert.Contains("没有后续记录", tools.Single(t => t.Name == "check_customer_follow_up").Description);
        var batch = tools.Single(t => t.Name == "prepare_operations").Schema.GetProperty("properties").GetProperty("steps").GetProperty("items").GetProperty("properties").GetProperty("tool").GetProperty("enum");
        Assert.Contains(batch.EnumerateArray(), t => t.GetString() == "prepare_customer_activity");
    }
}

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact] public Task Customer_activity_records_are_independent_idempotent_and_use_latest_communication_for_checks() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs); var service = new CustomerActivityService(new FixedUser(f.User), f.Db);
        var input = new CustomerActivityDraft { CustomerId = f.Customer, OccurredOn = BusinessDate.Today.AddDays(-8), Channel = "phone", ContactName = "张工", Title = "初次交流", Body = "先发资料", NextStep = "下周再联系", FollowUpOn = BusinessDate.Today.AddDays(-1) };
        var key = Guid.NewGuid(); var id = await service.SaveAsync(input, key);
        Assert.Equal(id, await service.SaveAsync(input, key)); Assert.Single((await service.PageAsync(new() { CustomerId = f.Customer })).Items);
        Assert.Equal(f.Customer, Assert.Single((await service.CheckAsync(new() { FollowUpThrough = BusinessDate.Today })).Items).CustomerId);
        var updated = input with { Version = 1, Body = "已补发技术资料" }; await service.SaveAsync(updated, Guid.NewGuid());
        await Assert.ThrowsAsync<RuleViolation>(() => service.SaveAsync(updated, Guid.NewGuid()));
        await Assert.ThrowsAsync<RuleViolation>(() => service.SaveAsync(input with { Id = Guid.NewGuid(), OccurredOn = BusinessDate.Today.AddDays(1) }, Guid.NewGuid()));
        await service.SaveAsync(new() { CustomerId = f.Customer, Title = "客户已回复", Body = "测试安排尚待确定" }, Guid.NewGuid());
        Assert.Empty((await service.CheckAsync(new() { FollowUpThrough = BusinessDate.Today })).Items);
        Assert.Equal("客户已回复", Assert.Single((await service.CheckAsync(new())).Items).Title);
        var customer = await f.Workspace.CustomerAsync(f.Customer);
        Assert.Equal("deactivate", Assert.Single(await f.Workspace.PreviewDeleteAsync("customer", [new(customer.Id, customer.Version)])).Action);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM orders)+(SELECT count(*) FROM quotations)+(SELECT count(*) FROM work_items)+(SELECT count(*) FROM agent_scheduled_tasks)"));
    });

    [PostgreSqlFact] public Task Customer_activity_scope_is_applied_to_counts_and_pages_before_group_results() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var user = await GroupUser(f, "activity-owner", [new("customer.view", DataScope.Owner), new("customer.write", DataScope.Owner)]);
        var workspace = new WorkspaceService(new FixedUser(user.Id), f.Db); var own = new Customer { Code = "OWN-ACTIVITY", Name = "本人客户" }; await workspace.SaveCustomerAsync(own);
        var ownService = new CustomerActivityService(new FixedUser(user.Id), f.Db);
        await ownService.SaveAsync(new() { CustomerId = own.Id, Title = "本人交流", Body = "实际记录" }, Guid.NewGuid());
        var service = new CustomerActivityService(new FixedUser(f.User), f.Db); await service.SaveAsync(new() { CustomerId = f.Customer, Title = "无权读取的交流", Body = "其他客户" }, Guid.NewGuid());
        await Assert.ThrowsAsync<RuleViolation>(() => ownService.PageAsync(new() { CustomerId = f.Customer }));
        var admin = await f.Workspace.MeAsync(); var reader = await workspace.MeAsync();
        var page = await f.Db.RunAsync(db => CustomerActivityService.PageWithinAsync(db, [admin, reader], new() { PageSize = 1 }));
        Assert.Equal(1, page.Total); Assert.Equal(own.Id, Assert.Single(page.Items).CustomerId);
        var checks = await f.Db.RunAsync(db => CustomerActivityService.CheckWithinAsync(db, [admin, reader], new()));
        Assert.Equal(1, checks.Total); Assert.Equal(own.Id, Assert.Single(checks.Items).CustomerId);
        var theirs = (await service.PageAsync(new() { CustomerId = own.Id })).Items.Single();
        await Assert.ThrowsAsync<RuleViolation>(() => service.SaveAsync(new() { Id = theirs.Id, CustomerId = own.Id, Version = theirs.Version, Title = "试图代改", Body = "不允许" }, Guid.NewGuid()));
        await Assert.ThrowsAsync<RuleViolation>(() => f.Db.RunAsync(db => CustomerActivityService.CheckWithinAsync(db, [admin with { CustomerId = own.Id }], new())));
    });

    [PostgreSqlFact] public Task Customer_activity_agent_prepares_confirms_reads_updates_and_checks_records() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var input = new { customerId = f.Customer, occurredOn = BusinessDate.Today, channel = "wechat", contactName = "张工", title = "微信交流", body = "客户询问精度，尚未报价", nextStep = "发技术资料", followUpOn = BusinessDate.Today.AddDays(3) };
        var prepared = await PrepareSequence(f, ("search_customers", new { search = "AGENT-C" }), ("prepare_customer_activity", input));
        Assert.Equal("customer_activity", prepared.Proposal.Kind);
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities"));
        var id = await prepared.Agent.ConfirmAsync(prepared.Chat, prepared.Proposal.Id, prepared.Proposal.Hash);
        Assert.Equal(id, await prepared.Agent.ConfirmAsync(prepared.Chat, prepared.Proposal.Id, prepared.Proposal.Hash));
        var changed = await PrepareSequence(f, ("search_customers", new { search = "AGENT-C" }), ("list_customer_activities", new { customerId = f.Customer }), ("prepare_customer_activity", new { input.customerId, id, input.occurredOn, input.channel, input.contactName, input.title, body = "已发送技术资料，等待客户反馈", nextStep = "", followUpOn = (DateOnly?)null }));
        await changed.Agent.ConfirmAsync(changed.Chat, changed.Proposal.Id, changed.Proposal.Hash);
        var service = new CustomerActivityService(new FixedUser(f.User), f.Db);
        Assert.Equal(2, Assert.Single((await service.PageAsync(new() { CustomerId = f.Customer })).Items).Version);
        var brain = new OperationSequenceBrain(("check_customer_follow_up", new { followUpThrough = BusinessDate.Today.AddDays(3) }));
        var agent = new AgentService(new FixedUser(f.User), f.Db, new ProposalRequestModel(brain)); var chat = await agent.CreateAsync(); await agent.SendAsync(chat, Guid.NewGuid(), "查看约定联系的客户");
        using var envelope = JsonDocument.Parse(brain.Feedback); using var result = JsonDocument.Parse(envelope.RootElement.GetProperty("content").GetString()!);
        Assert.Empty(result.RootElement.GetProperty("items").EnumerateArray());
        Assert.Contains("不等于没有跟进", result.RootElement.GetProperty("scope").GetString());
    });

    [PostgreSqlFact] public Task Customer_activity_agent_revalidates_changes_and_can_join_atomic_customer_creation() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs); var service = new CustomerActivityService(new FixedUser(f.User), f.Db);
        var draft = new CustomerActivityDraft { CustomerId = f.Customer, Title = "初次交流", Body = "原记录" }; await service.SaveAsync(draft, Guid.NewGuid());
        var proposal = await PrepareSequence(f, ("search_customers", new { search = "AGENT-C" }), ("list_customer_activities", new { customerId = f.Customer }), ("prepare_customer_activity", new { customerId = f.Customer, id = draft.Id, occurredOn = BusinessDate.Today, channel = "other", contactName = "", title = "初次交流", body = "小易整理" }));
        await service.SaveAsync(draft with { Version = 1, Body = "人工已修改" }, Guid.NewGuid());
        await Assert.ThrowsAsync<RuleViolation>(() => proposal.Agent.ConfirmAsync(proposal.Chat, proposal.Proposal.Id, proposal.Proposal.Hash));
        var steps = new object[] {
            new { key = "customer", tool = "prepare_customer", dependsOn = Array.Empty<string>(), arguments = new { name = "只有交流的新客户" } },
            new { key = "activity", tool = "prepare_customer_activity", dependsOn = new[] { "customer" }, arguments = new { customerId = new Dictionary<string,string> { ["$ref"] = "customer.id" }, occurredOn = BusinessDate.Today, channel = "phone", contactName = "李工", title = "需求交流", body = "暂未决定型号" } }
        };
        var batch = await PrepareSequence(f, ("prepare_operations", new { steps }));
        Assert.Equal(0, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE name='只有交流的新客户'"));
        await batch.Agent.ConfirmAsync(batch.Chat, batch.Proposal.Id, batch.Proposal.Hash);
        Assert.Equal(1, await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities a JOIN customers c ON c.company_id=a.company_id AND c.id=a.customer_id WHERE c.name='只有交流的新客户'"));
    });
}
