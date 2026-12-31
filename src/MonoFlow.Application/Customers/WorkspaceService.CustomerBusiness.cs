using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class WorkspaceService
{
    // Enrich only the current page, with the same resource scopes as the destination lists.
    public Task<IReadOnlyList<CustomerListSummary>> CustomerListSummariesAsync(IReadOnlyList<Guid> ids) => Query((db, actor) =>
    {
        actor.Require("customer.view");
        if (ids.Count > 100 || ids.Contains(Guid.Empty)) throw new RuleViolation("客户摘要查询参数无效。");
        return db.CustomerListSummariesAsync(actor, ids.Distinct().ToArray());
    });

    public Task<CustomerBusinessOverview> CustomerBusinessOverviewAsync(Guid id) => Query(async (db, actor) =>
    {
        var customer = await db.CustomerAsync(actor.CompanyId, id) ?? throw new RuleViolation("客户不存在或不可访问。");
        ResourceAuthorization.For("customer", customer.Access).Require(actor, "customer.view");
        var summary = (await db.CustomerListSummariesAsync(actor, [id])).Single();
        var sections = new List<CustomerBusinessSection>();
        foreach (var orders in new[] { true, false })
        {
            var kind = orders ? "order" : "quotation";
            if (!actor.Has(kind + ".view")) continue;
            var page = await db.SalesPageAsync(actor, new() { CustomerId = id, PageSize = 5, ActiveFirst = true }, orders);
            sections.Add(new(kind, page.Total, page.Items.Select(d => new CustomerBusinessRow(d.Id, d.Number, d.DisplayTitle, d.Date, d.Status)
            {
                Amount = d.Gross, DeliveryStatus = orders ? d.DeliveryStatus : "", ReceiptStatus = d.ReceiptStatus, DeliveryQuantities = d.DeliveryQuantities
            }).ToArray()) { Filters = orders ? [new("进行中", "confirmed", summary.OpenOrderCount ?? 0)] : [] });
        }
        if (actor.Has("contract.view"))
        {
            var page = await db.ContractPageAsync(actor, new() { CustomerId = id, PageSize = 5, ActiveFirst = true });
            var pending = await db.ContractPageAsync(actor, new() { CustomerId = id, Status = "approved", PageSize = 1 });
            sections.Add(new("contract", page.Total, page.Items.Select(d => new CustomerBusinessRow(d.Id, d.Number, d.Title, d.Date, d.Status) { Amount = d.Amount, Balance=d.Balance }).ToArray()) { Filters = [new("待签署", "approved", pending.Total)] });
        }
        if (!actor.IsCustomer && actor.Has("shipment.view"))
        {
            var page = await db.ShipmentPageAsync([actor], new() { CustomerId = id, PageSize = 5, ActiveFirst = true });
            sections.Add(new("shipment", page.Total, page.Items.Select(d => new CustomerBusinessRow(d.Id, d.Number, d.BusinessTitle, d.Date, d.Status)).ToArray()));
        }
        if (!actor.IsCustomer && actor.Has("loan.view"))
        {
            var page = await db.LoanPageAsync([actor], new() { CustomerId = id, PageSize = 5 });
            sections.Add(new("loan", page.Total, page.Items.Select(d => new CustomerBusinessRow(d.Id, d.Number, d.ProductSummary, d.LoanDate, d.Status) { Overdue = d.Overdue }).ToArray()) { Filters = [new("租借中", "open", summary.OpenLoanCount ?? 0), new("逾期", "overdue", summary.OverdueLoanCount ?? 0)] });
        }
        return new CustomerBusinessOverview(customer, summary, sections);
    });
}
