namespace MonoFlow.Domain;

public sealed class RuleViolation(string message,string code="rule_rejected") : Exception(message){public string Code{get;}=code;}
public enum DataScope { Owner, Business, Delivery, All }
public record Grant(string Permission, DataScope Scope);
public record ResourceAccess(Guid CompanyId, Guid OwnerId, IReadOnlySet<Guid>? BusinessUsers = null, IReadOnlySet<Guid>? DeliveryUsers = null)
{ public IReadOnlyList<ResourceAccess>? AdditionalSources {get;init;} }
public record Actor(Guid Id, Guid CompanyId, string Name, bool Active, IReadOnlyList<Grant> Grants)
{
    public Guid? CustomerId { get; init; }
    public bool IsCustomer => CustomerId.HasValue;
    bool Allowed(string permission) => !IsCustomer || permission == "knowledge.view";
    public bool Can(string permission, ResourceAccess resource) => Allowed(permission) && Active && CompanyId == resource.CompanyId && (resource.AdditionalSources?.All(source=>Can(permission,source))??true) && Grants.Any(g => g.Permission == permission && (g.Scope switch
    {
        DataScope.All => true,
        DataScope.Owner => resource.OwnerId == Id,
        DataScope.Business => resource.OwnerId == Id || resource.BusinessUsers?.Contains(Id) == true,
        DataScope.Delivery => resource.DeliveryUsers?.Contains(Id) == true,
        _ => false
    }));
    public bool Has(string permission) => Allowed(permission) && Active && Grants.Any(g => g.Permission == permission);
    public void Require(string permission, ResourceAccess? resource = null)
    {
        if (!(resource is null ? Has(permission) : Can(permission, resource))) throw new RuleViolation("没有执行此操作的权限，或记录不在授权范围内。","access_denied");
    }
}
public static class PermissionCatalog
{
    public static readonly (string Code, string Label, bool Scoped)[] All =
    [
        ("order.recording.correct", "纠正销售订单录入", true),
        ("contract.recording.correct", "纠正合同录入", true),
        ("shipment.recording.correct", "纠正发货单录入", true),
        ("loan.recording.correct", "纠正租借台账录入", true),
        ("customer.delete", "删除或停用客户", true),
        ("product.delete", "删除或停用产品资料", false),
        ("quotation.delete", "删除报价草稿", true),
        ("order.delete", "删除直接订单草稿", true),
        ("contract.delete", "删除合同草稿", true),
        ("shipment.delete", "删除待发货单或已取消发货单", true),
        ("contract.view", "查看合同", true), ("contract.write", "维护合同草稿", true), ("contract.amount.read", "查看合同金额与条款", true),
        ("contract.invoice.write","登记合同开票",true), ("contract.invoice.reverse","冲销合同开票",true),
        ("contract.receipt.write","登记合同回款",true), ("contract.receipt.reverse","冲销合同回款",true),
        ("contract.amount.override", "调整合同约定总额并记录差异", true), ("contract.cancel", "取消未签署合同", true), ("contract.approve", "批准合同", true), ("contract.sign", "登记合同签署", true), ("contract.archive", "归档合同", true), ("contract.attachment.read", "查看合同附件", true), ("contract.attachment.upload", "上传合同附件", true), ("contract.attachment.remove", "移除合同普通附件", true),
        ("order.service.complete", "确认与撤销服务完成", true),
        ("shipment.view", "查看发货单", true), ("shipment.write", "准备发货与取消草稿", true), ("shipment.confirm", "确认实际发货", true), ("shipment.release", "批准销售先行发货", true), ("shipment.overage.release", "批准订单超发及随货附加行", true), ("shipment.receive", "登记签收", true), ("shipment.correct", "批准发货冲正", true),
        ("shipment.attachment.read", "查看发货附件", true), ("shipment.attachment.upload", "上传发货附件", true), ("shipment.attachment.remove", "移除发货普通附件", true),
        ("loan.view", "查看租借台账", true), ("loan.write", "登记与维护租借台账", true), ("loan.return", "登记归还与结束租借", true), ("loan.delete", "删除未归还的租借记录", true),
        ("system.maintenance", "执行维护与重试后台事件", false), ("system.backup", "管理备份与隔离恢复演练", false), ("system.sqlfix", "执行紧急数据修复语句", false),
        ("system.document.delete", "特殊删除已流转单据", false),
        ("business.setting", "管理业务配置（签约主体与单据流程）", false),
        ("system.setting", "管理品牌、显示与默认语言", false), ("system.number", "管理单据编号规则与年度", false),
        ("system.delivery", "配置发货条件", false),
        ("quotation.view", "查看报价单", true), ("quotation.write", "保存报价草稿", true),
        ("quotation.amount.read", "查看报价金额", true), ("quotation.price.override", "调整报价价格与整单优惠", true),
        ("quotation.discount.approve", "复核报价优惠", true), ("quotation.issue", "发布报价", true),
        ("quotation.accept", "记录报价接受或拒绝", true), ("quotation.convert", "报价转订单", true),
        ("order.replace", "创建关联替代订单", true), ("order.terminate", "终止剩余交付", true), ("order.reopen", "办理关闭后纠错", true), ("contract.terminate", "登记已签合同解除", true), ("shipment.return", "登记实际退货", true),
        ("order.receipt.write","登记订单回款",true), ("order.receipt.reverse","冲销订单回款",true),
        ("order.invoice.write","登记订单开票",true), ("order.invoice.reverse","冲销订单开票",true),
        ("order.view", "查看销售订单", true), ("order.amount.read", "查看订单金额", true),
        ("order.price.override", "调整直接订单价格与整单优惠", true), ("order.discount.approve", "复核直接订单优惠", true),
        ("order.write", "创建订单与维护交付资料", true), ("order.confirm", "确认销售订单", true), ("order.cancel", "取消未履约订单", true), ("order.close", "关闭已完成订单", true),
        ("quotation.attachment.read", "查看报价附件", true), ("quotation.attachment.upload", "上传报价附件", true), ("quotation.attachment.remove", "移除报价普通附件", true),
        ("order.attachment.read", "查看订单附件", true), ("order.attachment.upload", "上传订单附件", true), ("order.attachment.remove", "移除订单普通附件", true),
        ("document.flow.act", "办理自定义审核与阶段流转", true),
        ("document.comment", "编写本人商业评论", true),
        ("document.share", "业务协作与交接", true),
        ("deliverywork.assign", "指派无金额交付待办", true), ("deliverywork.complete", "完成本人交付待办", true),
        ("workitem.assign", "指派与管理商务待办", true), ("workitem.complete", "处理本人商务待办", true),
        ("customer.view", "查看客户", true), ("customer.write", "维护客户", true),
        ("product.view", "查看产品与型号", false), ("product.write", "维护产品与分类", false),
        ("product.alias.submit", "提交产品叫法", false), ("product.alias.review", "审核产品别名", false),
        ("product.price.read", "查看 SKU 价格", false), ("product.price.write", "维护 SKU 价格", false),
        ("knowledge.view", "查看知识资料", false), ("knowledge.write", "上传与维护本人知识资料", false), ("knowledge.remove", "移除本人知识资料", false), ("knowledge.publish", "发布或撤回本人客户资料", false),
        ("template.manage", "上传、整理与试打打印模板", false),
        ("template.publish", "发布或停用打印模板", false),
        ("template.use", "使用已发布打印模板", false),
        ("contract.print", "打印与导出合同", true), ("quotation.print", "打印与导出报价单", true), ("shipment.print", "打印与导出发货单", true),
        ("system.model", "配置 Agent 模型与策略", false),
        ("system.user", "管理用户", false), ("system.role", "管理角色与授权", false),
        ("system.audit", "查看审计日志", false), ("system.info", "查看运行状态", false)
    ];
    public static IReadOnlyList<DataScope> AllowedScopes(string code)
    {
        var p = All.SingleOrDefault(x => x.Code == code);
        if (p == default) throw new RuleViolation("功能或数据范围无效。");
        if (!p.Scoped) return [DataScope.All];
        if(code=="document.flow.act")return [DataScope.Owner,DataScope.Business,DataScope.Delivery,DataScope.All];
        if(code.StartsWith("deliverywork."))return [DataScope.Delivery,DataScope.All];
        if (code.StartsWith("shipment.") && code != "shipment.view") return [DataScope.Owner, DataScope.Delivery, DataScope.All];
        if (code.StartsWith("loan.")) return [DataScope.Owner, DataScope.All];
        if (code is "order.view" or "shipment.view") return [DataScope.Owner, DataScope.Business, DataScope.Delivery, DataScope.All];
        return [DataScope.Owner, DataScope.Business, DataScope.All];
    }
    public static void Validate(IReadOnlyList<Grant> grants)
    {
        if (grants.Select(g => g.Permission).Distinct().Count() != grants.Count) throw new RuleViolation("同一角色的功能授权不能重复。");
        foreach (var g in grants)
            if (!AllowedScopes(g.Permission).Contains(g.Scope)) throw new RuleViolation("功能或数据范围无效。");
    }
}
