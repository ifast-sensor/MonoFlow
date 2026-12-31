using MonoFlow.Domain;

namespace MonoFlow.Web;

public sealed record InternalTab(string Path, string Label, string Permission = "")
{
    public string Id => "internal-tab-" + Path.Replace('/', '-');
    public string PanelId => Id + "-panel";
}

public sealed record InternalTabGroup(string Key, string Label, string SelectedPath, IReadOnlyList<InternalTab> Items)
{
    public InternalTab Selected => Items.Single(x => x.Path == SelectedPath);
}

// Routes remain bookmarkable. Only sibling views share an internal tab group; commands and
// new/detail records retain their own navigation and workspace-draft lifetime.
public static class InternalTabRoutes
{
    public static InternalTabGroup? Match(string path, Actor? actor = null, bool filterPermissions = false)
    {
        var uri = new Uri(new Uri("https://workspace.local/"), path.TrimStart('/'));
        var current = uri.AbsolutePath.Trim('/');
        if(current is "orders" or "quotations" or "contracts" or "shipments" or "loans"&&Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("customer",out var customer)&&Guid.TryParse(customer,out _))return null;
        if(current is "shipments" or "contracts"&&Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("order",out var source)&&Guid.TryParse(source,out _))return null;
        if(current=="shipments"&&Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("loan",out var loan)&&Guid.TryParse(loan,out _))return null;
        InternalTabGroup? Group(string key, string label, params InternalTab[] tabs)
        {
            var visible = tabs.Where(t => !filterPermissions || t.Permission.Length == 0 || t.Permission.Split('|').Any(p=>actor?.Has(p)==true)).ToArray();
            return visible.Any(t => t.Path == current) ? new(key, label, current, visible) : null;
        }
        var parts = current.Split('/');
        if (parts.Length >= 2 && Guid.TryParse(parts[1], out var id))
        {
            var root = $"{parts[0]}/{id:D}";
            if (parts[0] == "products") return Group($"products:{id:D}", "产品与服务",
                new(root, "基本资料", "product.view"), new(root + "/parameters", "技术参数", "product.view"), new(root + "/specifications", "销售规格与价格", "product.view"),
                new(root + "/images", "产品图片", "product.view"), new(root + "/aliases", "别名与识别", "product.view"),
                new(root + "/documents", "产品资料", "knowledge.view"));
            if (parts[0] == "customers")
            {
                var tabs = new List<InternalTab> { new(root, "业务概览", "customer.view"), new(root + "/profile", "客户资料", "customer.view") };
                if (actor?.IsCustomer != true) tabs.Add(new(root + "/activities", "沟通记录", "customer.view"));
                tabs.Add(new(root + "/collaboration", "协作与交接", "customer.view"));
                return Group($"customers:{id:D}", "客户", tabs.ToArray());
            }
            return null;
        }
        return parts[0] switch
        {
            "quotations" => Group("quotations", "报价单", new("quotations", "报价单", "quotation.view"), new("quotations/templates", "打印模板", "template.manage")),
            "contracts" => Group("contracts", "合同单", new("contracts", "合同单", "contract.view"), new("contracts/templates", "打印模板", "template.manage")),
            "shipments" => Group("shipments", "发货单", new("shipments", "发货单", "shipment.view"), new("shipments/templates", "打印模板", "template.manage")),
            "tasks" or "notifications" => Group("tasks", "待办与通知", new("tasks", "待办"), new("notifications", "通知")),
            "products" => Group("products", "产品与服务", new("products", "产品与服务", "product.view"), new("products/aliases", "别名与识别", "product.view")),
            "settings" => Group("access", "用户与权限", new("settings", "用户", "system.user"), new("settings/roles", "角色", "system.role"), new("settings/functions", "功能权限", "system.role"), new("settings/audit", "审计日志", "system.audit")),
            "agent" => Group("agent", "Agent 设置", new("agent/models", "模型端点", "system.model"), new("agent/policy", "运行策略", "system.model"), new("agent/knowledge", "知识检索", "system.model")),
            "system" when current is "system/signing-parties" or "system/numbers" or "system/flows" or "system/delivery" =>
                Group("business", "业务设置", new("system/signing-parties", "我方签约主体", "business.setting"), new("system/numbers", "单据编号", "system.number"), new("system/flows", "单据流程", "business.setting"), new("system/delivery", "发货条件", "system.delivery")),
            "system" => Group("system", "系统设置", new("system", "运行概览", "system.info"), new("system/document-processing", "任务与处理", "system.info|system.setting"), new("system/operations", "存储与维护", "system.info"), new("system/backups", "备份与恢复", "system.backup"), new("system/display", "品牌与显示", "system.setting")),
            _ => null
        };
    }
}
