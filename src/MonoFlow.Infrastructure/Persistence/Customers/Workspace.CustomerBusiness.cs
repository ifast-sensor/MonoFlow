using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public async Task<IReadOnlyList<CustomerListSummary>> CustomerListSummariesAsync(Actor actor, Guid[] ids)
    {
        var orders = AccessSql(actor, "order.view", "o", true);
        var loans = actor.IsCustomer ? "false" : AccessSql(actor, "loan.view", "l", false, "loan", "handler_user_id");
        // Correlated aggregates run only for the authorized, bounded customer page. No child
        // collection or unrelated customer's activity is loaded into application memory.
        var rows=await Query<CustomerListSummary>($"""
            SELECT c.id AS customer_id,coalesce(contact.name,'') AS contact_name,coalesce(contact.phone,'') AS contact_phone,
                activity.occurred_on AS last_contact_on,activity.follow_up_on,
                CASE WHEN @CanOrders THEN (SELECT count(*) FROM orders o WHERE o.deleted_at IS NULL AND o.company_id=c.company_id AND o.customer_id=c.id AND {orders}) END AS order_count,
                CASE WHEN @CanOrders THEN (SELECT count(*) FROM orders o WHERE o.deleted_at IS NULL AND o.company_id=c.company_id AND o.customer_id=c.id AND o.status='confirmed' AND {orders}) END AS open_order_count,
                CASE WHEN @CanLoans THEN (SELECT count(*) FROM loans l WHERE l.deleted_at IS NULL AND l.company_id=c.company_id AND l.customer_id=c.id AND {loans}) END AS loan_count,
                CASE WHEN @CanLoans THEN (SELECT count(*) FROM loans l WHERE l.deleted_at IS NULL AND l.company_id=c.company_id AND l.customer_id=c.id AND l.status='open' AND {loans}) END AS open_loan_count,
                CASE WHEN @CanLoans THEN (SELECT count(*) FROM loans l WHERE l.deleted_at IS NULL AND l.company_id=c.company_id AND l.customer_id=c.id AND l.status='open' AND l.due_date<@Today AND {loans}) END AS overdue_loan_count
            FROM customers c
            LEFT JOIN LATERAL (SELECT name,phone FROM customer_contacts x WHERE x.company_id=c.company_id AND x.customer_id=c.id AND x.active AND x.removed_at IS NULL ORDER BY x.is_primary DESC,x.id LIMIT 1) contact ON true
            LEFT JOIN LATERAL (SELECT occurred_on,follow_up_on FROM customer_activities x WHERE @Internal AND x.company_id=c.company_id AND x.customer_id=c.id ORDER BY x.occurred_on DESC,x.created_at DESC,x.id LIMIT 1) activity ON true
            WHERE c.company_id=@CompanyId AND c.id=ANY(@ids) AND {CustomerAccessSql(actor, "c")}
            """, new { actor.CompanyId, actor.Id, ids, Internal = !actor.IsCustomer, CanOrders = actor.Has("order.view"), CanLoans = !actor.IsCustomer && actor.Has("loan.view"), Today = BusinessDate.Today });
        if(actor.Has("contract.amount.read")){
            var totals=await CustomerReceiptsAsync(actor,[],rows.Select(r=>r.CustomerId).ToArray());
            foreach(var row in rows)row.Receipts=totals.GetValueOrDefault(row.CustomerId);
        }
        return rows;
    }
}
