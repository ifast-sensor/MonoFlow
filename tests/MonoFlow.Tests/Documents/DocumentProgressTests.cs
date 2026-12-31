using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class DocumentProgressTests
{
    [Fact]
    public async Task Saved_shipments_are_awaiting_dispatch_and_legacy_flow_captions_do_not_override_it()
    {
        var facts=DocumentProgressState.Shipment(new Shipment{Status="draft"});
        Assert.Equal("待发货",facts.Summary);Assert.Contains("打印不计入已发数量",facts.Note);
        Assert.Contains("尚未保存",DocumentProgressState.Shipment(null).Summary);
        Assert.Equal("草稿",MonoFlow.Web.Components.Shared.SalesUi.State("draft"));
        var definition=DocumentFlowDefinition.Default("shipment");var first=definition.Stages.Single(s=>s.Key=="draft");first.Label="草稿";
        var cancel=definition.Transitions.Single(t=>t.Action=="cancel");cancel.Label="取消发货草稿";
        Assert.Equal("取消发货单",definition.ActionLabel(cancel));
        var view=new DocumentFlowView(new("shipment",Guid.NewGuid()),definition,new(){Stage="draft"},[],[]);
        var state=DocumentProgressState.FromFlow(view,facts);Assert.Equal("待发货",state.Summary);Assert.Contains("待发货",await Render(state));Assert.Equal("草稿",first.Label);
        first.Label="仓库备货核对";cancel.Label="终止本批配送";
        Assert.Equal("仓库备货核对",DocumentProgressState.FromFlow(view,facts).Summary);Assert.Equal("终止本批配送",definition.ActionLabel(cancel));
    }
    [Fact]
    public async Task Posted_shipment_highlights_actual_shipping_state_and_keeps_receipt_pending()
    {
        var state = DocumentProgressState.Shipment(new Shipment { Status = "posted", Lines = [new() { Quantity = 2 }] });
        var html = await Render(state);
        Assert.Equal(new[] { "done", "current", "pending" }, state.Steps.Select(s => s.State));
        Assert.Contains("已发货，待登记签收", html);
        Assert.Single(Regex.Matches(html, "aria-current=\"step\""));
        Assert.Contains("已签收", html);Assert.Equal("登记签收",state.Next);
        Assert.Equal(2,state.Branches.Count);Assert.Contains("branch-connector",html);
    }

    [Fact]
    public void Correction_does_not_claim_receipt_and_partial_correction_can_still_receive()
    {
        var shipment = new Shipment { Status = "posted", Lines = [new() { Quantity = 2, Corrected = 2 }] };
        var all = DocumentProgressState.Shipment(shipment);
        Assert.True(all.Stopped);
        Assert.Equal("stopped", all.Steps[^1].State);
        Assert.Contains("无需登记签收", all.Note);
        shipment.Lines[0].Corrected = 1;
        var partial = DocumentProgressState.Shipment(shipment);
        Assert.False(partial.Stopped);
        Assert.Equal("pending", partial.Steps[^1].State);
        Assert.Equal("current",partial.Steps[1].State);
        Assert.Contains("有效发货数量", partial.Note);
    }

    [Fact]
    public void All_shipping_and_delivery_termination_do_not_claim_order_is_closed_or_received()
    {
        var order = new SalesDocument { Status = "confirmed", DeliveryStatus = "fulfilled" };
        var all = DocumentProgressState.Order(order);
        Assert.Equal("pending", all.Steps[^1].State);
        Assert.Contains("核对签收", all.Next);
        order.DeliveryStatus = "delivery_ended";
        var ended = DocumentProgressState.Order(order);
        Assert.Equal("交付处理", ended.Steps[2].Label);
        Assert.DoesNotContain("全部发货", ended.Summary + ended.Steps[2].Detail);
        Assert.Contains("不代表全部发货",ended.Note);
        Assert.Equal("pending", ended.Steps[^1].State);
        Assert.True(Assert.Single(ended.Branches,b=>b.Key=="delivery_ended").Current);
        order.Status = "closed";
        Assert.All(DocumentProgressState.Order(order).Steps, step => Assert.Equal("done", step.State));
    }

    [Fact]
    public void Actual_receipt_changes_the_next_step_without_closing_the_order()
    {
        var order=new SalesDocument{Status="confirmed",DeliveryStatus="fulfilled",ReceiptStatus="received"};
        var state=DocumentProgressState.Order(order);
        Assert.Contains("已全部签收",state.Summary);Assert.DoesNotContain("核对签收",state.Next);
        Assert.Equal("pending",state.Steps[^1].State);
        order.ReceiptStatus="pending";Assert.Contains("待核对签收",DocumentProgressState.Order(order).Summary);
    }

    [Fact]
    public async Task Terminal_states_do_not_invent_a_completed_business_flow()
    {
        var states = new[] {
            DocumentProgressState.Quotation(new SalesDocument { Status = "void" }),
            DocumentProgressState.Quotation(new SalesDocument { Status = "declined" }),
            DocumentProgressState.Order(new SalesDocument { Status = "cancelled" }),
            DocumentProgressState.Contract(new Contract { Status = "cancelled" }),
            DocumentProgressState.Contract(new Contract { Status = "terminated", SignedDate = new(2026,10,11) }),
            DocumentProgressState.Shipment(new Shipment { Status = "cancelled" })
        };
        foreach (var state in states)
        {
            Assert.True(state.Stopped);
            Assert.DoesNotContain(state.Steps, s => s.State == "current");
            Assert.Equal("stopped", state.Steps[^1].State);
            Assert.Single(state.Branches,b=>b.Selected);
            Assert.Single(Regex.Matches(await Render(state), "aria-current=\"step\""));
        }
    }

    [Fact]
    public async Task New_drafts_and_historical_snapshots_show_their_own_saved_state()
    {
        var drafts = new[] { DocumentProgressState.Quotation(null), DocumentProgressState.Order(null), DocumentProgressState.Contract(null), DocumentProgressState.Shipment(null) };
        Assert.All(drafts, s => { Assert.Equal("current", s.Steps[0].State); Assert.DoesNotContain(s.Steps, step => step.State == "done"); });
        var accepted = new SalesDocument { Status = "accepted", OrderId = Guid.NewGuid() };
        Assert.All(DocumentProgressState.Quotation(accepted).Steps, step => Assert.Equal("done", step.State));
        accepted.Status = "issued";
        var historical = DocumentProgressState.Quotation(accepted);
        Assert.Equal("pending", historical.Steps[^1].State);
        Assert.Equal("current",historical.Steps[1].State);
        Assert.Contains("class=\"progress-history\"", await Render(historical, true));
    }

    [Fact]
    public async Task Loan_progress_counts_returns_and_keeps_closed_loans_distinct()
    {
        var loan = new Loan { DueDate = BusinessDate.Today.AddDays(-1), Lines = [
            new() { Quantity = 3, Returned = 3, Unit = "只" }, new() { Quantity = 2, Returned = 1, Unit = "台" }
        ] };
        var open = DocumentProgressState.Loan(loan);
        Assert.Equal("已逾期", open.Summary);
        Assert.Equal("current", open.Steps[^1].State);
        Assert.Contains("1 / 2", await Render(open));

        loan.Status = LoanStatuses.Closed;
        var closed = DocumentProgressState.Loan(loan);
        Assert.Equal("已结束", closed.Summary);
        Assert.Equal("stopped", closed.Steps[^1].State);
        Assert.Equal("1 / 2", closed.Quantity);

        loan.Status = LoanStatuses.Returned;
        loan.Lines[1].Returned = 2;
        var returned = DocumentProgressState.Loan(loan);
        Assert.Equal("已归还", returned.Summary);
        Assert.Equal("done", returned.Steps[^1].State);
        Assert.Equal("2 / 2", returned.Quantity);
    }

    static async Task<string> Render(DocumentProgressState state, bool historical = false)
    {
        using var text = new UiText(null!, null!, new LanguageNotifications(), new Js(), NullLogger<UiText>.Instance);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(text).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () => WebUtility.HtmlDecode((await renderer.RenderComponentAsync<DocumentProgress>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["State"] = state, ["Historical"] = historical }))).ToHtmlString()));
    }
    sealed class Js : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string id, object?[]? args) => ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string id, CancellationToken token, object?[]? args) => InvokeAsync<T>(id, args);
    }
}
