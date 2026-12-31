namespace MonoFlow.Domain;

// 授权只判断谁能操作；状态、履约凭证和关联单据仍由业务流程检查。
public sealed record AccessPermission(bool Allowed, string Code = "", string Reason = "")
{
    // 对外统一抛 access_denied（调用方按此分类），具体原因在提示文字里；需要细分码时用 Check。
    public void Require()
    {
        if (!Allowed) throw new RuleViolation(Reason, "access_denied");
    }
}

// 页面、业务服务和小易共用同一份授权：有数据范围的资源用 For，功能权限用 Global。
public sealed class ResourceAuthorization
{
    static readonly string[] ScopedKinds = ["quotation", "order", "contract", "shipment", "customer", "loan"];
    static readonly string[] GlobalKinds = ["product", "knowledge", "template"];

    public string Kind { get; }
    public ResourceAccess? Access { get; }
    readonly string? sourceKind;
    readonly ResourceAccess? sourceAccess;
    readonly Shipment? shipment;

    ResourceAuthorization(string kind, ResourceAccess? access, string? sourceKind = null, ResourceAccess? sourceAccess = null, Shipment? shipment = null)
    {
        if (!ScopedKinds.Contains(kind) && !GlobalKinds.Contains(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        Kind = kind; Access = access; this.sourceKind = sourceKind; this.sourceAccess = sourceAccess; this.shipment = shipment;
    }

    public static ResourceAuthorization For(string kind, ResourceAccess access) => kind switch
    {
        "shipment" => throw new ArgumentException("发货授权须提供单据或来源信息。", nameof(kind)),
        "product" or "knowledge" or "template" => throw new ArgumentException($"{kind} 没有数据范围，请使用 Global。", nameof(kind)),
        _ => new(kind, access)
    };
    public static ResourceAuthorization Global(string kind) => kind is not ("product" or "knowledge" or "template")
        ? throw new ArgumentException($"{kind} 有数据范围，请使用 For。", nameof(kind)) : new(kind, null);
    public static ResourceAuthorization For(Contract document) => new("contract", document.Access);
    public static ResourceAuthorization For(Shipment document) => new("shipment", document.Access,
        document.OrderId.HasValue ? "order" : document.LoanId.HasValue ? "loan" : null,
        document.OrderId.HasValue ? document.Access : document.LoanId.HasValue ? new(document.CompanyId, document.OwnerId) : null, document);

    // 新建页尚无发货单，直接使用已读取的来源身份，不把来源负责人当成创建人。
    public static ResourceAuthorization ForShipmentSource(string sourceKind, ResourceAccess access) => sourceKind is not ("order" or "loan" or "direct")
        ? throw new ArgumentOutOfRangeException(nameof(sourceKind)) : new("shipment", access, sourceKind is "order" or "loan" ? sourceKind : null,
            sourceKind == "loan" ? new(access.CompanyId, access.OwnerId) : access);

    public AccessPermission Check(Actor actor, string permission)
    {
        var visible = CheckGrant(actor, Kind + ".view", Access);
        if (!visible.Allowed) return visible;
        if (sourceKind is not null && sourceAccess is not null && !CheckGrant(actor, sourceKind + ".view", sourceAccess).Allowed)
            return new(false, "source_not_visible", "来源单据不在当前查看范围内。");
        var result = CheckGrant(actor, permission, Access);
        if (result.Allowed || permission != "shipment.delete" || shipment is null || shipment.AdditionalOrderAccess is { Count:>0 }) return result;
        if (shipment.Status is not ("draft" or "cancelled") || shipment.ShippedDate is not null || shipment.ReceivedDate is not null) return result;
        // 清理未发货单时，交付关系包括负责人、创建人和指定经办人；不扩大其他动作。
        var cleanupUsers = shipment.DeliveryUsers.Append(shipment.OwnerId).Append(shipment.CreatedBy).Where(id => id != Guid.Empty).ToHashSet();
        if (actor.Can(permission, new(shipment.CompanyId, shipment.OwnerId, shipment.BusinessUsers, cleanupUsers)) ||
            shipment.CreatedBy != Guid.Empty && actor.Can(permission, new(shipment.CompanyId, shipment.CreatedBy))) return new(true);
        return result;
    }

    public bool Can(Actor actor, params string[] permissions) => Check(actor, Kind + ".view").Allowed && permissions.All(permission => Check(actor, permission).Allowed);
    public void Require(Actor actor, params string[] permissions)
    {
        Check(actor, Kind + ".view").Require();
        foreach (var permission in permissions) Check(actor, permission).Require();
    }

    // 群成员/观众共用同一份判断：查看（含来源可见性）与操作一次核完，避免各处自己拼 access。
    public bool CanAll(IEnumerable<Actor> viewers, params string[] permissions) => viewers.All(viewer => Can(viewer, permissions));
    public void RequireAll(IEnumerable<Actor> viewers, params string[] permissions)
    {
        foreach (var viewer in viewers) Require(viewer, permissions);
    }

    static AccessPermission CheckGrant(Actor actor, string permission, ResourceAccess? access)
    {
        if (!actor.Active) return new(false, "inactive_account", "账号已停用。");
        if (access is null) return actor.Has(permission) ? new(true) : new(false, "missing_permission", "未授予此操作权限。");
        if (actor.CompanyId != access.CompanyId) return new(false, "company_mismatch", "记录不在当前公司范围内。");
        if (!actor.Has(permission)) return new(false, "missing_permission", "未授予此操作权限。");
        return actor.Can(permission, access) ? new(true) : new(false, "out_of_scope", "当前授权范围不包含此记录。");
    }
}

// 无数据范围的权限（产品、知识、模板）只按功能授权判断，避免伪造 ResourceAccess。
public static class GlobalAccess
{
    public static bool CanAll(this IEnumerable<Actor> viewers, string permission) => viewers.All(viewer => viewer.Has(permission));
    public static void RequireAll(this IEnumerable<Actor> viewers, string permission)
    {
        foreach (var viewer in viewers) viewer.Require(permission);
    }
}