using System.Numerics;
namespace MonoFlow.Domain;

public static class BusinessDate
{
    public static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai")));
    // Shanghai keeps UTC+8 all year, so a day boundary needs no zone lookup. Used by the model spend guard.
    public static DateTime DayStartUtc => (DateTime.UtcNow + TimeSpan.FromHours(8)).Date - TimeSpan.FromHours(8);
}
public sealed class SalesLine
{
    public Guid Id {get;set;} = Guid.NewGuid();
    public Guid ProductId {get;set;}
    public Guid? SourceLineId {get;set;}
    public int Position {get;set;}
    public string ProductCode {get;set;}="";
    public string ProductName {get;set;}="";
    public string Brand {get;set;}="";
    public string Manufacturer {get;set;}="";
    public string Kind {get;set;}=ProductKinds.Goods;
    public string Description {get;set;}="";
    public string GroupName {get;set;}="";
    public string Unit {get;set;}="";
    public string ParameterSnapshot {get;set;}="[]";
    public string SpecificationJson {get;set;}="{}";
    public decimal Quantity {get;set;}=1;
    public DateOnly? DeliveryDate {get;set;}
    public decimal ShippedQuantity {get;set;}
    public decimal TerminatedQuantity {get;set;}
    public decimal ServiceCompletedQuantity {get;set;}
    public bool RequiresShipment=>Kind==ProductKinds.Goods;
    public decimal FulfilledQuantity=>RequiresShipment?ShippedQuantity:ServiceCompletedQuantity;
    public decimal RemainingQuantity=>Math.Max(0,Quantity-FulfilledQuantity-TerminatedQuantity);
    public decimal OverShippedQuantity=>RequiresShipment?Math.Max(0,ShippedQuantity+TerminatedQuantity-Quantity):0;
    public decimal? UnitPrice {get;set;}
    // Optional original tax-inclusive input. UnitPrice remains the legacy net price.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? GrossUnitPrice {get;set;}
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal? InclusiveUnitPrice=>PricingCalculator.InclusiveUnitPrice(GrossUnitPrice,UnitPrice,TaxRate);
    public decimal? DiscountPercent {get;set;}
    public decimal? TaxRate {get;set;}
    public decimal? OriginalNet {get;set;}
    public decimal? OriginalTax {get;set;}
    public decimal? OriginalGross {get;set;}
    public decimal? AllocatedDiscount {get;set;}
    public decimal? Net {get;set;}
    public decimal? Tax {get;set;}
    public decimal? Gross {get;set;}
    public long? PriceRevision {get;set;}
    public decimal? TierMinimum {get;set;}
    public string? PriceSource {get;set;}
}
public sealed record DeliveryQuantity(string ProductName,string Unit,decimal Ordered,decimal Shipped,decimal Remaining,decimal Terminated);

