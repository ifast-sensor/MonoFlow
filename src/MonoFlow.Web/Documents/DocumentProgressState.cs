using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web.Components.Loans;
using MonoFlow.Web.Components.Shared;

namespace MonoFlow.Web;

public sealed record DocumentProgressStep(string Key, string Label, string State, string Detail = "");
public sealed record DocumentProgressBranch(string Key, string From, string Label, bool Selected, bool Current = false, bool Done = false);
public sealed record DocumentProgressState(string Kind, string Summary, IReadOnlyList<DocumentProgressStep> Steps, string Note = "", string Next = "", bool Stopped = false)
{
    public IReadOnlyList<DocumentProgressBranch> Branches { get; init; } = [];
    public string Quantity { get; init; } = "";
    public string QuantityLabel { get; init; } = "";

    public static DocumentProgressState FromFlow(DocumentFlowView view,DocumentProgressState facts)
    {
        var definition=view.Definition;var current=view.Instance.Stage;var trail=new List<string>{definition.Start};
        foreach(var e in view.Events.Where(e=>e.Action!="initialize")) {var at=trail.IndexOf(e.To);if(at>=0)trail.RemoveRange(at+1,trail.Count-at-1);else trail.Add(e.To);}
        var stage=definition.Stages.Single(s=>s.Key==current);var visited=trail.ToHashSet();
        bool Done(DocumentFlowStage s)=>s.Key!=current&&(visited.Contains(s.Key)||(s.Key==s.Status&&facts.Steps.Any(p=>p.Key==s.Key&&p.State=="done")));
        string Source(DocumentFlowStage branch){var parent=definition.Transitions.FirstOrDefault(t=>t.To==branch.Key&&t.From!=t.To)?.From??definition.Start;for(var i=0;i<definition.Stages.Count&&definition.Stages.Single(s=>s.Key==parent).Branch;i++)parent=definition.Transitions.FirstOrDefault(t=>t.To==parent&&t.From!=parent)?.From??definition.Start;return parent;}
        return new(definition.Kind,definition.StageLabel(stage),definition.Stages.Where(s=>!s.Branch).Select(s=>new DocumentProgressStep(s.Key,definition.StageLabel(s),s.Key==current?(s.Terminal?"done":"current"):Done(s)?"done":"pending")).ToArray(),facts.Note,stage.NextHint.Length>0?stage.NextHint:view.Actions.Any(a=>a.Suggested)?string.Join(" / ",view.Actions.Where(a=>a.Suggested).Select(a=>a.Label)):facts.Next,stage.Branch&&stage.Terminal){
            Branches=definition.Stages.Where(s=>s.Branch).Select(s=>new DocumentProgressBranch(s.Key,Source(s),definition.StageLabel(s),s.Key==current||Done(s),s.Key==current,Done(s)||s.Key==current&&s.Terminal)).ToArray(),Quantity=facts.Quantity,QuantityLabel=facts.QuantityLabel};
    }
    public static DocumentProgressState PreviewFlow(DocumentFlowDefinition definition,string current)
    {
        var view=new DocumentFlowView(new(definition.Kind,Guid.Empty),definition,new(){Stage=current},[],[]);return FromFlow(view,new(definition.Kind,"",[]));
    }
    public static DocumentProgressState Quotation(SalesDocument? document)
    {
        var state = document?.Status switch {
            null => Flow("quotation", 0, "报价草稿尚未保存", "保存报价草稿"),
            "draft" => Flow("quotation", 0, "报价草稿", "发布报价", document.NeedsReview && document.ReviewedBy is null ? "发布前须完成优惠复核。" : ""),
            "issued" => Flow("quotation", 1, "报价已发布", "记录客户接受或拒绝"),
            "accepted" => Flow("quotation", 2, "客户已接受报价", complete: true),
            "declined" => Stop("quotation", 2, "客户已拒绝报价", "declined"),
            "void" => Stop("quotation", 1, "报价已作废", "void", "作废前的具体办理顺序以版本与办理记录为准。"),
            _ => Unknown("quotation", document.Status)
        };
        return state;
    }

    public static DocumentProgressState Order(SalesDocument? document)
    {
        if (document is null) return Flow("order", 0, "订单草稿尚未保存", "保存订单草稿");
        DocumentProgressState state;
        if (document.Status == "draft") state = Flow("order", 0, "订单草稿", "确认订单", ReviewNote(document));
        else if (document.Status == "cancelled") state = Stop("order", 1, "订单已取消", "cancelled", "取消前的具体办理顺序以办理记录为准。");
        else if (document.Status == "closed") state = Flow("order", 3, "订单已关闭", complete: true);
        else if (document.Status != "confirmed") state = Unknown("order", document.Status);
        else if (document.DeliveryStatus == "delivery_ended") state = Flow("order", 2, "剩余交付已终止", "核对签收与未结事项，再关闭订单", "剩余交付已终止，不代表全部发货。") with {
            Steps = Flow("order", 2, "").Steps.Select(s => s.Key == "delivery" ? s with { State = "done", Detail = "交付已结束" } : s).ToArray()
        };
        else state = document.DeliveryStatus switch {
            "fulfilled" when document.ReceiptStatus == "received" => Flow("order", 2, "已全部签收，待核对关闭", "核对未结事项，再关闭订单", "签收记录已保存；关闭前请核对收款、验收和其他未结事项。", detail: "全部签收"),
            "fulfilled" => Flow("order", 2, "已全部发货，待核对签收", "核对签收与未结事项，再关闭订单", "全部发货不代表已签收或已关闭。", detail: "全部发货"),
            "partial" => Flow("order", 2, "部分发货，继续交付", "继续准备发货", detail: "部分发货"),
            _ => Flow("order", 1, "订单已确认，待发货", "准备发货")
        };
        if(document.Status=="confirmed"&&document.DeliveryStatus=="delivery_ended"&&document.ReceiptStatus=="received")
            state=state with{Next="核对未结事项，再关闭订单",Note="剩余交付已终止，已发批次已签收。请核对其他未结事项后关闭订单。"};
        if (document.DeliveryStatus == "delivery_ended" && document.Status is "confirmed" or "closed") state = state with {
            Branches = state.Branches.Select(b => b.Key == "delivery_ended" ? b with { Selected = true, Current = document.Status == "confirmed" } : b).ToArray(),
            Steps = state.Steps.Select(s => s.Key == "delivery" ? s with { State = "done", Detail = "交付已结束" } : s).ToArray()
        };
        if (document.Lines.Count == 0 || document.Status is "draft" or "cancelled") return state;
        var units = document.Lines.Select(l => l.Unit).Distinct().ToArray();
        var total = document.Lines.Sum(l => l.Quantity); var shipped = document.Lines.Sum(l => l.ShippedQuantity);
        return state with {
            QuantityLabel = units.Length == 1 ? "有效已发" : "发货完成明细",
            Quantity = units.Length == 1 && total > 0
                ? $"{BusinessNumberFormatter.Quantity(shipped)} / {BusinessNumberFormatter.Quantity(total)} {units[0]} · {Math.Round(shipped * 100 / total):0}%"
                : $"{document.Lines.Count(l => l.ShippedQuantity >= l.Quantity)} / {document.Lines.Count}"
        };
    }

