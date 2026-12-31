using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Delivery_owner_append_preserves_members_checks_version_and_skips_duplicates() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var source = await ShipmentSetup(f);
        var owner = await GroupUser(f, "contract-handler");
        var other = await GroupUser(f, "other-handler");
        var sales = new SalesService(new FixedUser(f.User), f.Db);
        var shipments = new ShipmentService(new FixedUser(f.User), f.Db);
        var orderId = source.Order.Id;
        var calls = new (string Tool, object Args)[]
        {
            ("get_order_delivery", new { orderId }),
            ("search_people", new { search = "contract-handler" }),
            ("prepare_delivery_action", new { action = "assign_members", orderId, users = new[] { owner.Id }, addMember = true, reason = "合同负责人协作发货" })
        };

        var first = await PrepareSequence(f, calls);
        var order = await sales.OrderAsync(orderId);
        Assert.Equal(source.User, Assert.Single(order.DeliveryUsers));
        await shipments.AssignAsync(new(orderId, order.Version, Guid.NewGuid(), [source.User, other.Id], "新增现场经办人"));
        await Assert.ThrowsAsync<RuleViolation>(() => first.Agent.ConfirmAsync(first.Chat, first.Proposal.Id, first.Proposal.Hash));
        Assert.DoesNotContain(owner.Id, (await sales.OrderAsync(orderId)).DeliveryUsers);

        var next = await PrepareSequence(f, calls);
        Assert.Contains("contract-handler", next.Proposal.PreviewJson);
        await next.Agent.ConfirmAsync(next.Chat, next.Proposal.Id, next.Proposal.Hash);
        var saved = await sales.OrderAsync(orderId);
        Assert.True(saved.DeliveryUsers.SetEquals([source.User, other.Id, owner.Id]));
        var brain = new OperationSequenceBrain(calls);
        var agent = new AgentService(new FixedUser(f.User), f.Db, new ProposalRequestModel(brain));
        var chat = await agent.CreateAsync();
        await agent.SendAsync(chat, Guid.NewGuid(), "核对交付经办人");
        Assert.Empty((await agent.GetAsync(chat)).Proposals);
        Assert.Equal(saved.Version, (await sales.OrderAsync(orderId)).Version);
    });

    [PostgreSqlFact]
    public Task Contract_from_the_same_batch_inherits_the_owner_chosen_on_the_order() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        var owner = await GroupUser(f, "source-owner");
        var order = new { ownerId = owner.Id, customerCode = "AGENT-C", date = BusinessDate.Today, terms = "", discountReason = "", negotiatedGross = (decimal?)null,
            lines = new[] { new { productCode = "AGENT-P", quantity = 1, unitPrice = 100, discountPercent = 0, taxRate = 13 } } };
        var contract = new { orderId = new Dictionary<string, string> { ["$ref"] = "order.id" }, date = BusinessDate.Today, title = "设备合同",
            externalNumber = "", effectiveFrom = (DateOnly?)null, effectiveTo = (DateOnly?)null, terms = "", payments = Array.Empty<object>() };
        var steps = new[] { new { key = "order", tool = "prepare_order", arguments = (object)order }, new { key = "contract", tool = "prepare_contract", arguments = (object)contract } };
        var card = await PrepareSequence(f, ("search_customers", new { search = "AGENT-C" }), ("search_products", new { search = "AGENT-P" }),
            ("search_people", new { search = "source-owner" }), ("prepare_operations", new { steps }));
        await card.Agent.ConfirmAsync(card.Chat, card.Proposal.Id, card.Proposal.Hash);
        var owners = await f.Sql.QuerySingleAsync<(Guid OrderOwner, Guid ContractOwner, Guid Creator)>(
            "SELECT o.owner_id, c.owner_id, c.created_by FROM contracts c JOIN orders o ON o.id=c.order_id");
        Assert.Equal((owner.Id, owner.Id, f.User), owners);
    });

    [Fact]
    public void Document_owner_tools_describe_matching_fallback_and_delivery_scope()
    {
        var actor = new Actor(Guid.NewGuid(), Guid.NewGuid(), "负责人", true, PermissionCatalog.All.Select(p => new Grant(p.Code, DataScope.All)).ToArray());
        var tools = AgentService.AvailableTools(actor, stateActions: true).ToDictionary(t => t.Name);
        foreach (var name in new[] { "prepare_order", "prepare_contract", "prepare_contract_archive" })
        {
            var field = tools[name].Schema.GetProperty("properties").GetProperty("ownerId").GetProperty("description").GetString();
            Assert.Contains("search_people", field);
            Assert.Contains("唯一匹配", field);
            Assert.Contains("先询问", field);
        }
        Assert.Contains("逐单核对", tools["prepare_shipment"].Description);
        Assert.Contains("只追加", tools["prepare_delivery_action"].Schema.GetProperty("properties").GetProperty("addMember").GetProperty("description").GetString());
    }
}
