namespace MonoFlow.Domain;

public sealed class CustomerActivity
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public string CustomerCode { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public DateOnly OccurredOn { get; set; }
    public string Channel { get; set; } = "other";
    public string ContactName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string NextStep { get; set; } = "";
    public DateOnly? FollowUpOn { get; set; }
    public Guid CreatedBy { get; set; }
    public string Author { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; }
}
