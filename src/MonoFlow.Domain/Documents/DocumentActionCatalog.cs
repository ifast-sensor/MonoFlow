namespace MonoFlow.Domain;
public sealed record DocumentBusinessAction(string Kind,string Code,string Label,string Permission,string[] Before,string After,string[] Fields,string Effect)
{public bool Suggested=>Code is "review" or "issue" or "accept" or "confirm" or "approve" or "sign" or "archive" or "post" or "receive" or "close";}
public static class DocumentActionCatalog
{
    static readonly DocumentBusinessAction[] actions=[
        new("quotation","review","优惠复核","quotation.discount.approve",["draft"],"draft",["note"],"复核当前报价优惠，后续修改需要重新复核。"),
        new("quotation","issue","发布报价","quotation.issue",["draft"],"issued",[],"发布当前已保存报价，不自动记录客户接受。"),
        new("quotation","accept","记录客户接受","quotation.accept",["issued"],"accepted",["note"],"记录客户接受事实，不自动生成订单。"),
        new("quotation","decline","记录客户拒绝","quotation.accept",["issued"],"declined",["note"],"保留客户拒绝依据。"),
        new("quotation","void","作废报价","quotation.issue",["draft","issued"],"void",["note"],"作废当前报价，保留历史版本。"),
        new("quotation","revise","新建修订版","quotation.write",["issued","accepted","declined","void"],"draft",[],"保留原版本，新版从草稿开始。"),
        new("order","observe_end","剩余交付已终止","",["confirmed"],"confirmed",[],"按真实终止数量进入剩余交付已终止阶段。"),
        new("order","observe_delivery","进入交付处理","",["confirmed"],"confirmed",[],"按实际发货事实进入交付处理。"),
        new("order","review","优惠复核","order.discount.approve",["draft"],"draft",["note"],"复核当前订单优惠，修改成交内容后须重新复核。"),
        new("order","confirm","确认销售订单","order.confirm",["draft"],"confirmed",[],"冻结成交内容并保存确认快照，交付资料可另行补充。"),
        new("order","cancel","取消订单","order.cancel",["draft","confirmed"],"cancelled",["note"],"核对未履约条件后取消，保留单据及历史。"),
        new("order","close","关闭订单","order.close",["confirmed"],"closed",["note","checked"],"核对收款、验收与线下待办；不替代财务收款凭证。"),
        new("order","reopen","关闭后纠错","order.reopen",["closed"],"confirmed",["note","checked"],"订单恢复为已确认，保留原关闭记录。"),
        new("order","terminate","终止剩余交付","order.terminate",["confirmed"],"same",["note","quantities"],"仅终止指定剩余数量，不撤销已发货事实。"),
        new("order","replace","关联替代订单","order.replace",["confirmed","cancelled"],"cancelled",["note"],"检查原订单可取消条件后创建关联替代草稿。"),
        new("contract","approve","批准合同","contract.approve",["draft"],"approved",[],"冻结本版本合同及批准正文。"),
        new("contract","sign","登记签署","contract.sign",["approved"],"signed",["date","fileId"],"登记真实签署日期与当前版本签署件。"),
        new("contract","archive","归档合同","contract.archive",["signed"],"archived",["checked"],"核对回款并明确确认全部结清，保留签署事实与原件。"),
        new("contract","cancel","取消未签合同","contract.cancel",["draft","approved"],"cancelled",["note"],"核对没有已签署历史后取消，订单不会随之取消。"),
        new("contract","revise","新建修订版","contract.write",["approved","signed","archived"],"draft",[],"保留旧版签署事实，新版从草稿开始。"),
        new("contract","terminate","登记合同解除","contract.terminate",["signed","archived"],"terminated",["note","checked","fileId"],"核对解除依据，保留原签署文件。"),
        new("shipment","observe_correction","已全部冲正","",["posted"],"posted",[],"按真实冲正数量显示本批已无有效发货数量。"),
        new("shipment","post","确认实际发货","shipment.confirm",["draft"],"posted",["date"],"增加有效已发数量，重新检查剩余量及发货条件。"),
        new("shipment","receive","登记签收","shipment.receive",["posted"],"received",["date","note"],"登记实际签收，不代表收款或验收完成。"),
        new("shipment","cancel","取消发货单","shipment.write",["draft"],"cancelled",["note"],"取消尚未实际发出的发货单。"),
        new("shipment","correct","发货冲正","shipment.correct",["posted"],"same",["note","checked","quantities"],"仅纠正未实际发出的误确认，扣减有效已发数量。"),
        new("shipment","return","登记实际退货","shipment.return",["posted","received"],"same",["date","note","quantities"],"登记已实际退回数量，保留原发货与签收事实。")
    ];
    public static bool CanPrepare(Actor actor)=>actor.Has("document.flow.act")||actions.Any(a=>a.Permission.Length>0&&actor.Has(a.Permission));
    public static IReadOnlyList<DocumentBusinessAction> For(string kind)=>actions.Where(a=>a.Kind==kind).ToArray();
    public static DocumentBusinessAction Get(string kind,string code)=>actions.SingleOrDefault(a=>a.Kind==kind&&a.Code==code)??throw new RuleViolation("该单据不支持此业务动作。");
    public static string[] Statuses(string kind)=>For(kind).SelectMany(a=>a.Before.Append(a.After)).Where(s=>s!="same").Distinct().ToArray();
}
