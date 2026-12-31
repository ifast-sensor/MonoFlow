using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record DeleteItem(Guid Id, long Version);
public sealed record DeletedDocumentSource(string Kind, Guid Id, ResourceAccess Access)
{
    public string? SourceKind {get;init;}
    public bool ContainsPrices {get;init;}
    // 历史可读不等于文件仍可下载，且每次都按当前权限核验。
    public void RequireRead(Actor actor, string? permission = null, bool amounts = false)
    {
        if(Kind=="shipment"&&SourceKind is not ("order" or "loan" or "direct"))throw new RuleViolation("发货单历史来源权限无法核验。");
        var authorization=Kind=="shipment"
            ?ResourceAuthorization.ForShipmentSource(SourceKind??"",Access):ResourceAuthorization.For(Kind,Access);
        authorization.Require(actor,Kind + ".view");
        if(Kind=="shipment")
        {
            if(SourceKind=="order"){if(ContainsPrices||amounts)authorization.Require(actor,"order.amount.read");}
            else
            {
                if(ContainsPrices||amounts)throw new RuleViolation("无订单来源的发货资料不包含商业金额。");
            }
        }
        else authorization.Require(actor,Kind + ".amount.read");
        if (permission is not null) authorization.Require(actor,permission);
    }
}
public sealed record DeletePreview(Guid Id, string Label, string Reason)
{
    public bool Allowed => Reason.Length == 0;
    public string Action {get;init;}="delete";
    public string Status {get;init;}="";
    public string Explanation {get;init;}="";
    public string? RelatedUrl {get;init;}
    public string? ReasonCode {get;init;}
    public bool AdminDelete => Action == "admin_delete";
}
public static class DeleteKinds
{
    public static readonly string[] All = ["customer", "product", "quotation", "order", "contract", "shipment", "loan", "knowledge", "customer_activity"];
    // Knowledge documents are removed by their owner under knowledge.remove and keep the original file, so the
    // permission name differs from the draft kinds that share this review-and-confirm flow.
    // Loans are excluded from the Agent deletion tool: a lending record is only removable while it is still
    // open and has no return evidence, which the ledger list reviews row by row.
    public static readonly string[] AgentKinds = [..All.Where(k=>k is not ("customer_activity" or "loan")),"category","parameter"];
    public const string SpecialDeletePermission = "system.document.delete";
    public static string ViewPermission(string kind) => kind == "customer_activity" ? "customer.view" : kind + ".view";
    public static string RemovePermission(string kind) => kind switch { "knowledge" => "knowledge.remove", "customer_activity" => "customer.write", _ => kind + ".delete" };
    public static bool SupportsSpecialDelete(string kind) => kind is "quotation" or "order" or "contract" or "shipment" or "loan";
    public static bool CanRemove(Actor actor, string kind, bool allowSpecialDelete = false) =>
        actor.Has(RemovePermission(kind)) || allowSpecialDelete && SupportsSpecialDelete(kind) && actor.Has(SpecialDeletePermission);
    public static void RequireRemove(Actor actor, string kind, bool allowSpecialDelete = false)
    {
        if (!CanRemove(actor, kind, allowSpecialDelete)) throw new RuleViolation("没有执行此操作的权限，或记录不在授权范围内。", "access_denied");
    }
    public static void Validate(string kind, IReadOnlyList<DeleteItem> items)
    {
        if (!All.Contains(kind) || items.Count is < 1 or > 100 || items.Any(x => x.Id == Guid.Empty || x.Version < 1) || items.Select(x => x.Id).Distinct().Count() != items.Count)
            throw new RuleViolation("请选择当前页的 1–100 条记录。");
    }
}
public partial interface IWorkspace
{
    Task<ResourceAccess?> DeletedDocumentAccessAsync(Guid company, string kind, Guid id);
    Task<DeletedDocumentSource?> DeletedDocumentSourceAsync(Guid company, string sourceKind, Guid sourceId);
    Task<IReadOnlyList<DeletePreview>> PreviewDeleteAsync(Actor actor, string kind, IReadOnlyList<DeleteItem> items, bool allowSpecialDelete=false);
    Task DeleteAsync(Actor actor, string kind, IReadOnlyList<DeleteItem> items, IReadOnlyDictionary<Guid,string>? expectedActions=null, string? reason=null, bool allowSpecialDelete=false);
}
public sealed partial class WorkspaceService
{
    public Task<IReadOnlyList<DeletePreview>> PreviewDeleteAsync(string kind, IReadOnlyList<DeleteItem> items, bool allowSpecialDelete=false) => Run((db, actor) => PreviewDeleteWithinAsync(db, actor, kind, items, allowSpecialDelete));
    // Shared transaction boundary for the page and confirmed agent proposals. Agent and MCP callers keep the
    // default false so holding the special permission never upgrades their ordinary deletion request.
    public static Task<IReadOnlyList<DeletePreview>> PreviewDeleteWithinAsync(IWorkspace db, Actor actor, string kind, IReadOnlyList<DeleteItem> items, bool allowSpecialDelete=false)
    {
        DeleteKinds.Validate(kind, items); actor.Require(DeleteKinds.ViewPermission(kind)); DeleteKinds.RequireRemove(actor, kind, allowSpecialDelete);
        return db.PreviewDeleteAsync(actor, kind, items, allowSpecialDelete);
    }
    public Task<int> DeleteAsync(string kind, IReadOnlyList<DeleteItem> items,IReadOnlyDictionary<Guid,string>? expectedActions=null, string? reason=null, bool allowSpecialDelete=false) => Run((db, actor) => DeleteWithinAsync(db, actor, kind, items, expectedActions, reason, allowSpecialDelete));
    public static async Task<int> DeleteWithinAsync(IWorkspace db, Actor actor, string kind, IReadOnlyList<DeleteItem> items, IReadOnlyDictionary<Guid,string>? expectedActions=null, string? reason=null, bool allowSpecialDelete=false)
    {
        DeleteKinds.Validate(kind, items); actor.Require(DeleteKinds.ViewPermission(kind)); DeleteKinds.RequireRemove(actor, kind, allowSpecialDelete);
        // Removal reason is part of the knowledge record, exactly like the single document dialog.
        if (kind == "knowledge") Rules.Required(reason, "移除原因", 500);
        await db.LockSalesAsync(actor.CompanyId);
        if(expectedActions is not null&&(expectedActions.Count!=items.Count||items.Any(i=>!expectedActions.ContainsKey(i.Id))))throw new RuleViolation("请重新预览处理方式后确认。");
        await db.DeleteAsync(actor, kind, items,expectedActions,reason,allowSpecialDelete);
        return items.Count;
    }
}
