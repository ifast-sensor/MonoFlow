using MonoFlow.Domain;
namespace MonoFlow.Application;

public static class RoleAuthorization
{
    public static readonly (string Key, string Label)[] Modules = [
        ("customer","客户"),("product","产品"),("quotation","报价单"),("order","销售订单"),
        ("contract","合同"),("settlement","回款与开票"),("shipment","发货单"),("loan","租借台账"),("collaboration","业务协作"),("template","打印模板"),
        ("knowledge","知识资料"),("access","用户与权限"),("business","业务设置"),("agent","Agent 设置"),("system","系统设置")];
    // One editor row per operation, keeping the two persisted grants and their scopes independent.
    public sealed record PermissionRow(string Code, string Label, string[] Codes);
    static readonly (string Action, string Label)[] SettlementRows = [
        ("receipt.write","登记回款"), ("receipt.reverse","冲销回款"),
        ("invoice.write","登记开票"), ("invoice.reverse","冲销开票")];
    public static readonly PermissionRow[] Rows = PermissionCatalog.All
        .Where(p => Module(p.Code) != "settlement")
        .Select(p => new PermissionRow(p.Code, p.Label, [p.Code]))
        .Concat(SettlementRows.Select(p => new PermissionRow("settlement."+p.Action, p.Label,
            ["order."+p.Action, "contract."+p.Action]))).ToArray();

    public static int SelectedCount(RoleInfo role)
    {
        var codes = role.Grants.Select(g => g.Permission).ToHashSet();
        return Rows.Count(row => row.Codes.Any(codes.Contains));
    }

