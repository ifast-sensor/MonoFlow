namespace MonoFlow.Domain;

public enum ParameterKind { Number, Text, Boolean }
public sealed class ParameterDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CategoryId { get; set; }
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Kind { get; set; } = "Number";
    public string Unit { get; set; } = "";
    public bool Required { get; set; }
    public int SortOrder { get; set; }
    public bool Active { get; set; } = true;
    public long Version { get; set; }
    public void Validate()
    {
        Key = Rules.Code(Key); Label = Rules.Required(Label, "参数名称", 80); Unit = Unit.Trim(); Rules.Length(Unit, 20);
        if (Kind is not ("Number" or "Text" or "Boolean") || SortOrder is < 0 or > 9999 || CategoryId == Guid.Empty) throw new RuleViolation("参数类型、分类或排序无效。");
        if (Kind != "Number" && Unit.Length > 0) throw new RuleViolation("只有数值参数可以配置单位。");
    }
}
public sealed class ParameterValue
{
    public Guid DefinitionId { get; set; }
    public decimal? NumberValue { get; set; }
    public string? TextValue { get; set; }
    public bool? BoolValue { get; set; }
}
public static class ProductParameters
{
    public static IReadOnlyList<ParameterDefinition> MissingRequired(IReadOnlyList<ParameterDefinition> definitions, IReadOnlyList<ParameterValue> values)
        =>definitions.Where(d=>d.Active&&d.Required).Where(d=>{
            var v=values.SingleOrDefault(v=>v.DefinitionId==d.Id);
            return v is null || (d.Kind=="Number"&&v.NumberValue is null) || (d.Kind=="Text"&&string.IsNullOrWhiteSpace(v.TextValue)) || (d.Kind=="Boolean"&&v.BoolValue is null);
        }).ToArray();
    public static void Validate(IReadOnlyList<ParameterDefinition> definitions, IReadOnlyList<ParameterValue> values)
    {
        if (values.Count > 100 || values.Select(v => v.DefinitionId).Distinct().Count() != values.Count) throw new RuleViolation("参数不能重复，且最多填写 100 项。");
        foreach (var v in values)
        {
            var d = definitions.SingleOrDefault(d => d.Id == v.DefinitionId && d.Active) ?? throw new RuleViolation("参数不属于当前分类，或已经停用。");
            if ((d.Kind != "Number" && v.NumberValue.HasValue) || (d.Kind != "Text" && v.TextValue is not null) || (d.Kind != "Boolean" && v.BoolValue.HasValue)) throw new RuleViolation($"{d.Label} 的值与参数类型不匹配。");
            if (v.NumberValue is decimal n && (decimal.Abs(n) >= 1000000000000000000m || decimal.Round(n, 10) != n)) throw new RuleViolation($"{d.Label} 数值超出范围或超过 10 位小数。");
            if (v.TextValue is not null) { v.TextValue = v.TextValue.Trim(); Rules.Length(v.TextValue, 1000); }
        }
        var missing=MissingRequired(definitions,values);
        if(missing.Count>0){var error=new RuleViolation($"请填写必填参数：{string.Join("、",missing.Select(d=>d.Label))}。","required_parameters_missing");error.Data["businessContext"]=new{missingParameters=missing.Select(d=>new{definitionId=d.Id,d.Key,d.Label,d.Kind,d.Unit}).ToArray()};throw error;}
    }
}
public sealed class ProductImage
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public Guid FileKey { get; set; }
    public string ContentType { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string Caption { get; set; } = "";
    public bool IsCover { get; set; }
    public bool IsShared { get; set; } = true;
    public int SortOrder { get; set; }
}
public sealed class AliasSubmission
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ProductId { get; set; }
    public string Term { get; set; } = "";
    public string Source { get; set; } = "";
    public string Status { get; set; } = "pending";
    public string SubmittedBy { get; set; } = "";
    public string? ReviewedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public string Reason { get; set; } = "";
    public long Version { get; set; }
    public static string Normalize(string text) => Rules.Required(text, "叫法", 100).ToUpperInvariant();
}
