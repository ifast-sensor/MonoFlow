using System.Globalization;
using System.Text.Json;
namespace MonoFlow.Domain;

public sealed class SpecificationValue
{
    public string Name {get;set;}="";
    public decimal? Number {get;set;}
    public string? Text {get;set;}
    public string Unit {get;set;}="";
    [System.Text.Json.Serialization.JsonIgnore] public string Display => Name + "：" + (Number?.ToString("0.##########",CultureInfo.InvariantCulture) ?? Text) + (Unit.Length>0?" "+Unit:"");
    public static void Validate(IReadOnlyList<SpecificationValue> values, ICollection<string>? problems = null)
    {
        var sink = problems ?? new List<string>();
        if (values.Count is <1 or >30) { Rules.Fail(sink, "请填写 1～30 项规格属性。"); }
        else
        {
            // Each attribute is named by position so one attempt carries every defect in the list.
            for (var i = 0; i < values.Count; i++)
            {
                var v = values[i]; var at = $"第 {i + 1} 项规格";
                v.Name = Rules.Required(v.Name, at + "属性名称", 60, sink); v.Unit = (v.Unit ?? "").Trim(); Rules.Length(v.Unit, 20, sink, at + "单位");
                v.Text = string.IsNullOrWhiteSpace(v.Text) ? null : v.Text.Trim();
                if ((v.Number is null) == (v.Text is null)) Rules.Fail(sink, at + "须填写数值或文本，不能同时填写。");
                if (v.Number is decimal n && (n is < -999999999999m or > 999999999999m || decimal.Round(n, 10) != n)) Rules.Fail(sink, at + "数值超出范围或精度。");
                if (v.Text is not null) Rules.Length(v.Text, 300, sink, at + "文本");
            }
            if (values.Select(v => v.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Count) Rules.Fail(sink, "规格属性名称不能重复。");
        }
        if (problems is null && Rules.Violation(sink) is { } invalid) throw invalid;
    }
}
public class ProductSpecification
{
    public Guid Id {get;set;}=Guid.NewGuid();
    public Guid ProductId {get;set;}
    public Guid? BrandId {get;set;}
    public string Brand {get;set;}="";
    public Guid? ImageId {get;set;}
    public Guid? DisplayImageId {get;set;}
    public string ImageCaption {get;set;}="";
    public string ImageScope => DisplayImageId is null ? "none" : ImageId is null ? "model" : "sku";
    public string Code {get;set;}="";
    public string Name {get;set;}="";
    public bool Active {get;set;}=true;
    public bool IsDefault {get;set;}
    public long Version {get;set;}
    public long PriceVersion {get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public string? PricesJson {get;set;}
    public List<PriceTier>? Prices {get=>PricesJson is null?null:JsonSerializer.Deserialize<List<PriceTier>>(PricesJson);set=>PricesJson=value is null?null:JsonSerializer.Serialize(value);}
    public string ValuesJson {get;set;}="[]";
    public List<SpecificationValue> Values {get=>JsonSerializer.Deserialize<List<SpecificationValue>>(ValuesJson)??[];set=>ValuesJson=JsonSerializer.Serialize(value);}
    public void Validate(){if(Id==Guid.Empty)throw new RuleViolation("规格标识无效。");Code=Rules.Code(Code);Name=Rules.Required(Name,"规格名称",120);var v=Values;if(v.Count>0)SpecificationValue.Validate(v);Values=v;if(IsDefault&&!Active)throw new RuleViolation("默认规格不能停用，请先将其他启用规格设为默认。");if(Prices is {Count:>0} prices)Prices=TierPricing.Normalize(prices);}

}
// Frozen commercial description; technical parameters remain on the product model.
public sealed class LineSpecification
{
    public string Kind {get;set;}="none";
    public Guid? SpecificationId {get;set;}
    public long? Version {get;set;}
    public string Code {get;set;}="";
    public string Name {get;set;}="";
    public List<SpecificationValue> Values {get;set;}=[];
    // 保存基础值与本单覆盖项，后续修改或取消定制不依赖已变化的目录。
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public List<SpecificationValue>? BaseValues {get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public List<SpecificationValue>? CustomValues {get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public List<SpecificationValue>? CustomSpecifications=>CustomValues??(Kind=="custom"?Values:null);
    public static LineSpecification FromSku(ProductSpecification sku)=>new(){Kind="standard",SpecificationId=sku.Id,Version=sku.Version,Code=sku.Code,Name=sku.Name,Values=sku.Values};
    // 同名属性覆盖，其余基础属性保留；不修改目录或已有快照。
    public LineSpecification WithCustomization(List<SpecificationValue>? custom)
    {
        static List<SpecificationValue> Copy(IEnumerable<SpecificationValue> values)=>values.Select(v=>new SpecificationValue{Name=v.Name,Number=v.Number,Text=v.Text,Unit=v.Unit}).ToList();
        var basis=Copy(BaseValues??Values);
        var result=new LineSpecification{Kind=SpecificationId.HasValue?"standard":"none",SpecificationId=SpecificationId,Version=Version,Code=Code,Name=Name,Values=basis};
        if(custom is null)return result;
        var changes=Copy(custom);SpecificationValue.Validate(changes);
        var effective=SpecificationId.HasValue?Copy(basis):new List<SpecificationValue>();
        foreach(var value in changes){var index=effective.FindIndex(v=>string.Equals(v.Name,value.Name,StringComparison.OrdinalIgnoreCase));if(index<0)effective.Add(value);else effective[index]=value;}
        SpecificationValue.Validate(effective);
        result.Kind="custom";result.Values=effective;
        if(SpecificationId.HasValue){result.BaseValues=basis;result.CustomValues=changes;}
        return result;
    }
    // 后补订单及重复行检查比较实际交付属性，而非仅比较基础 SKU。
    public bool SameConfiguration(LineSpecification other)=>SpecificationId==other.SpecificationId&&
        Values.Count==other.Values.Count&&Values.All(v=>other.Values.Any(w=>string.Equals(v.Name,w.Name,StringComparison.OrdinalIgnoreCase)&&v.Number==w.Number&&v.Text==w.Text&&v.Unit==w.Unit));
    [System.Text.Json.Serialization.JsonIgnore] public string Description=>string.Join("；",Values.Select(v=>v.Display));
    [System.Text.Json.Serialization.JsonIgnore] public string Summary=>string.Join(" · ",new[]{Kind=="custom"&&SpecificationId.HasValue?"基础 SKU："+Code:Code,Kind=="custom"&&SpecificationId.HasValue?"本单定制":Name,Description}.Where(x=>x.Length>0));
    public static LineSpecification Read(string? json)=>string.IsNullOrWhiteSpace(json)?new():JsonSerializer.Deserialize<LineSpecification>(json)??new();
    public static string SalesCode(string productCode,string? json){var sku=Read(json);return sku.Code.Length>0?sku.Code:productCode;}
}
