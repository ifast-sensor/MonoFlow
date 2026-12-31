namespace MonoFlow.Domain;

public sealed class Category
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
    public long Version { get; set; }
}
public sealed class Product
{
    public string Kind {get;set;}=ProductKinds.Goods;
    public string MatchKind { get; set; } = "";
    public IReadOnlyList<ProductSkuMatch> MatchedSkus { get; set; } = [];
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CompanyId { get; set; }
    public Guid CategoryId { get; set; }
    public string CategoryName { get; set; } = "";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string[] Tags { get; set; } = [];
    public string Unit { get; set; } = "台";
    public Guid? BrandId {get;set;}
    public string Brand {get;set;}="";
    public string Description { get; set; } = "";
    public bool Active { get; set; } = true;
    public bool FulfillmentBlocked { get; set; }
    public long Version { get; set; }
    public long DefaultSkuPriceVersion { get; set; }
    public List<PriceTier>? DefaultSkuPrices { get; set; }
    public List<string> Aliases { get; set; } = [];
    public void Validate(ICollection<string>? problems = null)
    {
        var sink = problems ?? new List<string>();
        if(Kind==ProductKinds.Goods&&QuantityRules.Precision(Unit)>0)throw new RuleViolation("人天和小时仅用于服务计量，请选择服务类型。");
        if(!ProductKinds.Contains(Kind))throw new RuleViolation("目录类型无效。");
        Code = Rules.Code(Code, sink); Name = Rules.Required(Name, "产品名称", 120, sink);
        Tags = ProductTags.Normalize(Tags); Rules.Length(Description, 4000, sink, "产品说明");
        if (CategoryId == Guid.Empty || !ProductUnits.Contains(Unit)) throw new RuleViolation("请选择有效分类和单位。");
        if (Aliases.Count > 30) throw new RuleViolation("别名不能超过 30 个。");
        for (var i = 0; i < Aliases.Count; i++) Aliases[i] = Rules.Required(Aliases[i], $"第 {i + 1} 个别名", 100, sink).ToUpperInvariant();
        Aliases = Aliases.Distinct().ToList();
        if (problems is null && Rules.Violation(sink) is {} invalid) throw invalid;
    }
}
public sealed record ProductSkuMatch(Guid Id,string Code,string Name,string Brand,bool Active,long Version,IReadOnlyList<SpecificationValue> Values);

public sealed class PriceTier
{
    [System.Text.Json.Serialization.JsonIgnore] public decimal? InclusiveUnitPrice=>PricingCalculator.InclusiveUnitPrice(GrossUnitPrice,UnitPrice,TaxRate);
    public decimal Minimum { get; set; } = 1;
    public decimal UnitPrice { get; set; }
    public decimal? Maximum { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public decimal? GrossUnitPrice {get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public decimal? TaxRate {get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public decimal NetUnitPrice=>GrossUnitPrice is {} gross?PricingCalculator.NetUnitPrice(gross,TaxRate):UnitPrice;
    [System.Text.Json.Serialization.JsonIgnore] public string PriceBasis=>GrossUnitPrice.HasValue?PricingCalculator.Inclusive:PricingCalculator.Exclusive;
}
public static class TierPricing
{
    public static void Validate(IReadOnlyList<PriceTier> tiers)
    {
        if (tiers.Count is < 1 or > 100) throw new RuleViolation("阶梯价格应为 1～100 档。");
        decimal previous = 0;
        foreach (var t in tiers)
        {
            if(t.TaxRate is {} rate&&(rate<0||rate>100||decimal.Round(rate,2)!=rate))throw new RuleViolation("税率须为 0～100 的数字，最多两位小数；未知税率不能按零处理。");
            var price=t.NetUnitPrice;
            if (t.Minimum <= previous || !QuantityRules.ValidTier(t.Minimum) || t.Minimum > 999999999999m || (t.Maximum is decimal maximum && (maximum<t.Minimum || !QuantityRules.ValidTier(maximum) || maximum>999999999999m)) || price < 0 || price > 999999999999m || decimal.Round(price, 6) != price)
                throw new RuleViolation("起订数量须为递增的正数（最多两位小数），价格须为非负数且最多六位小数。");
            if(t.Maximum is decimal upper && tiers.Any(next=>next.Minimum>t.Minimum&&next.Minimum<=upper))throw new RuleViolation("价格档位的数量范围不能重叠。");
            previous = t.Minimum;
        }
    }
    public static List<PriceTier> Normalize(IReadOnlyList<PriceTier> tiers)
    {
        if(tiers.Count>0)Validate(tiers);
        return tiers.Select(t=>new PriceTier{Minimum=t.Minimum,Maximum=t.Maximum,UnitPrice=t.NetUnitPrice,GrossUnitPrice=t.GrossUnitPrice,TaxRate=t.TaxRate}).ToList();
    }
    public static PriceTier? Find(IReadOnlyList<PriceTier> tiers,decimal quantity)
    {var tier=tiers.LastOrDefault(t=>t.Minimum<=quantity);return tier is not null&&(tier.Maximum is null||quantity<=tier.Maximum)?tier:null;}
    public static decimal Match(IReadOnlyList<PriceTier> tiers, decimal quantity)
    {
        Validate(tiers);
        if (!QuantityRules.ValidTier(quantity)) throw new RuleViolation("数量必须为正数，最多两位小数。");
        return Find(tiers,quantity)?.NetUnitPrice??throw new RuleViolation("该数量没有适用价格，请询价或填写本次成交单价。","needs_input");
    }
}
