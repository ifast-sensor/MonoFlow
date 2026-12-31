namespace MonoFlow.Domain;

public sealed record CommercialUpdateValues(DateOnly? ValidUntil,string Terms,string DiscountReason,decimal? NegotiatedGross,PricingTotals Totals,bool NeedsReview,bool Reviewed,List<SalesLine> Lines,string Title=""){public ContactSnapshot? Contact{get;init;}[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? PriceBasis{get;init;}}
public sealed record CommercialUpdatePreview(string Kind,Guid Id,string Number,long Version,int Revision,Guid VersionId,Guid CustomerId,string CustomerCode,string CustomerName,long CustomerVersion,Guid OwnerId,string OwnerName,Guid ExecutorId,string ExecutorName,DateOnly Date,string Currency,string Recipient,string Phone,string Address,string CustomerPo,string DeliveryInstructions,CommercialUpdateValues Before,CommercialUpdateValues After)
{
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? AdjustmentReason{get;init;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? AdjustmentBasis{get;init;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? AdjustmentContextHash{get;init;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<OrderAdjustmentShipment>? RelatedShipments{get;init;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<OrderAdjustmentContract>? RelatedContracts{get;init;}
}
public sealed record OrderAdjustmentShipment(Guid Id,string Number,long Version,IReadOnlyList<OrderAdjustmentShipmentLine> Lines);
public sealed record OrderAdjustmentShipmentLine(Guid Id,Guid OrderItemId,string BeforeSpecificationJson,string AfterSpecificationJson);
public sealed record OrderAdjustmentContract(Guid Id,string Number,long Version,Guid VersionId,Guid OrderItemId,string SpecificationJson);