public sealed class SalesDocument : ContactDocument
{
    public Guid Id {get;set;}
    public Guid CompanyId {get;set;}
    public Guid OwnerId {get;set;}
    public string OwnerName {get;set;}="";
    [System.Text.Json.Serialization.JsonIgnore] public OrderSettlement? Settlement {get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<DeliveryQuantity> DeliveryQuantities {get;set;}=[];
    // 写入版本时的负责人联系方式快照；后续改号或移交不改写已保存版本。
    public string HandlerName {get;set;}="";
    public string HandlerPhone {get;set;}="";
    public string HandlerEmail {get;set;}="";
    public Guid CustomerId {get;set;}
    public string CustomerCode {get;set;}="";
    public string CustomerName {get;set;}="";
    public string Number {get;set;}="";
    public DateOnly NumberingDate {get;set;}
    // 这单是什么：与合同标题同义，报价转订单、订单转合同时逐级带过去。
    public string Title {get;set;}="";
    // Read-time fallback for legacy orders; never changes their saved content or version.
    [System.Text.Json.Serialization.JsonIgnore] public string SuggestedTitle {get;set;}="";
    [System.Text.Json.Serialization.JsonIgnore] public string DisplayTitle=>!string.IsNullOrWhiteSpace(Title)?Title:SuggestedTitle.Length>0?SuggestedTitle:SalesTitles.Create(CustomerName,Lines);
    public DateOnly Date {get;set;}
    public DateOnly? ValidUntil {get;set;}
    public Guid VersionId {get;set;}
    public int Revision {get;set;}
    public long Version {get;set;}
    public string Status {get;set;}="draft";
    public string Currency {get;set;}="CNY";
    public string PriceBasis {get;set;}=PricingCalculator.Exclusive;
    public Guid? RecipientContactId {get;set;} public Guid? ShippingAddressId {get;set;}
    public string Recipient {get;set;}="";
    public string Phone {get;set;}="";
    public string ShippingAddress {get;set;}="";
    public string? Terms {get;set;}
    public string? DiscountReason {get;set;}
    public decimal? NegotiatedGross {get;set;}
    public decimal? OriginalGross {get;set;}
    public decimal? Net {get;set;}
    public decimal? Tax {get;set;}
    public decimal? Gross {get;set;}
    public bool NeedsReview {get;set;}
    public Guid? ReviewedBy {get;set;}
    public string? ReviewNote {get;set;}
    public string? AcceptanceNote {get;set;}
    public DateTime? AcceptedAt {get;set;}
    public Guid? SourceQuotationId {get;set;}
    public Guid? SourceVersionId {get;set;}
    public Guid? OrderId {get;set;}
    // 报价保留转单历史，已删除的订单不再提供详情入口。
    public bool OrderDeleted {get;set;}
    public DateOnly? CustomerPoDate{get;set;}
    public string CustomerPo {get;set;}="";
    public string DeliveryInstructions {get;set;}="";
    public List<SalesLine> Lines {get;set;}=[];
    public IReadOnlySet<Guid> DeliveryUsers {get;set;}=new HashSet<Guid>();
    public DateTime? EndedAt {get;set;}
    public string? EndReason {get;set;}
    public string DeliveryStatus {get;set;}="unshipped";
    public string ReceiptStatus {get;set;}="";
    public HashSet<Guid> BusinessUsers {get;set;}=[];
 public ResourceAccess Access => new(CompanyId,OwnerId,BusinessUsers,DeliveryUsers);
}
public sealed record PricingTotals(decimal OriginalGross,decimal Net,decimal Tax,decimal Gross);
// 显式含税单价是成交计算依据，不能从舍入后的未税单价反算；行金额统一保留两位小数。
public static class PricingCalculator
{
    public const string Inclusive="inclusive",Exclusive="exclusive";
    // Historical contracts may record a line quantity before any evidenced price exists.
    public const string UnrecordedPriceSource="unrecorded";
    public static bool HasRecordedPrice(SalesLine line)=>line.PriceSource!=UnrecordedPriceSource;
    public static bool ValidBasis(string value)=>value is Inclusive or Exclusive;
    public static string BasisLabel(string? value)=>value==Inclusive?"含税报价":"未税报价";
    public static decimal Price(decimal value)=>decimal.Round(value,6,MidpointRounding.AwayFromZero);
    // 展示与打印共用换算；历史记录缺税率时保持未知，不擅自按默认税率补价。
    public static decimal? InclusiveUnitPrice(decimal? gross,decimal? net,decimal? rate)
    {
        if(gross.HasValue)return gross is >=0 and <=999999999999m?gross:null;
        return net is >=0 and <=999999999999m&&rate is >=0 and <=100?Price(net.Value*(1+rate.Value/100)):null;
    }
    public static decimal NetUnitPrice(decimal gross,decimal? rate)
    {
        if(gross is <0 or >999999999999m||Price(gross)!=gross||rate is null or <0 or >100||decimal.Round(rate.Value,2)!=rate)throw new RuleViolation("请填写有效的含税单价和明确的税率；单价最多六位小数，税率最多两位小数。");
        return Price(gross/(1+rate.Value/100));
    }
    public static decimal Round(decimal value)=>decimal.Round(value,2,MidpointRounding.AwayFromZero);
    // Archive rows can be transcribed in stages. A missing input leaves only its dependent amounts unknown.
    public static void CalculateLine(SalesLine line,bool allowIncomplete)
    {
        if(!QuantityRules.Valid(line.Quantity,line.Unit))throw new RuleViolation("请填写有效的明细数量。");
        static bool ValidPercent(decimal? value)=>value is null || value is >=0 and <=100 && decimal.Round(value.Value,2)==value;
        static bool ValidPrice(decimal? value)=>value is null || value is >=0 and <=999999999999m && Price(value.Value)==value;
        if(!ValidPercent(line.DiscountPercent)||!ValidPercent(line.TaxRate)||!ValidPrice(line.GrossUnitPrice)||
           (line.GrossUnitPrice is null&&!ValidPrice(line.UnitPrice))||
           (!allowIncomplete&&(line.DiscountPercent is null||line.TaxRate is null||(line.GrossUnitPrice??line.UnitPrice) is null)))
            throw new RuleViolation("请核对数量、未税单价、减免百分比和税率。");

        static decimal? Rounded(decimal? amount)=>amount.HasValue?Round(amount.Value):null;
        var multiplier=1-line.DiscountPercent/100;
        if(line.GrossUnitPrice is {} inclusive)
        {
            line.UnitPrice=line.TaxRate is {} rate?NetUnitPrice(inclusive,rate):null;
            line.OriginalGross=Rounded(line.Quantity*inclusive*multiplier);
            line.OriginalNet=Rounded(line.OriginalGross/(1+line.TaxRate/100));
            line.OriginalTax=line.OriginalGross-line.OriginalNet;
        }
        else
        {
            line.OriginalNet=Rounded(line.Quantity*line.UnitPrice*multiplier);
            line.OriginalTax=Rounded(line.OriginalNet*line.TaxRate/100);
            line.OriginalGross=line.OriginalNet+line.OriginalTax;
        }
        line.Net=line.OriginalNet;line.Tax=line.OriginalTax;line.Gross=line.OriginalGross;
        line.AllocatedDiscount=line.Gross.HasValue?0:null;
        if(allowIncomplete&&(line.Gross>9999999999999999.99m||line.Net>9999999999999999.99m))
            throw new RuleViolation("明细金额超过系统金额范围。");
    }
    public static PricingTotals Calculate(IReadOnlyList<SalesLine> lines,decimal? negotiated)
    {
        if(lines.Count is <1 or >100 || lines.Select(x=>x.Id).Distinct().Count()!=lines.Count)throw new RuleViolation("明细须为 1–100 行，且行标识不能重复。");
        foreach(var line in lines)CalculateLine(line,allowIncomplete:false);
        var original=lines.Sum(l=>l.OriginalGross!.Value);
        if(original is <=0 or >9999999999999999.99m)throw new RuleViolation("整单含税金额须大于零，且不能超过系统金额范围。");
        if(negotiated is decimal target)
        {
            if(target<=0 || target>original || Round(target)!=target)throw new RuleViolation("优惠总价须大于零、不超过原含税合计，且最多两位小数。");
            if(target!=original)
            {
                var totalCents=new BigInteger(original*100);var targetCents=new BigInteger(target*100);
                var allocations=lines.Select(l=>{var cents=BigInteger.DivRem(new BigInteger(l.OriginalGross!.Value*100)*targetCents,totalCents,out var remainder);return new Allocation(l,cents,remainder);}).ToList();
                var remaining=(int)(targetCents-allocations.Aggregate(BigInteger.Zero,(sum,x)=>sum+x.Cents));
                foreach(var a in allocations.Where(x=>x.Line.OriginalGross>0).OrderByDescending(x=>x.Remainder).ThenBy(x=>x.Line.Id.ToString("N"),StringComparer.Ordinal).Take(remaining))a.Cents++;
                foreach(var a in allocations){var l=a.Line;l.Gross=(decimal)a.Cents/100;l.Net=Round(l.Gross.Value/(1+l.TaxRate!.Value/100));l.Tax=l.Gross-l.Net;l.AllocatedDiscount=l.OriginalGross-l.Gross;}
            }
        }
        return new(original,lines.Sum(l=>l.Net!.Value),lines.Sum(l=>l.Tax!.Value),lines.Sum(l=>l.Gross!.Value));
    }
    private sealed class Allocation(SalesLine line,BigInteger cents,BigInteger remainder){public SalesLine Line{get;}=line;public BigInteger Cents{get;set;}=cents;public BigInteger Remainder{get;}=remainder;}
}
public static class DocumentNumbers
{
    public static readonly IReadOnlyList<string> Kinds = Array.AsReadOnly(new[]{"QT","SO","CT","DN","LO"});
    public static string Label(string kind)=>kind switch{"QT"=>"报价单","SO"=>"销售订单","CT"=>"合同","DN"=>"发货单","LO"=>"借用单",_=>throw new RuleViolation("编号规则无效。")};
    public static string Format(string prefix,int year,long value,int width=6)
    {
        if(value<1 || width is <1 or >12 || year is <1 or >9999 || !System.Text.RegularExpressions.Regex.IsMatch(prefix,"^[A-Z]{2,12}$"))throw new RuleViolation("编号规则或序号无效。");
        return $"{prefix}-{year:D4}-{value.ToString().PadLeft(width,'0')}";
    }
}
