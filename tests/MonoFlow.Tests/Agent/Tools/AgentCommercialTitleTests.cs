using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Missing_order_title_is_previewed_persisted_and_legacy_display_is_read_only() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f=await Setup(cs);
        var customer=await f.Workspace.CustomerAsync(f.Customer);var product=await f.Workspace.ProductAsync(f.Product);
        var expected=customer.Name+" · "+product.Name;
        var creation=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),
            ("prepare_order",new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,
                lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=100,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}}));
        Assert.Equal(expected,JsonSerializer.Deserialize<AgentQuotePreview>(creation.Proposal.PreviewJson)!.Title);
        var id=await creation.Agent.ConfirmAsync(creation.Chat,creation.Proposal.Id,creation.Proposal.Hash);
        Assert.Equal(id,await creation.Agent.ConfirmAsync(creation.Chat,creation.Proposal.Id,creation.Proposal.Hash));
        var sales=new SalesService(new FixedUser(f.User),f.Db);
        Assert.Equal(expected,(await sales.OrderAsync(id)).Title);
        var direct=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,UnitPrice=100}]};var key=Guid.NewGuid();
        await sales.SaveDirectOrderAsync(direct,key);await sales.SaveDirectOrderAsync(direct,key);
        Assert.Equal("",direct.Title);Assert.Equal(expected,(await sales.OrderAsync(direct.Id)).Title);
        await f.Sql.ExecuteAsync("UPDATE orders SET title='' WHERE id=@id",new{id});
        var before=await sales.OrderAsync(id);Assert.Equal("",before.Title);Assert.Equal(expected,before.DisplayTitle);
        var listed=(await sales.PageAsync(new(),true)).Items.Single(d=>d.Id==id);
        Assert.Equal(expected,listed.DisplayTitle);Assert.Empty(listed.Lines);Assert.Equal("",listed.Title);
        Assert.Equal(before.Version,(await sales.OrderAsync(id)).Version);
        Assert.Equal("",await f.Sql.ExecuteScalarAsync<string>("SELECT title FROM orders WHERE id=@id",new{id}));
    });

    [PostgreSqlFact]
    public Task Commercial_titles_are_previewed_saved_read_updated_and_cleared_by_tools() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f = await Setup(cs);
        foreach (var kind in new[] { "quotation", "order" })
        {
            var args = new Dictionary<string, object?>
            {
                ["customerCode"] = "AGENT-C", ["date"] = BusinessDate.Today, ["title"] = "整线检测设备",
                ["terms"] = "原条款", ["discountReason"] = "", ["negotiatedGross"] = null,
                ["lines"] = new[] { new { productCode = "AGENT-P", quantity = 1, unitPrice = 100, discountPercent = 0, taxRate = 13, deliveryDate = (DateOnly?)null } }
            };
            if (kind == "quotation") args["validUntil"] = BusinessDate.Today.AddDays(30);
            var creation = await PrepareSequence(f, ("search_customers", new { search = "AGENT-C" }),
                ("search_products", new { search = "AGENT-P" }), ("prepare_" + kind, args));
            Assert.Equal("整线检测设备", JsonSerializer.Deserialize<AgentQuotePreview>(creation.Proposal.PreviewJson)!.Title);
            var id = await creation.Agent.ConfirmAsync(creation.Chat, creation.Proposal.Id, creation.Proposal.Hash);
            var original = await CommercialGet(f, kind, id);
            Assert.Equal("整线检测设备", original.Title);

            foreach (var title in new[] { "备用机 B", "" })
            {
                var before = await CommercialGet(f, kind, id);
                var change = await PrepareSequence(f, (kind == "order" ? "search_orders" : "search_quotations", new { search = before.Number, page = 1 }),
                    ("get_" + kind, new { id }), ("prepare_" + kind + "_update", new { documentId = id, changes = new { title } }));
                var preview = JsonSerializer.Deserialize<CommercialUpdatePreview>(change.Proposal.PreviewJson)!;
                Assert.Equal(before.Title, preview.Before.Title);
                Assert.Equal(title, preview.After.Title);
                var receipts = (await f.Sql.QueryAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@TurnId AND tool=ANY(@tools)",
                    new { change.Proposal.TurnId, tools = new[] { "get_" + kind, kind == "order" ? "search_orders" : "search_quotations" } })).ToArray();
                Assert.Equal(2, receipts.Length);
                Assert.All(receipts, json => Assert.Contains(before.Title, Titles(JsonDocument.Parse(json).RootElement)));
                Assert.Equal(before.Title, (await CommercialGet(f, kind, id)).Title);
                await change.Agent.ConfirmAsync(change.Chat, change.Proposal.Id, change.Proposal.Hash);
                Assert.Equal(id, await change.Agent.ConfirmAsync(change.Chat, change.Proposal.Id, change.Proposal.Hash));
                var after = await CommercialGet(f, kind, id);
                Assert.Equal(title, after.Title);
                Assert.Equal(before.Version + 1, after.Version);
                Assert.Equal(original.Terms, after.Terms);
                Assert.Equal(original.Gross, after.Gross);
                Assert.Equal(original.Lines.Select(x => x.Id), after.Lines.Select(x => x.Id));
            }
        }
    });

    private static IEnumerable<string> Titles(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var property in node.EnumerateObject())
            {
                if (property.Name.Equals("title", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    yield return property.Value.GetString()!;
                foreach (var title in Titles(property.Value)) yield return title;
            }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray()) foreach (var title in Titles(item)) yield return title;
    }
}