    public static DocumentProgressState Contract(Contract? contract) => contract?.Status switch {
        null => Flow("contract", 0, "合同草稿尚未保存", "保存合同草稿"),
        "draft" => Flow("contract", 0, "合同草稿", "批准合同"),
        "approved" => Flow("contract", 1, "合同已批准", "登记合同签署"),
        "signed" => Flow("contract", 2, "合同已签署", "归档合同"),
        "archived" => Flow("contract", 3, "合同已归档", complete: true),
        "cancelled" => Stop("contract", 1, "合同已取消", "cancelled", "取消前的具体办理顺序以版本与办理记录为准。"),
        "terminated" => Stop("contract", contract.SignedDate.HasValue ? 3 : 0, "合同已解除", "terminated", "原版本与签署记录保留。"),
        _ => Unknown("contract", contract.Status)
    };

    public static DocumentProgressState Shipment(Shipment? shipment) => shipment?.Status switch {
        null => Flow("shipment", 0, "发货草稿尚未保存", "保存发货单"),
        "draft" => Flow("shipment", 0, "待发货", "确认实际发货", "可先打印随货，货物实际发出后再确认发货；打印不计入已发数量。"),
        "posted" when shipment.Lines.Count > 0 && shipment.Lines.All(l => l.Effective <= 0)
            => Stop("shipment", 2, "本批发货已全部冲正", "corrected", "本批已无有效发货数量，无需登记签收。"),
        "posted" => Flow("shipment", 1, "已发货，待登记签收", "登记签收", shipment.Lines.Any(l => l.Corrected > 0) ? "本批部分数量已冲正，签收以有效发货数量为准。" : ""),
        "received" => Flow("shipment", 2, "本批已签收", complete: true),
        "cancelled" => Stop("shipment", 1, "发货单已取消", "cancelled"),
        _ => Unknown("shipment", shipment.Status)
    };

    public static DocumentProgressState Loan(Loan loan)
    {
        var closed = loan.Status == LoanStatuses.Closed;
        var returned = loan.Status == LoanStatuses.Returned;
        return new("loan", LoanUi.Summary(loan), [
            new("registered", "登记租借", "done"),
            new("returned", "登记归还", returned ? "done" : closed ? "stopped" : "current")
        ], Stopped: closed) {
            QuantityLabel = "归还完成明细",
            Quantity = loan.Lines.Count > 0 ? $"{loan.Lines.Count(line => line.Outstanding <= 0)} / {loan.Lines.Count}" : ""
        };
    }

    // Display facts only. The existing business services decide whether an action is permitted.
    static DocumentProgressState Flow(string kind, int current, string summary, string next = "", string note = "", bool complete = false, string detail = "")
    {
        var definition = DocumentFlowDefinition.Default(kind);
        return new(kind, summary, definition.Stages.Where(s=>!s.Branch).Select((s, i) => new DocumentProgressStep(s.Key, s.Label,
            complete || i < current ? "done" : i == current ? "current" : "pending", i == current ? detail : "")).ToArray(), note, next) {
            Branches = definition.Stages.Where(s=>s.Branch).Select(b => new DocumentProgressBranch(b.Key, definition.Transitions.FirstOrDefault(t=>t.To==b.Key)?.From??definition.Start, b.Label, false)).ToArray()
        };
    }
    static DocumentProgressState Stop(string kind, int knownCompleted, string summary, string selected, string note = "")
    {
        var state = Flow(kind, 0, summary, note: note);
        return state with { Stopped = true, Steps = state.Steps.Select((s, i) => s with { State = i < knownCompleted ? "done" : "stopped" }).ToArray(),
            Branches = state.Branches.Select(b => b with { Selected = b.Key == selected, Current = b.Key == selected }).ToArray() };
    }
    static DocumentProgressState Unknown(string kind, string status) => Flow(kind, 0, SalesUi.State(status)) with {
        Steps = Flow(kind, 0, "").Steps.Select(s => s with { State = "pending" }).ToArray()
    };
    static string ReviewNote(SalesDocument document) => document.NeedsReview && document.ReviewedBy is null ? "确认前须完成优惠复核。" : "";
}
