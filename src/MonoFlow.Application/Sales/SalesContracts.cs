using System.Text.Json.Serialization;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public abstract class CommercialDraft
{
    // Missing in historical payloads: retain their net-price contract. New UI/tools opt into inclusive.
    [JsonIgnore] public string PriceBasis{get;set;}=PricingCalculator.Exclusive;
    // Omit the legacy default so stored command fingerprints remain compatible.
    [JsonPropertyName("PriceBasis"),JsonPropertyOrder(11),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SerializedPriceBasis{get=>PriceBasis==PricingCalculator.Exclusive?null:PriceBasis;set=>PriceBasis=value??PricingCalculator.Exclusive;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public BillingSnapshot? Billing{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public DateOnly? CustomerPoDate{get;set;}
    [JsonPropertyOrder(9)]
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ContactSnapshot? Contact {get;set;}
    [JsonPropertyOrder(0)]
    public Guid Id {get;set;}=Guid.NewGuid();
    [JsonPropertyOrder(1)]
    public long Version {get;set;}
    [JsonPropertyOrder(2)]
    public Guid CustomerId {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? OwnerId {get;set;}
    [JsonPropertyOrder(3)]
    public DateOnly Date {get;set;}=BusinessDate.Today;
    // 与合同标题同义：报价草稿可填，转订单、转合同时逐级带过去。
    [JsonPropertyOrder(10)]
    public string Title {get;set;}="";
    [JsonPropertyOrder(5)]
    public string Terms {get;set;}="";
    [JsonPropertyOrder(6)]
    public decimal? NegotiatedGross {get;set;}
    [JsonPropertyOrder(7)]
    public string DiscountReason {get;set;}="";
    [JsonPropertyOrder(8)]
    public List<QuoteLineInput> Lines {get;set;}=[];
}
public sealed class QuoteDraft : CommercialDraft
{ [JsonPropertyOrder(4)] public DateOnly ValidUntil {get;set;}=BusinessDate.Today.AddDays(30); }
public sealed class OrderDraft : CommercialDraft
{
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? AdjustmentReason{get;set;}
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? AdjustmentBasis{get;set;}
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? AdjustmentContextHash{get;set;}
}
public sealed class QuoteLineInput
{
    public Guid Id {get;set;}=Guid.NewGuid();public Guid ProductId {get;set;}
    public string Description {get;set;}="";
    public string Unit {get;set;}="台";
    public string Kind {get;set;}=ProductKinds.Goods;
    public string GroupName {get;set;}="";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public Guid? SpecificationId {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public long? SpecificationVersion {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<SpecificationValue>? CustomSpecifications {get;set;}
    public static bool Same(QuoteLineInput a,QuoteLineInput b)=>a.Id==b.Id&&a.ProductId==b.ProductId&&a.GroupName==b.GroupName&&a.Description==b.Description&&a.Quantity==b.Quantity&&a.UnitPrice==b.UnitPrice&&a.GrossUnitPrice==b.GrossUnitPrice&&a.DiscountPercent==b.DiscountPercent&&a.TaxRate==b.TaxRate&&a.DeliveryDate==b.DeliveryDate&&SameSpecification(a,b);
    public static bool SameSpecification(QuoteLineInput a,QuoteLineInput b)=>a.SpecificationId==b.SpecificationId&&a.SpecificationVersion==b.SpecificationVersion&&System.Text.Json.JsonSerializer.Serialize(a.CustomSpecifications)==System.Text.Json.JsonSerializer.Serialize(b.CustomSpecifications);
    public static QuoteLineInput From(SalesLine l){var s=LineSpecification.Read(l.SpecificationJson);return new(){Id=l.Id,ProductId=l.ProductId,Unit=l.Unit,Kind=l.Kind,GroupName=l.GroupName,Description=l.Description,Quantity=l.Quantity,UnitPrice=l.UnitPrice??0,GrossUnitPrice=l.GrossUnitPrice,DiscountPercent=l.DiscountPercent??0,TaxRate=l.TaxRate??0,DeliveryDate=l.DeliveryDate,SpecificationId=s.SpecificationId,SpecificationVersion=s.Version,CustomSpecifications=s.CustomSpecifications};}
    public decimal Quantity {get;set;}=1;public decimal UnitPrice {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public decimal? GrossUnitPrice{get;set;}
    public decimal DiscountPercent {get;set;}public decimal? TaxRate {get;set;}=0;
    [JsonIgnore] public decimal? ExclusiveUnitPrice=>GrossUnitPrice.HasValue&&TaxRate is null?null:UnitPrice;
    public decimal? PriceFor(string basis)=>basis==PricingCalculator.Inclusive?GrossUnitPrice??(TaxRate is {} rate?PricingCalculator.Price(UnitPrice*(1+rate/100)):null):ExclusiveUnitPrice;
    public void SetPrice(string basis,decimal? value)
    {
        if(value is null)throw new RuleViolation("请填写单价。");
        if(basis==PricingCalculator.Inclusive){GrossUnitPrice=value;if(TaxRate is not null)UnitPrice=PricingCalculator.NetUnitPrice(value.Value,TaxRate);}
        else{UnitPrice=value.Value;GrossUnitPrice=null;}
    }
    public void SetTaxRate(string basis,decimal? rate)
    {
        var price=PriceFor(basis);TaxRate=rate;
        if(basis==PricingCalculator.Exclusive)
        {
            if(price is null&&GrossUnitPrice is {} original&&rate is not null)UnitPrice=PricingCalculator.NetUnitPrice(original,rate);
            if(price is not null||rate is not null)GrossUnitPrice=null;
        }
        else if(price is {} gross){GrossUnitPrice=gross;if(rate is not null)UnitPrice=PricingCalculator.NetUnitPrice(gross,rate);}
    }
    public DateOnly? DeliveryDate {get;set;}
}
public sealed class SalesQuery : ListQuery
{
    public Guid? CustomerId { get; set; }
    public bool ActiveFirst { get; set; }
    public DateOnly? DateFrom{get;set;}public DateOnly? DateTo{get;set;}
    public decimal? MinGross{get;set;}public decimal? MaxGross{get;set;}
    public string Status {get;set;}="all";
    public string CollectionStatus {get;set;}="all";
    public string InvoiceStatus {get;set;}="all";
    public string DeliveryProgress {get;set;}="all";
    public override void Validate(){base.Validate();if(CustomerId==Guid.Empty)throw new RuleViolation("客户筛选条件无效。");if(Status is not ("all" or "draft" or "issued" or "accepted" or "declined" or "void" or "confirmed" or "closed" or "cancelled"))throw new RuleViolation("单据状态无效。");if(DeliveryProgress is not ("all" or "unshipped" or "partial" or "fulfilled" or "received" or "delivery_ended" or "not_required"))throw new RuleViolation("交付进度无效。");if(DateFrom>DateTo||MinGross>MaxGross||MinGross<0||MaxGross<0)throw new RuleViolation("查询范围无效。");}
}
public sealed record QuoteRevision(Guid Id,int Revision,string Status,DateOnly Date,DateOnly ValidUntil);
public sealed record PriceSuggestion(Guid ProductId,string Code,string Name,string Unit,decimal Quantity,decimal UnitPrice,long Revision,decimal Minimum)
{
    public decimal? GrossUnitPrice{get;init;}
    public decimal? TaxRate{get;init;}
    public void ApplyTo(QuoteLineInput line){line.UnitPrice=UnitPrice;line.GrossUnitPrice=GrossUnitPrice;if(TaxRate.HasValue)line.TaxRate=TaxRate;}
}
public sealed record SalesAction(Guid Id,long Version,Guid Key,string Note=""){public string? FlowTransition{get;init;}}
public sealed record QuotationOrderIdentity(Guid Id,IReadOnlyDictionary<Guid,Guid> Lines);
public sealed record ConvertQuote(Guid Id,long Version,Guid Key,DateOnly OrderDate,DateOnly? DeliveryDate);
public sealed record AcceptAndConvertQuote(Guid Id,long Version,Guid Key,string AcceptanceNote,DateOnly OrderDate,DateOnly? DeliveryDate);
public sealed record OrderDelivery(Guid Id,long Version,Guid Key,string Recipient,string Phone,string ShippingAddress,string CustomerPo,string Instructions,Dictionary<Guid,DateOnly> Dates){public ContactSnapshot? Contact{get;init;}public Guid? RecipientContactId{get;init;}public Guid? ShippingAddressId{get;init;}};
public sealed record OrderDeliveryPlan(Guid Id,long Version,Guid Key,string Recipient,string Phone,string ShippingAddress,string CustomerPo,string Instructions,Dictionary<Guid,DateOnly?> Dates,string ChangeReason=""){public ContactSnapshot? Contact{get;init;}public Guid? RecipientContactId{get;init;}public Guid? ShippingAddressId{get;init;}};
public partial interface IWorkspace
{
    Task TouchOrderContactAsync(Actor actor,SalesDocument order);
    Task SaveBusinessContactAsync(string table,Guid company,Guid id,ContactSnapshot contact);
    Task LockSalesAsync(Guid company);
    Task<Guid?> SalesResultAsync(Guid actor,string action,Guid key,string hash);
    Task RecordSalesResultAsync(Guid actor,string action,Guid key,string hash,Guid result);
    Task<SalesDocument?> QuoteAsync(Guid company,Guid id,int? revision=null,bool amounts=true);
    Task<SalesDocument?> OrderAsync(Guid company,Guid id,bool amounts=true);
    Task<PageResult<SalesDocument>> SalesPageAsync(Actor actor,SalesQuery query,bool orders);
    Task<IReadOnlyList<QuoteRevision>> QuoteRevisionsAsync(Guid company,Guid id);
    Task SaveQuoteAsync(Actor actor,QuoteDraft input,Customer customer,List<SalesLine> lines,PricingTotals totals,bool needsReview,SalesDocument? previous);
    Task QuoteActionAsync(Actor actor,SalesDocument quote,string action,string note);
    Task<Guid> ReviseQuoteAsync(Actor actor,SalesDocument quote);
    Task<Guid> ConvertQuoteAsync(Actor actor,SalesDocument quote,ConvertQuote command,QuotationOrderIdentity? identity=null);
    Task SaveOrderDeliveryAsync(Actor actor,SalesDocument order,OrderDeliveryPlan command);
    Task SaveDirectOrderAsync(Actor actor,OrderDraft input,Customer customer,List<SalesLine> lines,PricingTotals totals,bool needsReview,SalesDocument? previous);
    Task ReviewOrderAsync(Actor actor,SalesDocument order,string note);
    Task ConfirmOrderAsync(Actor actor,SalesDocument order);
}
