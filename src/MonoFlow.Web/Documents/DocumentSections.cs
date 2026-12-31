using MonoFlow.Domain;

namespace MonoFlow.Web;

public static class DocumentSections
{
    public static IReadOnlyList<InternalTab> For(Actor actor, ResourceAuthorization authorization)
    {
        var kind=authorization.Kind;
        var items = new List<InternalTab>();
        if(!authorization.Can(actor,kind+".view"))return items;
        void Add(string key, string label) => items.Add(new(kind + "-" + key, label));
        bool Can(string permission) => authorization.Can(actor,permission);
        var amounts = Can(kind + ".amount.read");
        Add("content", kind switch { "quotation" => "报价内容", "order" => "订单内容", "contract" => "合同内容", "shipment" => "发货内容", _ => throw new ArgumentOutOfRangeException(nameof(kind)) });
        if(kind == "order") Add("delivery", "交付与履约");
        if(kind == "order" && amounts && !actor.IsCustomer) Add("settlement", "回款与开票");
        if(kind == "contract" && amounts) Add("payments", actor.IsCustomer?"付款约定":"付款与回款");
        if(kind == "contract" && amounts && !actor.IsCustomer) Add("invoices", "开票记录");
        var attachments = (kind == "shipment" || amounts) && new[] { "read", "upload", "remove" }.Any(p => Can(kind + ".attachment." + p));
        var printing = kind is "quotation" or "shipment" or "contract" && actor.Has("template.use") && Can(kind + ".print") && Can(kind + ".view") && (kind=="shipment"||Can(kind+".amount.read"));
        Add("activity", kind == "shipment" ? "签收与记录" : "协作与任务");
        if(attachments || printing) Add("files", kind is "quotation" or "shipment" or "contract" ? "附件与打印" : "附件");
        return items;
    }
}
