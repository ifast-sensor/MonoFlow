using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

// Circuit-scoped generation: pages can refresh stale snapshots after reconnect
// without reloading the browser or replaying an in-flight business operation.
public sealed class CircuitConnectionState : Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler
{
    long revision;
    public long Revision => Interlocked.Read(ref revision);
    public override Task OnConnectionUpAsync(Microsoft.AspNetCore.Components.Server.Circuits.Circuit circuit,CancellationToken cancellationToken)
    {Interlocked.Increment(ref revision);return Task.CompletedTask;}
}

public sealed class CircuitUser(AuthenticationStateProvider authentication,IAuthenticationService sessions,SessionStatus? status=null) : ICurrentUser
{
    public async Task<Guid> GetIdAsync() => (await IdentityAsync()).UserId;
    public async Task<AgentRunIdentity> SnapshotAsync()=>SessionLifetime.Identity((await authentication.GetAuthenticationStateAsync()).User);
    public async Task<AgentRunIdentity> IdentityAsync(IWorkspace? workspace=null)
    {
        try{return await SessionLifetime.ValidateAsync(await SnapshotAsync(),sessions,workspace);}
        catch(RuleViolation ex)when(SessionErrors.Is(ex)){status?.Reject(ex);throw;}
    }
}
public sealed class WorkspaceTabs
{
    public event Action? Changed;
    public List<(string Key, string Title, string Url)> Items { get; } = [("home", "工作台", "/")];
    public static (string Key, string Title) Module(string path) => path.Split('?')[0].Split('/')[0] switch
    {
        "account" when path.Split('?')[0]=="account/weixin" => ("personal-weixin", "个人微信"),
        "account" when path.Split('?')[0]=="account/agent-access" => ("agent-access", "Agent 接入"),
        "quotations" => ("quotations", "报价单"),
        "contracts" => ("contracts", "合同单"),
        "shipments" => ("shipments", "发货单"),
        "loans" => ("loans", "租借台账"),
        "orders" => ("orders", "销售订单"),
        "customers" => ("customers", "客户管理"),
        "knowledge" => ("knowledge", "资料中心"),
        "products" => ("products", "产品与服务"),
        "settings" => ("access", "用户与权限"),
        "agent" => ("agent", "Agent 设置"),
        "tasks" => ("tasks", "待办与通知"),
        "notifications" => ("tasks", "待办与通知"),
        "scheduled-tasks" => ("scheduled-tasks", "自动化任务"),
        "xiaoyi" => ("xiaoyi", "小易"),
        "system" => ("system", "系统设置"),
        _ => ("home", "工作台")
    };
    public static (string Key, string Title) Group(string path)
    {
        var uri = new Uri(new Uri("https://workspace.local/"), path.TrimStart('/'));
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if(uri.AbsolutePath.TrimEnd('/')=="/system/language")return Module("");
        // Compatibility links belong to the destination module, so redirecting does not leave a system tab behind.
        if(uri.AbsolutePath.TrimEnd('/')=="/system/template-defaults")
            return Module(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("kind",out var kind)&&kind=="contract"?"contracts":kind=="shipment"?"shipments":"quotations");
        if(InternalTabRoutes.Match(path) is { Key: "business" } business) return (business.Key,business.Label);
        var module = Module(uri.AbsolutePath.Trim('/'));
        var scope = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        if(parts.Length==1&&(parts[0] is "shipments" or "contracts")&&scope.TryGetValue("order",out var parent)&&Guid.TryParse(parent,out var parentId))
            return ($"{parts[0]}:order:{parentId:D}",parts[0]=="shipments"?"订单发货记录":"订单合同");
        if(parts.Length==1&&parts[0]=="shipments"&&scope.TryGetValue("loan",out var loanSource)&&Guid.TryParse(loanSource,out var loanId))
            return ($"shipments:loan:{loanId:D}","租借发货记录");
        if(parts.Length==1&&(parts[0] is "orders" or "quotations" or "contracts" or "shipments" or "loans")&&scope.TryGetValue("customer",out var customerSource)&&Guid.TryParse(customerSource,out var customerId))
            return ($"{parts[0]}:customer:{customerId:D}","客户 · "+module.Title);
        if(parts.Length==1&&parts[0]=="knowledge"&&scope.TryGetValue("product",out var product)&&Guid.TryParse(product,out var productId))
            return ($"knowledge:product:{productId:D}","产品资料检索");
        if (parts.Length < 2 || !new[]{"quotations","orders","contracts","shipments","loans","customers","products","knowledge"}.Contains(parts[0])) return module;
        if (Guid.TryParse(parts[1], out var id)) return ($"{parts[0]}:{id:D}", module.Title);
        if (parts[1] != "new") return module;
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        var token = query.TryGetValue("draft", out var draft) && Guid.TryParse(draft, out var temporary) ? temporary.ToString("D") : "default";
        var order = query.TryGetValue("order", out var source) && Guid.TryParse(source, out var orderId) ? orderId.ToString("D") : "";
        if(parts[0]=="shipments"&&query.TryGetValue("loan",out var loanDraft)&&Guid.TryParse(loanDraft,out var loanDraftId))return ($"shipments:new:{token}:loan:{loanDraftId:D}","新建发货单");
        return ($"{parts[0]}:new:{token}:{order}", parts[0] switch{"products"=>"新建产品或服务","customers"=>"新建客户","knowledge"=>"上传资料",_=>"新建"+module.Title});
    }
    public void Title(string key, string title)
    {
        var index = Items.FindIndex(x => x.Key == key);
        if (index >= 0 && Items[index].Title != title){Items[index] = (key, title, Items[index].Url);Changed?.Invoke();}
    }
    public void Replace(string oldKey, string path)
    {
        var index = Items.FindIndex(x => x.Key == oldKey);
        var group = Group(path); Items.RemoveAll(x => x.Key == group.Key && x.Key != oldKey);
        if (index >= Items.Count) index = Items.Count;
        Items.RemoveAll(x => x.Key == oldKey);
        Items.Insert(Math.Min(index < 0 ? Items.Count : index, Items.Count), (group.Key, group.Title, "/" + path.TrimStart('/')));
    }
    public void Visit(string path)
    {
        var group = Group(path); var index = Items.FindIndex(x => x.Key == group.Key);
        var tab = (group.Key, group.Title, "/" + path);
        if (index < 0) Items.Add(tab); else Items[index] = (group.Key, Items[index].Title, tab.Item3);
    }
}
