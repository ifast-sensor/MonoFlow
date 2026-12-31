using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed class CustomerReceipts
{
 public Guid CustomerId{get;set;}
 [System.Text.Json.Serialization.JsonIgnore]
 public Guid[] ContractIds{get;set;}=[];
 public decimal Gross{get;set;}
 public decimal Received{get;set;}
 public decimal Outstanding{get;set;}
 public decimal Overdue{get;set;}
 public long Unverified{get;set;}
 public long PendingReview{get;set;}
}
public sealed class CustomerListSummary
{
    public Guid CustomerId { get; set; }
    public CustomerReceipts? Receipts{get;set;}
    public string ContactName { get; set; } = "";
    public string ContactPhone { get; set; } = "";
    public DateOnly? LastContactOn { get; set; }
    public DateOnly? FollowUpOn { get; set; }
    public long? OrderCount { get; set; }
    public long? OpenOrderCount { get; set; }
    public long? LoanCount { get; set; }
    public long? OpenLoanCount { get; set; }
    public long? OverdueLoanCount { get; set; }
}

public sealed record CustomerBusinessRow(Guid Id, string Number, string Title, DateOnly Date, string Status)
{
    public string DeliveryStatus { get; init; } = "";
    public string ReceiptStatus { get; init; } = "";
    public ContractBalance? Balance{get;init;}
    public decimal? Amount { get; init; }
    public bool Overdue { get; init; }
    public IReadOnlyList<DeliveryQuantity> DeliveryQuantities { get; init; } = [];
}
public sealed record CustomerBusinessFilter(string Label, string Status, long Count);
public sealed record CustomerBusinessSection(string Kind, long Total, IReadOnlyList<CustomerBusinessRow> Items)
{
    public IReadOnlyList<CustomerBusinessFilter> Filters { get; init; } = [];
}
public sealed record CustomerBusinessOverview(Customer Customer, CustomerListSummary Summary, IReadOnlyList<CustomerBusinessSection> Sections);

public partial interface IWorkspace
{
    Task<IReadOnlyDictionary<Guid,CustomerReceipts>> CustomerReceiptsAsync(Actor actor,IReadOnlyList<Actor> audience,Guid[] ids);
    Task<IReadOnlyList<Guid>> ReadableReceiptContractsAsync(Actor actor,Guid[] ids);
    Task<IReadOnlyList<CustomerListSummary>> CustomerListSummariesAsync(Actor actor, Guid[] ids);
}
