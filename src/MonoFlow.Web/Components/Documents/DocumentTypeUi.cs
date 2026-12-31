namespace MonoFlow.Web.Components.Documents;

public static class DocumentTypeUi
{
    // 列表、详情和工作区页签从同一个路由前缀取得单据身份。
    public static string KindFromPath(string? path) => Kind((path??"").Split('?', '#')[0].Trim('/').Split('/')[0]);
    public static string IconKey(string? kind) => Kind(kind) == "quotation" ? "quote" : Kind(kind);
    public static string Kind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "quotation" or "quotations" or "quote" => "quotation",
        "order" or "orders" => "order",
        "contract" or "contracts" => "contract",
        "shipment" or "shipments" => "shipment",
        "loan" or "loans" => "loan",
        _ => ""
    };
    public static string Url(string kind,Guid id)=>$"/{(Kind(kind) switch{"quotation"=>"quotations","order"=>"orders","contract"=>"contracts","shipment"=>"shipments","loan"=>"loans",_=>throw new ArgumentException("Unsupported document kind",nameof(kind))})}/{id}";
    public static string Css(string? kind) => Kind(kind) is { Length: > 0 } key ? "doc-kind-" + key : "";
    public static string LabelKey(string? kind) => Kind(kind) switch
    {
        "quotation" => "报价",
        "order" => "订单",
        "contract" => "合同",
        "shipment" => "发货",
        "loan" => "租借",
        _ => ""
    };
    public static string TitleKey(string? kind) => Kind(kind) switch
    {
        "quotation" => "报价单",
        "order" => "销售订单",
        "contract" => "合同",
        "shipment" => "发货单",
        "loan" => "借用单",
        _ => ""
    };
}