    public static string Module(string code) => code switch {
        _ when SettlementRows.Any(p => code=="order."+p.Action || code=="contract."+p.Action) => "settlement",
        _ when code.StartsWith("deliverywork.")=>"shipment",
        "system.user" or "system.role" or "system.audit" or "system.document.delete" => "access", "system.model" => "agent",
        "business.setting" or "system.number" or "system.delivery" or "document.flow.act" => "business",
        _ when code.StartsWith("document.") || code.StartsWith("workitem.") => "collaboration",
        _ => code.Split('.')[0]
    };
    public static string Category(string code) => code switch {
        _ when code.EndsWith(".delete") || code.EndsWith(".remove") => "删除与移除",
        _ when code.Contains(".attachment.") => "附件",
        _ when code.Contains(".amount.") || code.Contains(".price.") || code.Contains(".discount.") => "金额与价格",
        _ when code.EndsWith(".view") || code is "system.info" or "system.audit" => "查看",
        _ when code.EndsWith(".write") || code.EndsWith(".manage") => "维护",
        _ => "业务操作"
    };
    public static int SortOrder(string code) => Category(code) switch { "查看"=>0,"维护"=>1,"业务操作"=>2,"金额与价格"=>3,"附件"=>4,_=>5 };
    public static string ScopeLabel(DataScope scope) => scope switch {
        DataScope.Owner=>"本人负责",DataScope.Business=>"业务相关",DataScope.Delivery=>"交付相关",_=>"全部数据"
    };
    // Only the caller's explicitly displayed codes participate. Existing scopes never change.
    public static void Select(RoleInfo role, IEnumerable<string> displayedCodes, bool selected)
    {
        var codes=displayedCodes.Distinct().ToArray();
        foreach(var code in codes) _ = PermissionCatalog.AllowedScopes(code);
        foreach(var code in codes) {
            if(!selected) role.Grants.RemoveAll(g=>g.Permission==code);
            else if(role.Grants.All(g=>g.Permission!=code)) role.Grants.Add(new(code,PermissionCatalog.AllowedScopes(code)[0]));
        }
    }
}
public sealed record AgentPermissionCapability(string Label, string Description, IReadOnlyList<string> Tools);
public static class AgentPermissionCapabilities
{
    public static AgentPermissionCapability For(string code) => code switch {
        "quotation.discount.approve" or "quotation.issue" or "quotation.accept" or "order.confirm" or "contract.approve" or "contract.sign" or "shipment.confirm" or "shipment.receive" => new("确认后办理状态动作","部署策略开启后，先读取当前单据并生成独立确认卡；人工核对后复用页面业务规则执行。默认关闭，拥有权限不代表已开启。",["prepare_business_action"]),
        "knowledge.publish" => new("确认后发布或撤回","确认后发布已就绪的指定资料版本给授权客户，或撤回客户发布；需资料维护权限且为所有者。",["prepare_knowledge_access"]),
        "knowledge.write" => new("确认后维护","准备资料入库、产品关联或使用范围变更，确认后保存；客户发布需要独立发布权限。",["prepare_product_document","prepare_product_document_link","prepare_knowledge_access"]),
        "knowledge.view" => new("查询","按资料可见性检索知识片段；指定型号时仅查询该型号关联资料与通用资料，支持混合检索，向量未就绪时使用关键词。",["search_knowledge"]),
        "customer.view" => new("查询","查询可见客户；准备草稿仍需相关单据和产品权限。",["search_customers"]),
        "product.view" => new("查询","查询可见型号；价格仍受价格读取权限控制。",["search_products","search_sales_skus"]),
        "quotation.view" => new("查询","查询可见报价列表与明细。",["search_quotations","get_quotation"]),
        "order.view" => new("查询","查询可见订单列表与明细。",["search_orders","get_order"]),
        "contract.view" => new("查询","查询可见合同列表与明细。",["search_contracts","get_contract"]),
        "shipment.view" => new("查询","查询可见发货；关联订单或借用时还需对应来源查看权限。",["search_shipments","get_shipment"]),
        "loan.view" => new("查询","查询可见租借记录与明细；按本人经办或全部数据范围判断。",["search_loans","get_loan"]),
        "loan.write" => new("确认后登记","准备登记租借或修改租借资料，核对客户、经办人、明细和版本后保存；还需客户与产品查看权限，不含归还和结束租借。",["prepare_loan"]),
        "loan.return" => new("确认后登记归还","准备登记归还或结束租借，核对未还数量和日期后保存；只登记数量，不恢复库存或订单交付。",["prepare_loan_return","prepare_loan_close"]),
        "contract.write" => new("确认后保存草稿","准备新合同或修改已有合同草稿，核对明细或前后差异后保存；需合同金额权限，新建还需订单权限，不含批准或签署。",["prepare_contract","prepare_contract_update"]),
        "shipment.write" => new("确认后保存待发货单","准备新发货单或修改待发货单，核对明细及前后差异后保存；复用交付范围，不读取价格，不含确认实际发货。",["prepare_shipment","prepare_shipment_update"]),
        "quotation.write" => new("确认后保存草稿","准备新报价或修改报价草稿，核对前后金额并清除旧优惠复核；调价仍受独立权限控制。",["prepare_quotation","prepare_quotation_update"]),
        "order.write" => new("确认后保存草稿","准备新订单或修改订单草稿，包括报价来源订单；保留原报价，确认后冻结成交内容，调价与复核权限独立。",["prepare_order","prepare_order_update"]),
        "product.price.read" => new("字段与价格约束","查看默认及其他 SKU 的未税单价、阶梯价和价格版本；也是按 SKU 标准价准备报价或订单的前提。单据金额仍由对应单据权限控制。",["search_products","search_sales_skus","get_product","get_products","prepare_quotation","prepare_order"]),
        "product.price.write" => new("确认后维护 SKU 价格","准备指定 SKU 的固定单价、阶梯价或清除价目，需同时查看产品和 SKU 价格；可随新建销售规格一起核对。更新价目不修改已有单据成交价格。",["prepare_sku_prices","prepare_product_specifications"]),
        "product.delete" => new("确认后删除 SKU","小易可准备删除非默认 SKU，需同时查看产品；确认后从新单可选规格中移除，已有单据保留快照。不提供型号删除工具。",["prepare_sku_delete"]),
        "quotation.amount.read" => new("字段与价格约束","控制报价查询的金额字段；也是准备报价草稿的前提。",["search_quotations","get_quotation","prepare_quotation"]),
        "order.amount.read" => new("字段与价格约束","控制订单查询的金额字段；也是准备订单草稿的前提。",["search_orders","get_order","prepare_order"]),
        "contract.archive" => new("合同归档与结清复核","按合同范围归档及复核结清。冲销归档合同还要有冲销权限。",["prepare_business_action","prepare_contract_archive","prepare_receipt"]),
        "order.invoice.write" => new("登记订单开票","可确认历史已开票金额并分次登记订单开票。主合同生效后使用合同权限。",["prepare_invoice"]),
        "order.invoice.reverse" => new("冲销订单开票","按订单范围冲销误录的开票记录。",["prepare_invoice"]),
        "order.receipt.write" => new("登记订单回款","可确认历史已收金额并分次登记订单回款。主合同生效后使用合同权限。",["prepare_receipt"]),
        "order.receipt.reverse" => new("冲销订单回款","按订单范围冲销误录的回款记录。",["prepare_receipt"]),
        "contract.invoice.write" => new("登记开票","可确认历史已开票金额并分次登记合同开票。需有合同及金额查看权限。",["prepare_invoice"]),
        "contract.invoice.reverse" => new("冲销开票","填写原因冲销误录的整笔开票，保留原记录。",["prepare_invoice"]),
        "contract.receipt.write" => new("登记回款","可确认历史已收金额并分次登记合同回款。需有合同及金额查看权限。",["prepare_receipt"]),
        "contract.receipt.reverse" => new("冲销回款","填写原因冲销原回款或历史已收金额，保留流水和审计。已归档合同还须具备归档权限。",["prepare_receipt"]),
        "contract.amount.read" => new("字段与价格约束","控制合同查询中的金额与商业条款。",["search_contracts","get_contract","prepare_contract","prepare_contract_update"]),
        "quotation.price.override" => new("字段与价格约束","准备报价时校验价格调整和整单优惠权限，不代表优惠已批准。",["prepare_quotation","prepare_quotation_update"]),
        "order.price.override" => new("字段与价格约束","准备或修改订单草稿时校验价格调整和整单优惠权限，不代表优惠已批准。",["prepare_order","prepare_order_update"]),
        _ => new("未接入","此功能目前通过页面操作，小易尚未开放对应工具。",[])
    };
}
