using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// 列表必须在计数和分页前完成范围过滤，所以范围谓词留在 SQL；
// 单单据、群成员和动作判断统一走 ResourceAuthorization，避免两套规则各自演化。
internal sealed partial class Workspace
{
 private static string AccessSql(Actor a, string permission, string alias, bool delivery = false, string? kind = null, string ownerColumn = "owner_id")
 {
  if (!a.Active || !a.Has(permission)) return "false";
  var company = $"{alias}.company_id='{a.CompanyId:D}'::uuid";
  var grants = a.Grants.Where(g => g.Permission == permission).ToArray();
  if (grants.Any(g => g.Scope == DataScope.All)) return company;
  var clauses = new List<string>();
  if (grants.Any(g => g.Scope is DataScope.Owner or DataScope.Business)) clauses.Add($"{alias}.{ownerColumn}=@Id");
  kind ??= delivery ? "order" : permission.Split('.')[0];
  if (grants.Any(g => g.Scope == DataScope.Business) && kind is "quotation" or "order" or "contract")
   clauses.Add($"EXISTS(SELECT 1 FROM document_participants bp WHERE bp.company_id={alias}.company_id AND bp.kind='{kind}' AND bp.document_id={alias}.id AND bp.user_id=@Id)");
  if (delivery && grants.Any(g => g.Scope == DataScope.Delivery))
   clauses.Add($"EXISTS(SELECT 1 FROM order_delivery_users du WHERE du.company_id={alias}.company_id AND du.order_id={alias}.id AND du.user_id=@Id)");
  return clauses.Count == 0 ? "false" : "(" + company + " AND (" + string.Join(" OR ", clauses) + "))";
 }

 // 客户范围：负责人或客户协作人；与 ResourceAuthorization.For("customer", ...) 使用同一份集合。
 private static string CustomerAccessSql(Actor a, string alias)
 {
  if (!a.Active || !a.Has("customer.view")) return "false";
  var company = $"{alias}.company_id='{a.CompanyId:D}'::uuid";
  var grants = a.Grants.Where(g => g.Permission == "customer.view").ToArray();
  if (grants.Any(g => g.Scope == DataScope.All)) return company;
  var clauses = new List<string>();
  if (grants.Any(g => g.Scope is DataScope.Owner or DataScope.Business)) clauses.Add($"{alias}.owner_id=@Id");
  if (grants.Any(g => g.Scope == DataScope.Business))
   clauses.Add($"EXISTS(SELECT 1 FROM customer_collaborators b WHERE b.company_id={alias}.company_id AND b.customer_id={alias}.id AND b.user_id=@Id)");
  return clauses.Count == 0 ? "false" : "(" + company + " AND (" + string.Join(" OR ", clauses) + "))";
 }

 // 发货单可见 = 自身范围 + 来源可见；每位成员在计数分页之前逐个过滤，避免泄露总数或漏页。
 private static string ShipmentAccessSql(Actor a, string permission = "shipment.view")
 {
  if (!a.Active || !a.Has(permission)) return "false";
  var scopes = a.Grants.Where(g => g.Permission == permission).Select(g => g.Scope).ToHashSet();
  // 直接发货没有来源，按自身负责人/协作人/交付经办人判断。
  var direct = AccessSql(a, permission, "s", false, "shipment");
  if (scopes.Contains(DataScope.Delivery)) direct = $"({direct} OR s.owner_id=@Id)";
  // 订单发货沿用订单的负责人、协作人与交付经办人，来源可见与发货权限一起判断。
  var order = $"{AccessSql(a, "order.view", "o", true)} AND {AccessSql(a, permission, "o", true)}";
  var otherOrders=$"{AccessSql(a,"order.view","extra",true)} AND {AccessSql(a,permission,"extra",true)}";
  order+=$" AND NOT EXISTS(SELECT 1 FROM shipment_source_orders so JOIN orders extra ON extra.company_id=so.company_id AND extra.id=so.order_id WHERE so.company_id=s.company_id AND so.shipment_id=s.id AND so.order_id<>s.order_id AND NOT ({otherOrders}))";
  // 租借发货：租借记录可见，发货权限按租借经办人（loans.handler_user_id）判断。
  var loanView = AccessSql(a, "loan.view", "l", false, "loan", "handler_user_id");
  var loanShipment = AccessSql(a, permission, "l", false, "loan", "handler_user_id");
  if (scopes.Contains(DataScope.Delivery)) loanShipment = $"({loanShipment} OR l.handler_user_id=@Id)";
  return $"(s.company_id='{a.CompanyId:D}'::uuid AND ((s.source_kind='order' AND {order}) OR (s.source_kind='loan' AND {loanView} AND {loanShipment}) OR (s.source_kind='direct' AND {direct})))";
 }
}
